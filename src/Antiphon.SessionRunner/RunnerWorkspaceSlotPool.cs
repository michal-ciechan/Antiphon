using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>A lease request after the runner's admission (name, sha, branch, repository) passed.</summary>
public sealed record WorkspaceSlotLeaseRequest(
    Guid TaskId, Guid PreparationId, string Branch, string Sha, bool Cold = false, int? BoundAttempt = null);

public sealed record WorkspaceSlotLease(string SlotId, int Generation, string Path);

/// <summary>
/// CARD-0824 S1. The runner's bounded pool of reusable workspace slots (<c>&lt;allowed&gt;/worktrees/ws-NN</c>).
///
/// A lease resets a Free slot to the exact requested sha and branch with a clean tree; only native build
/// output survives a warm reset (§3.4). A release first proves nothing is lost: no lingering process, no
/// commit outside origin (branch tip and HEAD reflog), no dirt. Otherwise the DIRECTORY is quarantined in
/// place, locked and reported, and the slot is re-homed to <c>ws-NN-dK</c> (§3.5a). The pool grows bounded
/// overflow slots when every slot is leased (§3.2a) and cold-resets only on request, schedule or pre-rc
/// (§3.12), never while leased. The ledger journals every transition before the git work it announces.
/// Resets, re-homes and overflow creation are git and filesystem work only and take no build slot.
/// </summary>
public sealed class RunnerWorkspaceSlotPool : IDisposable
{
    private const long GiB = 1024L * 1024 * 1024;
    private const int ErrorLimit = 4096;
    private const int QuarantineChecksPerPass = 4;
    private const string AutomaticQuarantineReason = "automatic settled-task recheck";
    private static readonly Regex SlotLeaf = new(@"^ws-(?<n>[0-9]{2,})(-d(?<k>[0-9]+))?$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions StampJson = new(JsonSerializerDefaults.Web);

    private readonly RunnerWorkspaceService _service;
    private readonly RunnerWorkspaceSlotLedger _ledger;
    private readonly TimeProvider _clock;
    private readonly IWorkspaceSlotFileSystem _fileSystem;
    private readonly IWorkspaceSlotProcessProbe _processes;
    private readonly IWorkspaceSlotDiskProbe _disk;
    private readonly IWorkspaceSlotFence _fence;
    // The ledger lock bounds every read-modify-write; git work runs outside it, fenced by slot state.
    private readonly SemaphoreSlim _lock = new(1, 1);
    // Repository-level git (fetch, worktree add/remove/lock) is serialized; per-slot git is not.
    private readonly SemaphoreSlim _repository = new(1, 1);
    private readonly RunnerRepositoryActivity? _activity;
    private readonly ILogger? _logger;
    private TaskCompletionSource _freed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public RunnerWorkspaceSlotPool(
        RunnerWorkspaceService service, PhoneHomeWorkspaceSlotSettings settings, int capacity,
        TimeProvider? clock = null, IWorkspaceSlotFileSystem? fileSystem = null,
        IWorkspaceSlotProcessProbe? processes = null, IWorkspaceSlotDiskProbe? disk = null,
        RunnerRepositoryActivity? activity = null, IWorkspaceSlotFence? fence = null, ILogger? logger = null)
    {
        _service = service;
        Settings = settings;
        Capacity = Math.Max(1, capacity);
        _clock = clock ?? TimeProvider.System;
        _fileSystem = fileSystem ?? new PhysicalWorkspaceSlotFileSystem();
        _processes = processes ?? (OperatingSystem.IsWindows()
            ? new WindowsWorkspaceSlotProcessProbe()
            : new ProcWorkspaceSlotProcessProbe());
        _disk = disk ?? new PhysicalWorkspaceSlotDiskProbe();
        _activity = activity;
        _logger = logger;
        _fence = fence ?? new WorkspaceSlotFenceFile(settings.RcFencePath);
        _ledger = new RunnerWorkspaceSlotLedger(service.AllowedRoot + "/workspace-slots");
    }

    public PhoneHomeWorkspaceSlotSettings Settings { get; }
    public int Capacity { get; }
    public int Target => Capacity + Math.Max(0, Settings.Headroom);
    public string LedgerRoot => _ledger.StateRoot;
    public string RetainedRoot => _service.AllowedRoot + "/retained";

    /// <summary>Test seam: the probe chosen when the caller does not inject one.</summary>
    internal IWorkspaceSlotProcessProbe SelectedProcesses => _processes;

    /// <summary>Test seam: named phase cuts (enter, picked, leasing, leased, releasing, before-clean, free, ...).</summary>
    internal Action<string>? PhaseCut { get; set; }

    /// <summary>Test seam: invoked when a lease starts waiting for a Releasing slot (after its timer exists).</summary>
    internal Action? WaitingForRelease { get; set; }

    public WorkspaceSlotLedgerState Ledger() => _ledger.Read();

    internal void OpenDirect(Func<Guid> store) =>
        _ledger.OpenDirect(_service.AllowedRoot, _service.PrimaryRepository, store);

    internal bool HasValidStore()
    {
        try { _ledger.Read(); return true; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException) { return false; }
    }

    public void Dispose() => _ledger.Dispose();

    /// <summary>True when a path names a slot directory (<c>ws-NN</c> or <c>ws-NN-dK</c>).</summary>
    public static bool IsSlotLeaf(string? leaf) => leaf is not null && SlotLeaf.IsMatch(leaf);

    internal WorkspaceSlotRecord? SlotByPath(string path)
    {
        var normalized = Normalize(path);
        return _ledger.Read().Slots.FirstOrDefault(slot => Normalize(slot.Path) == normalized);
    }

    // ---------------------------------------------------------------- lease

    public async Task<WorkspaceSlotLease> LeaseAsync(WorkspaceSlotLeaseRequest request, CancellationToken ct)
    {
        PhaseCut?.Invoke("enter");
        var current = _ledger.Read();
        // D-A replay: a lost reply resends the same preparation and gets the same slot back.
        var replay = current.Slots.FirstOrDefault(slot => slot.State == WorkspaceSlotStates.Leased
            && slot.TaskId == request.TaskId && slot.PreparationId == request.PreparationId);
        if (replay is not null && Directory.Exists(replay.Path))
        {
            if (request.BoundAttempt is not null && (replay.BoundAttempt != request.BoundAttempt
                || replay.Branch != request.Branch || replay.Sha != request.Sha
                || replay.Cold != request.Cold || replay.ReleaseRequested || ProveOwnership(replay, requireLease: true).Owned is null))
                throw Refuse("slot_preparation_mismatch");
            return new WorkspaceSlotLease(replay.Id, replay.LeaseGeneration, replay.Path);
        }
        RequireNewAttempt(current, request);
        var openQuarantines = current.QuarantinedDirectories.Count(entry => entry.IsOpen);
        if (openQuarantines > Settings.MaxQuarantinedDirectories)
        {
            _logger?.LogWarning("Workspace slot pool degraded: {OpenQuarantines} open quarantined directories exceed {Maximum}",
                openQuarantines, Settings.MaxQuarantinedDirectories);
            throw Refuse(WorkspaceSlotCodes.PoolDegraded);
        }
        if (BranchCheckedOut(request.Branch, except: null))
            throw Refuse(WorkspaceSlotCodes.BranchCheckedOut + ": " + request.Branch + " is checked out in another worktree.");
        await FetchExactAsync(request.Branch, request.Sha, ct);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var (slot, created) = await PickAsync(request, ct);
            PhaseCut?.Invoke("leasing");
            if (created)
            {
                var add = await RepositoryGitAsync(ct, "worktree", "add", "--detach", slot.Path, request.Sha);
                if (add.ExitCode != 0 || !await StampDirectoryAsync(slot.Path, slot.Id, slot.DirectoryGeneration, ct))
                {
                    await MutateAsync(state => Fail(state, slot.Id, "creation failed: " + Bound(add.Stderr)));
                    continue;
                }
            }
            else if (await PreflightFreeAsync(slot, ct) is { } failure)
            {
                await QuarantineAndRehomeAsync(slot, failure.Class, failure.Reason, failure.Detail, ct);
                continue;
            }

            // D-10: a qualification lock keeps this lease warm and leaves the cold request pending.
            var coldRequested = request.Cold || slot.ColdResetPending is not null;
            var cold = coldRequested && !_fence.Held();
            var reset = await ResetForLeaseAsync(slot, request, cold, ct);
            var verify = reset ?? await VerifyLeaseAsync(slot.Path, request, ct);
            if (verify is null && ProveOwnership(slot).Failure is { } broken)
                verify = broken.Detail;
            if (verify is not null)
            {
                await QuarantineAndRehomeAsync(slot, "filesystem", reset is null ? "verify" : "reset", verify, ct);
                continue;
            }

            StampLease(slot, request);
            await MutateAsync(state =>
            {
                var record = state.Slot(slot.Id)!;
                record.State = WorkspaceSlotStates.Leased;
                if (request.BoundAttempt is { } admittedAttempt)
                {
                    (state.IssuedPreparations ??= []).Add(request.PreparationId);
                    (state.HighestAdmittedAttempt ??= [])[request.TaskId] = admittedAttempt;
                }
                record.LeasedAt = _clock.GetUtcNow();
                record.LastResetKind = cold ? "cold" : "warm";
                if (cold)
                {
                    record.LastColdReset = record.ColdResetPending is { } pending
                        ? Stamp(pending)
                        : new WorkspaceSlotColdResetRecord { RequestId = "lease:" + request.PreparationId.ToString("D"), Requester = "dispatch", Reason = "cold lease", At = _clock.GetUtcNow() };
                    record.ColdResetPending = null;
                }
                else if (coldRequested)
                {
                    record.ColdResetPending ??= new WorkspaceSlotColdResetRecord
                    {
                        RequestId = "lease:" + request.PreparationId.ToString("D"),
                        Requester = "dispatch",
                        Reason = "cold lease",
                        At = _clock.GetUtcNow(),
                    };
                }
            });
            PhaseCut?.Invoke("leased");
            return new WorkspaceSlotLease(slot.Id, slot.LeaseGeneration, slot.Path);
        }

        throw Refuse(WorkspaceSlotCodes.Unavailable + ": no slot passed verification.");
    }

    private static void RequireNewAttempt(WorkspaceSlotLedgerState state, WorkspaceSlotLeaseRequest request)
    {
        if (request.BoundAttempt is { } attempt && (attempt <= (state.HighestAdmittedAttempt?.GetValueOrDefault(request.TaskId) ?? 0)
            || state.IssuedPreparations?.Contains(request.PreparationId) == true
            || state.Slots.Any(slot => slot.TaskId == request.TaskId && !IsReleased(slot))))
            throw Refuse("slot_preparation_mismatch");
    }

    private async Task<(WorkspaceSlotRecord Slot, bool Created)> PickAsync(WorkspaceSlotLeaseRequest request, CancellationToken ct)
    {
        var waited = false;
        while (true)
        {
            string? refusal = null;
            Task? freed = null;
            await _lock.WaitAsync(ct);
            try
            {
                var state = _ledger.Read();
                RequireNewAttempt(state, request);
                if (request.BoundAttempt is not null && state.Slots.Count(slot =>
                    slot.TaskId is not null && WorkspaceSlotStates.IsActive(slot.State)) >= Capacity)
                    throw Refuse(WorkspaceSlotCodes.UnavailableDetail(WorkspaceSlotCodes.TaskCapacity));
                var created = false;
                var picked = state.Slots.Where(slot => slot.State == WorkspaceSlotStates.Free)
                    .OrderBy(slot => slot.Number).FirstOrDefault();
                if (picked is null)
                {
                    var active = state.Slots.Where(slot => WorkspaceSlotStates.IsActive(slot.State)).ToList();
                    if (!waited && active.Any(slot => slot.State is WorkspaceSlotStates.Releasing or WorkspaceSlotStates.ColdResetting))
                        freed = _freed.Task;
                    else if (active.Count < Target)
                        (picked, created) = (NewSlot(state, "base", request.TaskId), true);
                    else if (active.Count - Target >= Settings.MaxOverflowSlots)
                        refusal = WorkspaceSlotCodes.OverflowCap;
                    else if (!DiskAllowsOverflow(state))
                        refusal = WorkspaceSlotCodes.DiskBudget;
                    else
                    {
                        (picked, created) = (NewSlot(state, "overflow", request.TaskId), true);
                        Attention(state, WorkspaceSlotCodes.Overflow, picked.Id, picked.Path, "created for task " + request.TaskId.ToString("D"));
                    }
                }

                if (picked is not null)
                {
                    PhaseCut?.Invoke("picked");
                    picked.State = WorkspaceSlotStates.Leasing;
                    picked.TaskId = request.TaskId;
                    picked.PreparationId = request.PreparationId;
                    picked.BoundAttempt = request.BoundAttempt;
                    picked.Branch = request.Branch;
                    picked.Sha = request.Sha;
                    picked.Cold = request.Cold;
                    picked.LeaseGeneration++;
                    CompleteDirectColdReset(state, picked, "superseded");
                    picked.LingerAttempts = 0;
                    picked.NextLingerAt = null;
                    picked.ReleaseRequested = false;
                    picked.SettledRelease = false;
                    picked.Detail = null;
                    _ledger.Write(state);
                    return (Clone(picked), created);
                }
            }
            finally
            {
                _lock.Release();
            }

            if (refusal is not null)
                throw Refuse(WorkspaceSlotCodes.UnavailableDetail(refusal));
            waited = true;
            var delay = Task.Delay(TimeSpan.FromSeconds(Math.Max(0, Settings.OverflowWaitSeconds)), _clock, ct);
            WaitingForRelease?.Invoke();
            await Task.WhenAny(freed!, delay);
        }
    }

    private WorkspaceSlotRecord NewSlot(WorkspaceSlotLedgerState state, string createdAs, Guid task)
    {
        // A number is never reused while the ledger or any directory generation still knows it.
        var onDisk = Directory.Exists(_service.WorktreeRoot)
            ? Directory.EnumerateDirectories(_service.WorktreeRoot).Select(Path.GetFileName)
                .Select(leaf => SlotLeaf.Match(leaf ?? "")).Where(match => match.Success)
                .Select(match => int.Parse(match.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture))
            : [];
        var number = state.Slots.Select(slot => slot.Number).Concat(onDisk).DefaultIfEmpty(0).Max() + 1;
        var id = "ws-" + number.ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
        var slot = new WorkspaceSlotRecord
        {
            Id = id,
            Number = number,
            Path = _service.WorktreeRoot + "/" + id,
            DirectoryGeneration = 1,
            CreatedAs = createdAs,
            CreatedByTask = task,
            CreatedAt = _clock.GetUtcNow(),
            IdleSince = _clock.GetUtcNow(),
        };
        state.Slots.Add(slot);
        return slot;
    }

    private bool DiskAllowsOverflow(WorkspaceSlotLedgerState state)
    {
        var estimate = Settings.SlotBytesEstimateGiB * GiB;
        var (free, total) = _disk.Volume(_service.WorktreeRoot);
        if (free < Math.Max(20 * GiB, total / 10) + 2 * estimate)
            return false;
        var pool = state.Slots.Where(slot => WorkspaceSlotStates.IsActive(slot.State)).Sum(slot => _disk.Measure(slot.Path))
                   + state.QuarantinedDirectories.Where(entry => entry.IsOpen).Sum(entry => _disk.Measure(entry.Path));
        return pool + estimate <= Settings.PoolDiskBudgetGiB * GiB;
    }

    private async Task<string?> ResetForLeaseAsync(WorkspaceSlotRecord slot, WorkspaceSlotLeaseRequest request, bool cold, CancellationToken ct)
    {
        // D-1: nothing destructive runs until this directory is proven to be this slot's own worktree.
        var (owned, broken) = ProveOwnership(slot);
        if (owned is null)
            return "identity: " + broken!.Detail;
        var path = owned.Path;
        await AbortSequencersAsync(owned, ct);
        var checkout = await SlotGitAsync(path, ct, "checkout", "--force", "-B", request.Branch, request.Sha);
        if (checkout.ExitCode != 0)
            return "checkout: " + Bound(checkout.Stderr);
        var clean = await SlotGitAsync(path, ct, [.. WorkspaceSlotResetPolicy.CleanArguments(cold)]);
        if (clean.ExitCode != 0)
            return "clean: " + Bound(clean.Stderr);
        await ClearWorktreeStateAsync(owned, ct);
        return null;
    }

    private async Task<string?> VerifyLeaseAsync(string path, WorkspaceSlotLeaseRequest request, CancellationToken ct)
    {
        var head = await SlotGitAsync(path, ct, "rev-parse", "HEAD");
        if (head.ExitCode != 0 || head.Stdout.Trim() != request.Sha)
            return "HEAD is " + head.Stdout.Trim() + ", not " + request.Sha;
        var symbolic = await SlotGitAsync(path, ct, "symbolic-ref", "-q", "HEAD");
        if (symbolic.ExitCode != 0 || symbolic.Stdout.Trim() != "refs/heads/" + request.Branch)
            return "HEAD is not on refs/heads/" + request.Branch;
        var status = await SlotGitAsync(path, ct, "status", "--porcelain=v1", "-z", "--untracked-files=all");
        if (status.ExitCode != 0 || status.Stdout.Length > 0)
            return "tree is not clean: " + Bound(status.Stdout.Replace('\0', ' '));
        if (await GitDirectoryAsync(path, ct) is not { } gitDir)
            return "git directory unreadable";
        if (MarkerIn(gitDir) is { } marker)
            return "sequencer or lock marker " + marker;
        return null;
    }

    private void StampLease(WorkspaceSlotRecord slot, WorkspaceSlotLeaseRequest request)
    {
        var owned = ProveOwnership(slot).Owned ?? throw Refuse("Slot " + slot.Id + " lost its ownership proof.");
        WriteStamp(owned.AdminDir, slot.Id, slot.DirectoryGeneration, slot.LeaseGeneration, request.TaskId, request.PreparationId);
    }

    /// <summary>D-1: a directory the pool just created carries its owner stamp before any later reset proves ownership.</summary>
    private async Task<bool> StampDirectoryAsync(string path, string slotId, int directoryGeneration, CancellationToken ct)
    {
        if (await GitDirectoryAsync(path, ct) is not { } gitDir)
            return false;
        try
        {
            WriteStamp(gitDir, slotId, directoryGeneration, 0, null, null);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void WriteStamp(string gitDir, string slotId, int directoryGeneration, int leaseGeneration, Guid? task, Guid? preparation)
    {
        // D-7: the existing owner stamp name keeps the CARD-1008 recycle audit allowlist unchanged.
        var path = RunnerWorkspaceBindingStore.OwnerStampPath(gitDir);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new
        {
            slotId,
            leaseGeneration,
            directoryGeneration,
            taskId = task,
            preparationId = preparation,
        }, StampJson));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    // ---------------------------------------------------------------- release

    internal void RequireReleaseOwner(PhoneHomeWorkspaceSlotReleaseRequest request) =>
        ReadReleaseOwner(_ledger.Read(), request);

    private static WorkspaceSlotRecord ReadReleaseOwner(
        WorkspaceSlotLedgerState state, PhoneHomeWorkspaceSlotReleaseRequest request)
    {
        var slot = state.Slot(request.SlotId) ?? throw Refuse(WorkspaceSlotCodes.UnknownSlot);
        if (slot.LeaseGeneration != request.Generation)
            throw Refuse(WorkspaceSlotCodes.GenerationMismatch);
        var owner = IsReleased(slot) ? slot.LastTaskId : slot.TaskId;
        if (request.TaskId == Guid.Empty || owner != request.TaskId)
            throw Refuse(WorkspaceSlotCodes.TaskMismatch);
        return slot;
    }

    private static bool IsReleased(WorkspaceSlotRecord slot) =>
        slot.State is WorkspaceSlotStates.Free or WorkspaceSlotStates.Retired or WorkspaceSlotStates.Failed;

    internal void RequirePublicationOwner(DirectWorkspaceSlotPublish request)
    {
        var slot = _ledger.Read().Slot(request.SlotId) ?? throw Refuse(WorkspaceSlotCodes.UnknownSlot);
        if (slot.LeaseGeneration != request.Generation)
            throw Refuse(WorkspaceSlotCodes.GenerationMismatch);
        if (slot.State != WorkspaceSlotStates.Leased || slot.ReleaseRequested || slot.TaskId != request.TaskId
            || slot.Branch != request.Request.Branch || slot.Sha != request.Request.BaselineSha
            || string.IsNullOrWhiteSpace(request.Request.Path)
            || !RunnerWorkspaceService.PathsEqual(slot.Path, request.Request.Path)
            || ProveOwnership(slot, requireLease: true).Owned is null)
            throw Refuse(WorkspaceSlotCodes.TaskMismatch);
    }

    public async Task<PhoneHomeWorkspaceSlotReleaseResponse> ReleaseAsync(
        PhoneHomeWorkspaceSlotReleaseRequest request, CancellationToken ct)
    {
        string? immediate = null;
        await _lock.WaitAsync(ct);
        try
        {
            var state = _ledger.Read();
            var slot = state.Slot(request.SlotId) ?? throw Refuse(WorkspaceSlotCodes.UnknownSlot);
            if (IsReleased(slot) && slot.LeaseGeneration == request.Generation && slot.LastTaskId == request.TaskId)
                return new PhoneHomeWorkspaceSlotReleaseResponse("already_free", slot.Id, slot.LeaseGeneration);
            if (slot.LeaseGeneration != request.Generation)
                throw Refuse(WorkspaceSlotCodes.GenerationMismatch);
            if (slot.TaskId != request.TaskId)
                throw Refuse(WorkspaceSlotCodes.TaskMismatch);
            if (slot.State == WorkspaceSlotStates.Releasing)
                return new PhoneHomeWorkspaceSlotReleaseResponse("deferred", slot.Id, slot.LeaseGeneration, "release in progress");
            if (slot.State != WorkspaceSlotStates.Leased)
                throw Refuse("Slot " + slot.Id + " is " + slot.State + ", not leased.");
            var waiting = slot.ReleaseRequested && slot.NextLingerAt > _clock.GetUtcNow();
            if (!waiting || (request.TaskSettled && !slot.SettledRelease))
            {
                slot.SettledRelease |= request.TaskSettled;
                slot.ReleaseRequested = true;
                _ledger.Write(state);
            }
            if (waiting)
                immediate = slot.LingerAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        finally
        {
            _lock.Release();
        }

        if (immediate is not null)
            return new PhoneHomeWorkspaceSlotReleaseResponse("deferred", request.SlotId, request.Generation, immediate);
        return await SettleAsync(request.SlotId, allowDefer: true, ct);
    }

    /// <summary>
    /// The release and crash-recovery check (§3.5). Only a slot with no holder, no unpushed commit and no
    /// dirt is reset; anything else is quarantined in place and the slot re-homes.
    /// </summary>
    private async Task<PhoneHomeWorkspaceSlotReleaseResponse> SettleAsync(string slotId, bool allowDefer, CancellationToken ct)
    {
        var (slot, alreadyQuarantined) = await MutateAsync(state =>
        {
            var record = state.Slot(slotId)!;
            var resumingQuarantine = record.State == WorkspaceSlotStates.Releasing
                && state.QuarantinedDirectories.Any(entry => entry.IsOpen && entry.SlotId == record.Id
                    && entry.Path == record.Path && entry.DirectoryGeneration == record.DirectoryGeneration
                    && entry.TaskId == record.TaskId
                    && (entry.SettledLeaseGeneration is null || entry.SettledLeaseGeneration == record.LeaseGeneration));
            record.State = WorkspaceSlotStates.Releasing;
            return (Clone(record), resumingQuarantine);
        });
        PhaseCut?.Invoke("releasing");
        var quarantined = new PhoneHomeWorkspaceSlotReleaseResponse("quarantined", slot.Id, slot.LeaseGeneration);

        // Older ledgers could record the quarantine before recording the re-home transition.
        // Complete that transition before settlement can reset the already-quarantined directory.
        if (alreadyQuarantined)
        {
            await RehomeQuarantinedSlotAsync(slot.Id, quarantine: null, ct);
            return quarantined;
        }

        // D-1: a directory that is not provably this slot's own worktree is quarantined before any git runs in it.
        if (ProveOwnership(slot).Failure is { } broken)
        {
            await QuarantineAndRehomeAsync(slot, broken.Class, broken.Reason, broken.Detail, ct);
            return quarantined;
        }

        var scan = ScanHolders(slot.Path);
        if (!scan.Complete || scan.Holders.Count > 0)
        {
            var attempts = slot.LingerAttempts + 1;
            var detail = HolderDetail(scan);
            if (!allowDefer || attempts > Settings.LingerRetries)
            {
                await QuarantineAndRehomeAsync(slot, "custody", "lingering", detail, ct);
                return quarantined;
            }

            await MutateAsync(state =>
            {
                var record = state.Slot(slotId)!;
                record.State = WorkspaceSlotStates.Leased;
                record.LingerAttempts = attempts;
                record.NextLingerAt = _clock.GetUtcNow() + Backoff(attempts);
                record.Detail = detail;
            });
            return new PhoneHomeWorkspaceSlotReleaseResponse("deferred", slot.Id, slot.LeaseGeneration,
                attempts.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        var fetchedPublished = new System.Runtime.CompilerServices.StrongBox<string>();
        if (await UnpushedAsync(slot.Path, slot.Branch, ct, fetchedPublished: fetchedPublished) is { } unpushed)
        {
            await QuarantineAndRehomeAsync(slot, "custody", "unpushed", unpushed, ct);
            return quarantined;
        }

        if (await DirtAsync(slot.Path, ct) is { } dirt)
        {
            await QuarantineAndRehomeAsync(slot, "custody", "dirty", dirt, ct);
            return quarantined;
        }

        try
        {
            if (slot.TaskId is { } task)
                RetainEvidence(slot, task);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await QuarantineAndRehomeAsync(slot, "filesystem", "evidence", ex.GetType().Name + ": " + ex.Message, ct);
            return quarantined;
        }

        PhaseCut?.Invoke("before-clean");
        // D-10: warm release continues while the qualification lock is held. The pending cold wipe waits.
        var cold = slot.ColdResetPending is not null && !_fence.Held();
        // Fetched moments ago by the unpushed check above (same lease, same repository lock order).
        var published = fetchedPublished.Value ?? await PublishedShaAsync(ct);
        var error = await ResetForFreeAsync(slot, published, cold, ct);
        if (error is null && await CheckFreeAsync(slot, ct) is not null)
        {
            // One retry for a residue the first pass left; a second failure is an undeletable residue.
            error = await ResetForFreeAsync(slot, published, cold, ct);
            if (error is null && await CheckFreeAsync(slot, ct) is { } residue)
                error = "residue: " + residue.Detail;
        }

        if (error is not null)
        {
            await QuarantineAndRehomeAsync(slot, "filesystem", "reset", error, ct);
            return quarantined;
        }

        PhaseCut?.Invoke("free");
        await MutateAsync(state =>
        {
            var record = state.Slot(slotId)!;
            MarkFree(record);
            record.LastResetKind = cold ? "cold" : "warm";
            if (cold && record.ColdResetPending is { } pending)
            {
                record.LastColdReset = Stamp(pending);
                CompleteDirectColdReset(state, record, "cold_reset");
                record.ColdResetPending = null;
            }
        });
        SignalFreed();
        return new PhoneHomeWorkspaceSlotReleaseResponse("released", slot.Id, slot.LeaseGeneration);
    }

    private static TimeSpan Backoff(int attempt) => attempt switch
    {
        1 => TimeSpan.FromMinutes(1),
        2 => TimeSpan.FromMinutes(2),
        3 => TimeSpan.FromMinutes(4),
        _ => TimeSpan.FromMinutes(5),
    };

    private void MarkFree(WorkspaceSlotRecord record)
    {
        record.State = WorkspaceSlotStates.Free;
        record.IdleSince = _clock.GetUtcNow();
        if (record.TaskId is { } task)
            record.LastTaskId = task;
        record.TaskId = null;
        if (record.BoundAttempt is not null)
            record.LastPreparationId = record.PreparationId;
        record.PreparationId = null;
        record.BoundAttempt = null;
        record.Branch = null;
        record.Sha = null;
        record.Cold = false;
        record.LingerAttempts = 0;
        record.NextLingerAt = null;
        record.ReleaseRequested = false;
        record.SettledRelease = false;
        record.Detail = null;
    }

    private async Task<string?> ResetForFreeAsync(WorkspaceSlotRecord slot, string published, bool cold, CancellationToken ct)
    {
        // D-1: re-proved here, immediately before the first destructive command, not only at the preflight.
        var (owned, broken) = ProveOwnership(slot);
        if (owned is null)
            return "identity: " + broken!.Detail;
        var path = owned.Path;
        var branch = slot.Branch;
        await AbortSequencersAsync(owned, ct);
        var checkout = await SlotGitAsync(path, ct, "checkout", "--force", "--detach", published);
        if (checkout.ExitCode != 0)
            return "checkout: " + Bound(checkout.Stderr);
        var clean = await SlotGitAsync(path, ct, [.. WorkspaceSlotResetPolicy.CleanArguments(cold)]);
        if (clean.ExitCode != 0)
            return "clean: " + Bound(clean.Stderr);
        // Warm only. A nested obj/, bin/ or node_modules/ makes git clean -e keep the ignored parent.
        if (!cold && await ClearRejectedIgnoredAsync(path, ct) is { } scoped)
            return scoped;
        await ClearWorktreeStateAsync(owned, ct);
        if (branch is not null && branch != _service.PublishedBranch)
        {
            // Runner-local task refs go with the release; the unpushed check already ran.
            await SlotGitAsync(path, ct, "update-ref", "-d", "refs/heads/" + branch);
            await SlotGitAsync(path, ct, "update-ref", "-d", "refs/remotes/origin/" + branch);
        }

        DeleteFile(owned.AdminDir + "/logs/HEAD");
        return null;
    }

    /// <summary>
    /// Aborts, then quits, each sequencer whose own state is in the slot's admin directory: a verb with no marker
    /// has nothing to abort and starts no git process, so a clean slot (nearly every reset) starts none. Whatever
    /// sequencer state is still there afterwards (a shape the table does not name, a git am session, a verb whose
    /// abort failed) gets the full sweep every reset used to run: each verb's --abort, then each --quit. The
    /// forced checkout, clean and admin-file sweep that follow clear the rest; VerifyLeaseAsync still refuses a
    /// slot that keeps a marker.
    /// </summary>
    private async Task AbortSequencersAsync(Owned owned, CancellationToken ct)
    {
        foreach (var (verb, markers) in Sequencers)
        {
            if (!markers.Any(m => Path.Exists(owned.AdminDir + "/" + m))) continue;
            await SlotGitAsync(owned.Path, ct, verb, "--abort");
            if (markers.Any(m => Path.Exists(owned.AdminDir + "/" + m)))
                await SlotGitAsync(owned.Path, ct, verb, "--quit");
        }
        if (!SweepMarkers.Any(m => Path.Exists(owned.AdminDir + "/" + m))) return;
        foreach (var verb in SweepVerbs)
            await SlotGitAsync(owned.Path, ct, verb, "--abort");
        foreach (var verb in SweepVerbs)
            await SlotGitAsync(owned.Path, ct, verb, "--quit");
    }

    private static readonly (string Verb, string[] Markers)[] Sequencers =
    [
        ("rebase", ["rebase-merge", "rebase-apply"]),
        ("cherry-pick", ["CHERRY_PICK_HEAD", "sequencer"]),
        ("revert", ["REVERT_HEAD", "sequencer"]),
        ("merge", ["MERGE_HEAD"]),
    ];

    private static readonly string[] SweepVerbs = ["rebase", "am", "cherry-pick", "revert", "merge"];

    // The lease check's sequencer markers (BISECT_LOG and the rest of bisect go with the admin-file sweep).
    private static readonly string[] SweepMarkers =
        [.. WorkspaceSlotResetPolicy.SequencerMarkers.Where(m => m != "BISECT_LOG")];

    private async Task ClearWorktreeStateAsync(Owned owned, CancellationToken ct)
    {
        var refs = await SlotGitAsync(owned.Path, ct, "for-each-ref", "--format=%(refname)", "refs/worktree/", "refs/bisect/");
        if (refs.ExitCode == 0)
        {
            foreach (var name in refs.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                await SlotGitAsync(owned.Path, ct, "update-ref", "-d", name);
        }

        foreach (var name in new[] { "config.worktree", "ORIG_HEAD", "AUTO_MERGE", "FETCH_HEAD", "BISECT_LOG", "BISECT_START", "BISECT_NAMES", "BISECT_EXPECTED_REV", "BISECT_TERMS", "BISECT_ANCESTORS_OK" })
            DeleteFile(owned.AdminDir + "/" + name);
    }

    // ---------------------------------------------------------------- checks

    private sealed record Failure(string Class, string Reason, string Detail);

    /// <summary>A slot directory proven to be this slot's own worktree, and its registration (admin) directory.</summary>
    private sealed record Owned(string Path, string AdminDir);

    /// <summary>
    /// D-1 (review 3a354688). Read-only proof, required before any checkout, clean, update-ref or file delete,
    /// that the directory IS this slot's own worktree: it is <c>&lt;worktrees&gt;/&lt;this slot's leaf&gt;</c> by canonical
    /// path, with no link at the directory, its <c>.git</c> file or the registration; its <c>.git</c> file names a
    /// registration directly under <c>&lt;primary&gt;/.git/worktrees</c> (never the primary <c>.git</c>); that
    /// registration's <c>gitdir</c> back-pointer names this directory's <c>.git</c> (never a sibling's); and the
    /// pool's owner stamp there names this slot id and directory generation. Any doubt is a failure.
    /// </summary>
    private (Owned? Owned, Failure? Failure) ProveOwnership(WorkspaceSlotRecord slot, bool requireLease = false)
    {
        static (Owned?, Failure?) Broken(string detail) => (null, new Failure("filesystem", "identity", detail));
        try
        {
            var path = Normalize(slot.Path);
            var leaf = Path.GetFileName(path);
            if (!IsSlotLeaf(leaf) || (leaf != slot.Id && !leaf.StartsWith(slot.Id + "-d", StringComparison.Ordinal))
                || !RunnerWorkspaceService.PathsEqual(Path.GetDirectoryName(path) ?? "", _service.WorktreeRoot))
                return Broken("slot path " + path + " is not " + slot.Id + " under the slot root");
            if (!Path.Exists(path))
                return Broken("slot directory is missing");
            if (IsLink(path) || !Directory.Exists(path)
                || RunnerWorkspaceService.TryResolveFinal(path) is not { } realPath
                || RunnerWorkspaceService.TryResolveFinal(_service.WorktreeRoot) is not { } realRoot
                || !RunnerWorkspaceService.PathsEqual(realPath, Path.Combine(realRoot, leaf)))
                return Broken("slot directory " + path + " is a link or resolves outside the slot root");
            var dotGit = path + "/.git";
            if (!Path.Exists(dotGit) || Directory.Exists(dotGit))
                return Broken(".git file is missing");
            if (IsLink(dotGit))
                return Broken(".git is a link");
            var pointer = File.ReadAllText(dotGit).Trim();
            if (!pointer.StartsWith("gitdir:", StringComparison.Ordinal))
                return Broken(".git is not a gitdir pointer");
            var target = pointer["gitdir:".Length..].Trim();
            var admin = Normalize(Path.IsPathRooted(target) ? target : Path.Combine(path, target));
            var worktrees = _service.PrimaryRepository + "/.git/worktrees";
            if (!Directory.Exists(admin) || IsLink(admin) || IsLink(_service.PrimaryRepository + "/.git") || IsLink(worktrees)
                || RunnerWorkspaceService.TryResolveFinal(admin) is not { } realAdmin
                || RunnerWorkspaceService.TryResolveFinal(worktrees) is not { } realWorktrees
                || !RunnerWorkspaceService.PathsEqual(Path.GetDirectoryName(realAdmin) ?? "", realWorktrees))
                return Broken("git directory " + admin + " is not a registration under " + Normalize(worktrees));
            var back = admin + "/gitdir";
            if (!File.Exists(back) || IsLink(back))
                return Broken("registration " + admin + " has no gitdir back-pointer");
            var backTarget = File.ReadAllText(back).Trim();
            if (RunnerWorkspaceService.TryResolveFinal(Path.IsPathRooted(backTarget) ? backTarget : Path.Combine(admin, backTarget)) is not { } realBack
                || RunnerWorkspaceService.TryResolveFinal(dotGit) is not { } realDotGit
                || !RunnerWorkspaceService.PathsEqual(realBack, realDotGit))
                return Broken("registration " + admin + " belongs to " + backTarget + ", not " + dotGit);
            var stamp = RunnerWorkspaceBindingStore.OwnerStampPath(admin);
            if (!File.Exists(stamp) || IsLink(stamp))
                return Broken("registration " + admin + " has no owner stamp");
            using var json = JsonDocument.Parse(File.ReadAllText(stamp));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("slotId", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != slot.Id
                || !root.TryGetProperty("directoryGeneration", out var generation) || generation.ValueKind != JsonValueKind.Number
                || !generation.TryGetInt32(out var stamped) || stamped != slot.DirectoryGeneration)
                return Broken("owner stamp " + stamp + " does not name " + slot.Id + " directory generation " + slot.DirectoryGeneration);
            if (requireLease && (!root.TryGetProperty("leaseGeneration", out var lease) || lease.ValueKind != JsonValueKind.Number
                || !lease.TryGetInt32(out var leaseGeneration) || leaseGeneration != slot.LeaseGeneration
                || !root.TryGetProperty("taskId", out var task) || task.ValueKind != JsonValueKind.String
                || !task.TryGetGuid(out var taskId) || taskId != slot.TaskId))
                return Broken("owner stamp does not name the released task and lease generation");
            return (new Owned(path, Normalize(realAdmin)), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return Broken("ownership unreadable: " + ex.GetType().Name + ": " + Bound(ex.Message));
        }
    }

    // A dangling or unreadable entry throws and the caller fails closed; LinkTarget alone can return null on EACCES.
    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    /// <summary>
    /// D-1/D-2 read-only preflight before any destructive work on a Free slot (lease, cold reset, retirement):
    /// the ownership proof and free invariant, then no commit outside origin in the slot's HEAD reflog.
    /// </summary>
    private async Task<Failure?> PreflightFreeAsync(WorkspaceSlotRecord slot, CancellationToken ct)
    {
        if (await CheckFreeAsync(slot, ct) is { } failure)
            return failure;
        return await UnpushedAsync(slot.Path, null, ct, fetch: false) is { } unpushed
            ? new Failure("custody", "unpushed", unpushed)
            : null;
    }

    /// <summary>
    /// CARD-0824 S3. A probe that can say its scan finished is lingering when it did not. A holders-only
    /// probe (the slot tests' fake) stays fail-open: an empty list is still "no holder".
    /// </summary>
    private HolderScan ScanHolders(string path) =>
        _processes is IWorkspaceHolderScan scan
            ? scan.Scan(path)
            : new HolderScan(true, _processes.Holders(path));

    private static string HolderDetail(HolderScan scan)
    {
        var parts = new List<string>();
        if (!scan.Complete)
            parts.Add("scan incomplete");
        parts.AddRange(scan.Holders.Select(holder => $"pid={holder.Pid} argv0={holder.Argv0} kind={holder.Kind}"));
        return string.Join("; ", parts);
    }

    /// <summary>The free invariant (§3.4): ownership, detached at a published sha, only keep-list residue, no markers, no holder.</summary>
    private async Task<Failure?> CheckFreeAsync(WorkspaceSlotRecord slot, CancellationToken ct)
    {
        var path = slot.Path;
        var (owned, broken) = ProveOwnership(slot);
        if (owned is null)
            return broken;
        var gitDir = owned.AdminDir;
        if ((await SlotGitAsync(path, ct, "symbolic-ref", "-q", "HEAD")).ExitCode == 0)
            return new Failure("custody", "attached", "HEAD is on a branch");
        var contained = await SlotGitAsync(path, ct, "for-each-ref", "--count=1", "--contains", "HEAD", "--format=%(refname)", "refs/remotes/origin/");
        if (contained.ExitCode != 0 || contained.Stdout.Trim().Length == 0)
            return new Failure("custody", "unpublished_head", "HEAD is not contained in an origin head");
        var status = await SlotGitAsync(path, ct, "status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignored=matching");
        if (status.ExitCode != 0)
            return new Failure("filesystem", "status", Bound(status.Stderr));
        var foreign = ForeignEntries(status.Stdout);
        if (foreign.Count > 0)
            return new Failure("custody", "dirty", "paths outside the keep-list: " + Bound(string.Join(", ", foreign.Select(entry => entry.Code + " " + entry.Path))));
        if (MarkerIn(gitDir) is { } marker)
            return new Failure("filesystem", "marker", marker);
        if (File.Exists(gitDir + "/config.worktree"))
            return new Failure("filesystem", "marker", "config.worktree");
        var scan = ScanHolders(path);
        if (!scan.Complete || scan.Holders.Count > 0)
            return new Failure("custody", "lingering", HolderDetail(scan));
        return null;
    }

    /// <summary>Status entries that are not ignored keep-list paths. Check and reset share this selection.</summary>
    private static List<(string Code, string Path)> ForeignEntries(string porcelainZ) =>
        StatusEntries(porcelainZ)
            .Where(entry => !(entry.Code == "!!" && WorkspaceSlotResetPolicy.IsKeepListPath(entry.Path)))
            .ToList();

    /// <summary>
    /// After a warm clean, delete each ignored parent the keep-list rejected. <c>--literal-pathspecs</c>
    /// stops a residue name such as <c>*</c> from widening the clean.
    /// </summary>
    private async Task<string?> ClearRejectedIgnoredAsync(string path, CancellationToken ct)
    {
        var status = await SlotGitAsync(path, ct, "status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignored=matching");
        if (status.ExitCode != 0)
            return "scoped clean: " + Bound(status.Stderr);
        foreach (var entry in ForeignEntries(status.Stdout))
        {
            if (entry.Code != "!!")
                continue;
            var clean = await SlotGitAsync(path, ct, "--literal-pathspecs", "clean", "-ffdx", "--", entry.Path);
            if (clean.ExitCode != 0)
                return "scoped clean: " + Bound(clean.Stderr);
        }

        return null;
    }

    private static IEnumerable<(string Code, string Path)> StatusEntries(string porcelainZ)
    {
        var parts = porcelainZ.Split('\0');
        for (var i = 0; i < parts.Length; i++)
        {
            var entry = parts[i];
            if (entry.Length < 4)
                continue;
            var code = entry[..2];
            yield return (code, entry[3..]);
            if (code[0] is 'R' or 'C')
                i++;
        }
    }

    private static string? MarkerIn(string gitDir)
    {
        foreach (var marker in WorkspaceSlotResetPolicy.SequencerMarkers.Append("index.lock"))
        {
            if (File.Exists(gitDir + "/" + marker) || Directory.Exists(gitDir + "/" + marker))
                return marker;
        }

        return null;
    }

    /// <summary>
    /// §3.5. Every commit the lease could have produced (the HEAD reflog since the lease, HEAD and the task
    /// branch tip) must be reachable from an origin head. The reflog is expired at every release, so its
    /// entries all belong to this lease.
    /// </summary>
    private async Task<string?> UnpushedAsync(
        string path, string? branch, CancellationToken ct, bool fetch = true, string? quarantineHead = null,
        System.Runtime.CompilerServices.StrongBox<string>? fetchedPublished = null)
    {
        // Without a fetch the origin heads are older, never newer: the check can only grow stricter.
        if (fetch && branch is not null)
            await RepositoryGitAsync(ct, "fetch", "origin", "+refs/heads/" + branch + ":refs/remotes/origin/" + branch);
        if (fetch)
        {
            // The release reuses this tip for its reset instead of fetching the published branch again.
            var publishedTip = await PublishedShaAsync(ct);
            if (fetchedPublished is not null) fetchedPublished.Value = publishedTip;
        }
        var shas = new HashSet<string>(StringComparer.Ordinal);
        var reflog = await SlotGitAsync(path, ct, "reflog", "show", "--format=%H", "HEAD");
        if (reflog.ExitCode == 0)
            shas.UnionWith(reflog.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var head = await SlotGitAsync(path, ct, "rev-parse", "HEAD");
        if (head.ExitCode == 0)
            shas.Add(head.Stdout.Trim());
        if (quarantineHead is not null)
        {
            if (reflog.ExitCode != 0 || head.ExitCode != 0 || !IsFullSha(head.Stdout.Trim()) || !IsFullSha(quarantineHead))
                return "quarantine commit history is unreadable";
            shas.Add(quarantineHead);
        }
        if (branch is not null)
        {
            var fullRef = "refs/heads/" + branch;
            var tip = quarantineHead is null
                ? await SlotGitAsync(path, ct, "rev-parse", "-q", "--verify", fullRef)
                : await SlotGitAsync(path, ct, "show-ref", "--verify", "--hash", "--", fullRef);
            if (tip.ExitCode == 0)
                shas.Add(tip.Stdout.Trim());
            else if (quarantineHead is not null)
            {
                // 2 is proven absence. An unreadable ref or a Git without --exists cannot certify it.
                var exists = await SlotGitAsync(path, ct, "show-ref", "--exists", fullRef);
                if (exists.ExitCode != 2 || (await SlotGitAsync(path, ct, "check-ref-format", fullRef)).ExitCode != 0)
                    return "quarantine task branch is unreadable";
            }
        }

        if (quarantineHead is not null && shas.Any(sha => !IsFullSha(sha)))
            return "quarantine commit history is unreadable";
        shas.RemoveWhere(sha => sha.Length == 0);
        if (shas.Count == 0)
            return null;
        var commits = shas.Order(StringComparer.Ordinal);
        string[] args = quarantineHead is null
            ? ["rev-list", "--max-count=1", .. commits, "--not", "--remotes=origin"]
            : ["--no-replace-objects", "rev-list", "--max-count=1", .. commits.Select(sha => sha + "^{commit}"),
                "--not", "--remotes=origin"];
        var missing = await SlotGitAsync(path, ct, args);
        if (missing.ExitCode != 0)
            return "unpushed check failed: " + Bound(missing.Stderr);
        var commit = missing.Stdout.Trim();
        return commit.Length == 0 ? null : "commit " + commit + " is not on origin";
    }

    private static bool IsFullSha(string value) => value.Length == 40 && value.All(Uri.IsHexDigit);

    private async Task<string?> DirtAsync(string path, CancellationToken ct, bool verifyTrackedIndex = false)
    {
        string[] statusArgs = ["status", "--porcelain=v1", "-z", "--untracked-files=all"];
        if (verifyTrackedIndex)
            statusArgs = ["-c", "core.fsmonitor=false", .. statusArgs, "--ignore-submodules=none"];
        var status = await SlotGitAsync(path, ct, statusArgs);
        if (status.ExitCode != 0)
            return "status failed: " + Bound(status.Stderr);
        if (status.Stdout.Length != 0)
            return Bound(status.Stdout.Replace('\0', ' ').Trim());
        if (verifyTrackedIndex)
        {
            var tracked = await SlotGitAsync(path, ct, "ls-files", "-v", "-z");
            if (tracked.ExitCode != 0 || RunnerCompletedCardWorkspaceRemoval.FlaggedTrackedPaths(tracked.Stdout) is not { Count: 0 })
                return "tracked index flags are present or unreadable";

            // Git status still trusts each submodule's own index, including flags that hide edits.
            var staged = await SlotGitAsync(path, ct, "ls-files", "--stage", "-z");
            if (staged.ExitCode != 0 || (staged.Stdout.Length > 0 && staged.Stdout[^1] != '\0'))
                return "tracked index modes are unreadable";
            if (staged.Stdout.Split('\0').Any(entry => entry.StartsWith("160000 ", StringComparison.Ordinal)))
                return "submodule content requires an operator disposition";
        }
        return null;
    }

    private bool BranchCheckedOut(string branch, string? except)
    {
        var common = _service.PrimaryRepository + "/.git";
        var target = "ref: refs/heads/" + branch;
        var heads = new List<string> { common + "/HEAD" };
        if (Directory.Exists(common + "/worktrees"))
            heads.AddRange(Directory.EnumerateDirectories(common + "/worktrees").Select(directory => directory + "/HEAD"));
        foreach (var head in heads)
        {
            try
            {
                if (File.Exists(head) && File.ReadAllText(head).Trim() == target
                    && (except is null || Normalize(Path.GetDirectoryName(head)!) != Normalize(except)))
                    return true;
            }
            catch (IOException)
            {
                return true;
            }
        }

        return false;
    }

    // ---------------------------------------------------------------- evidence

    private void RetainEvidence(WorkspaceSlotRecord slot, Guid task)
    {
        var source = slot.Path + "/.antiphon";
        if (!Directory.Exists(source))
            return;
        var taskRoot = RetainedRoot + "/" + task.ToString("N");
        var destination = taskRoot + "/" + slot.LeaseGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var used = Directory.Exists(taskRoot)
            ? Directory.EnumerateFiles(taskRoot, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length)
            : 0;
        var truncated = false;
        var files = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(slot.Path, file).Replace('\\', '/'))
            .Where(relative => relative.EndsWith(".md", StringComparison.Ordinal)
                               || Regex.IsMatch(relative, @"^\.antiphon/checkpoints/[^/]+/report\.json$"))
            .Order(StringComparer.Ordinal);
        foreach (var relative in files)
        {
            var length = new FileInfo(slot.Path + "/" + relative).Length;
            if (used + length > Settings.EvidenceCapBytes)
            {
                truncated = true;
                continue;
            }

            _fileSystem.CopyVerified(slot.Path + "/" + relative, destination + "/" + relative);
            used += length;
        }

        if (truncated)
            MutateSync(state => Attention(state, WorkspaceSlotCodes.EvidenceTruncated, slot.Id, destination,
                "retention cap " + Settings.EvidenceCapBytes + " bytes reached"));
    }

    private void PruneRetained()
    {
        if (!Directory.Exists(RetainedRoot))
            return;
        var cutoff = _clock.GetUtcNow().UtcDateTime - TimeSpan.FromDays(Settings.EvidenceRetentionDays);
        foreach (var directory in Directory.EnumerateDirectories(RetainedRoot))
        {
            if (Path.GetFileName(directory) == "quarantine")
                continue;
            try
            {
                if (Directory.GetLastWriteTimeUtc(directory) < cutoff)
                    Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // ---------------------------------------------------------------- quarantine and re-home

    /// <summary>
    /// §3.5a. The directory is locked and recorded in place, never moved or deleted. The slot keeps its id and
    /// lease generation and moves to <c>ws-NN-dK</c>; two failed creations mark only this slot Failed.
    /// </summary>
    private async Task QuarantineAndRehomeAsync(WorkspaceSlotRecord slot, string cls, string reason, string error, CancellationToken ct)
    {
        var quarantine = await PrepareQuarantineAsync(slot, cls, reason, error, ct);
        await RehomeQuarantinedSlotAsync(slot.Id, quarantine, ct);
    }

    private async Task RehomeQuarantinedSlotAsync(string slotId, QuarantinedDirectoryRecord? quarantine, CancellationToken ct)
    {
        var retired = await MutateAsync(state =>
        {
            if (quarantine is not null)
                RecordQuarantine(state, quarantine);
            var record = state.Slot(slotId)!;
            CompleteDirectColdReset(state, record, "quarantined");
            var now = _clock.GetUtcNow();
            record.Rehomes.RemoveAll(at => at < now - TimeSpan.FromHours(24));
            record.Rehomes.Add(now);
            if (record.TaskId is { } task)
                record.LastTaskId = task;
            if (record.Rehomes.Count > Settings.MaxRehomesPerSlotPerDay)
            {
                record.State = WorkspaceSlotStates.Retired;
                record.Detail = "re-homed " + record.Rehomes.Count + " times in 24 h";
                Attention(state, WorkspaceSlotCodes.Retired, record.Id, record.Path, record.Detail);
                return true;
            }

            record.State = WorkspaceSlotStates.Rehoming;
            return false;
        });
        PhaseCut?.Invoke("quarantine-recorded");
        if (!retired)
            await RehomeAsync(slotId, ct);
    }

    private async Task<QuarantinedDirectoryRecord> PrepareQuarantineAsync(
        WorkspaceSlotRecord slot, string cls, string reason, string error, CancellationToken ct)
    {
        string? head = null, branch = null;
        if (Directory.Exists(slot.Path) && File.Exists(slot.Path + "/.git"))
        {
            var rev = await SlotGitAsync(slot.Path, ct, "rev-parse", "HEAD");
            head = rev.ExitCode == 0 ? rev.Stdout.Trim() : null;
            var symbolic = await SlotGitAsync(slot.Path, ct, "symbolic-ref", "-q", "--short", "HEAD");
            branch = symbolic.ExitCode == 0 ? symbolic.Stdout.Trim() : null;
        }

        var lockReason = "antiphon quarantine " + slot.Id + " " + cls + " " + reason;
        // A linked slot path would resolve to (and lock) whatever worktree the link names.
        var linked = true;
        try { linked = IsLink(slot.Path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var locked = linked
            ? (ExitCode: 1, Stdout: "", Stderr: "slot path is a link or unreadable; not locked")
            : await RepositoryGitAsync(ct, "worktree", "lock", "--reason", lockReason, slot.Path);
        long bytes = 0;
        try { bytes = _disk.Measure(slot.Path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return new QuarantinedDirectoryRecord
        {
            DirId = Guid.NewGuid().ToString("N")[..12],
            Path = slot.Path,
            SlotId = slot.Id,
            DirectoryGeneration = slot.DirectoryGeneration,
            DirectoryIdentity = _ledger.IsDirect ? ReadDirectoryIdentity(slot.Path) : null,
            Class = cls,
            Reason = reason,
            Error = error.Length > ErrorLimit ? error[..ErrorLimit] : error,
            Branch = slot.SettledRelease ? slot.Branch ?? branch : branch ?? slot.Branch,
            Head = head,
            TaskId = slot.TaskId,
            SettledLeaseGeneration = slot.SettledRelease && cls == "custody" && reason == "lingering"
                ? slot.LeaseGeneration : null,
            Bytes = bytes,
            Locked = locked.ExitCode == 0,
            LockError = locked.ExitCode == 0 ? null : Bound(locked.Stderr),
            At = _clock.GetUtcNow(),
        };
    }

    private void RecordQuarantine(WorkspaceSlotLedgerState state, QuarantinedDirectoryRecord entry)
    {
        state.QuarantinedDirectories.Add(entry);
        if (entry.Class == "custody")
            Attention(state, WorkspaceSlotCodes.Quarantined, entry.SlotId, entry.Path, entry.Reason);
        Attention(state, WorkspaceSlotCodes.Rehomed, entry.SlotId, entry.Path, entry.Class + " " + entry.Reason);
    }

    private async Task RehomeAsync(string slotId, CancellationToken ct)
    {
        var slot = _ledger.Read().Slot(slotId)!;
        string published;
        try
        {
            published = await PublishedShaAsync(ct);
        }
        catch (PhoneHomeAdmissionException ex)
        {
            await MutateAsync(state => Fail(state, slotId, "re-home failed: " + ex.Message));
            return;
        }

        var generation = slot.DirectoryGeneration;
        for (var tries = 0; tries < 2; tries++)
        {
            generation++;
            var path = _service.WorktreeRoot + "/" + slot.Id + "-d" + generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
            while (Directory.Exists(path))
            {
                generation++;
                path = _service.WorktreeRoot + "/" + slot.Id + "-d" + generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            var add = await RepositoryGitAsync(ct, "worktree", "add", "--detach", path, published);
            if (add.ExitCode != 0 || !await StampDirectoryAsync(path, slot.Id, generation, ct))
                continue;
            var created = generation;
            await MutateAsync(state =>
            {
                var record = state.Slot(slotId)!;
                MarkFree(record);
                record.Path = path;
                record.DirectoryGeneration = created;
                record.LastPreparationId = null;
                record.LastResetKind = "rehome";
            });
            SignalFreed();
            return;
        }

        await MutateAsync(state => Fail(state, slotId, "both replacement directories failed"));
    }

    private void Fail(WorkspaceSlotLedgerState state, string slotId, string detail)
    {
        var record = state.Slot(slotId)!;
        if (record.TaskId is { } task)
            record.LastTaskId = task;
        record.State = WorkspaceSlotStates.Failed;
        record.Detail = detail;
        Attention(state, WorkspaceSlotCodes.RehomeFailed, record.Id, record.Path, detail);
    }

    public async Task<PhoneHomeWorkspaceSlotQuarantineReleaseResponse> ReleaseQuarantineAsync(
        PhoneHomeWorkspaceSlotQuarantineReleaseRequest request, CancellationToken ct, bool requireGeneration = false)
    {
        var entry = _ledger.Read().QuarantinedDirectories.FirstOrDefault(item => item.DirId == request.DirId && item.IsOpen)
                    ?? throw Refuse("Quarantined directory " + request.DirId + " is not open.");
        if (requireGeneration)
        {
            if (request.DirectoryGeneration != entry.DirectoryGeneration)
                throw Refuse(WorkspaceSlotCodes.GenerationMismatch);
            RequireQuarantineOwner(entry);
        }
        switch (request.Disposition)
        {
            case "Pushed":
                if (await UnpushedAsync(entry.Path, entry.Branch, ct) is { } unpushed)
                    return new(entry.DirId, "refused", unpushed);
                if (await DirtAsync(entry.Path, ct) is { } dirt)
                    return new(entry.DirId, "refused", "dirty: " + dirt);
                break;
            case "AcceptLoss":
                RetainLoss(entry, await LossAsync(entry, ct));
                break;
            case "Removed":
                break;
            default:
                throw Refuse("Disposition must be Pushed, AcceptLoss or Removed.");
        }

        return await RemoveQuarantineAsync(entry, request.Disposition, request.Reason, ct);
    }

    private async Task<PhoneHomeWorkspaceSlotQuarantineReleaseResponse> RemoveQuarantineAsync(
        QuarantinedDirectoryRecord entry, string disposition, string reason, CancellationToken ct, bool automatic = false)
    {
        PhaseCut?.Invoke("before-quarantine-removal");
        if (_ledger.IsDirect)
            RequireQuarantineOwner(entry);
        if (!automatic)
            await RepositoryGitAsync(ct, "worktree", "unlock", entry.Path);
        var remove = await RepositoryGitAsync(ct, "worktree", "remove", "--force", "--force", entry.Path);
        if (remove.ExitCode != 0 || Directory.Exists(entry.Path))
        {
            await RepositoryGitAsync(ct, "worktree", "lock", "--reason", "antiphon quarantine " + entry.SlotId + " " + entry.Class + " " + entry.Reason, entry.Path);
            var detail = Bound(remove.Stderr);
            await MutateAsync(state => state.QuarantinedDirectories.First(item => item.DirId == entry.DirId).Outcome = "removal_failed: " + detail);
            return new(entry.DirId, "removal_failed", detail);
        }

        if (!automatic)
            await RepositoryGitAsync(ct, "worktree", "prune");
        await CloseQuarantineAsync(entry, disposition, reason, automatic);
        return new(entry.DirId, "removed");
    }

    private void RequireQuarantineOwner(QuarantinedDirectoryRecord entry)
    {
        var state = _ledger.Read();
        if (!state.QuarantinedDirectories.Any(item => item.DirId == entry.DirId && item.IsOpen
                && item.DirectoryGeneration == entry.DirectoryGeneration && item.DirectoryIdentity == entry.DirectoryIdentity
                && RunnerWorkspaceService.PathsEqual(item.Path, entry.Path))
            || state.Slots.Any(slot => WorkspaceSlotStates.IsActive(slot.State) && RunnerWorkspaceService.PathsEqual(slot.Path, entry.Path))
            || ProveOwnership(new WorkspaceSlotRecord
            {
                Id = entry.SlotId, Path = entry.Path, DirectoryGeneration = entry.DirectoryGeneration,
            }).Owned is null
            || entry.DirectoryIdentity is null || entry.DirectoryIdentity != ReadDirectoryIdentity(entry.Path))
            throw Refuse(WorkspaceSlotCodes.GenerationMismatch);
    }

    private static string? ReadDirectoryIdentity(string path)
    {
        try { return RunnerWorkspaceNoFollowDelete.Identity(path, directStore: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
    }

    private Task CloseQuarantineAsync(QuarantinedDirectoryRecord entry, string disposition, string reason, bool automatic) =>
        MutateAsync(state =>
        {
            var record = state.QuarantinedDirectories.First(item => item.DirId == entry.DirId);
            if (!record.IsOpen)
                return;
            record.Disposition = disposition;
            record.ClosedAt = _clock.GetUtcNow();
            record.Outcome = "removed: " + reason;
            if (automatic)
                Attention(state, WorkspaceSlotCodes.QuarantineAutoReleased, entry.SlotId, entry.Path, entry.DirId);
        });

    private async Task RecheckSettledQuarantinesAsync(CancellationToken ct)
    {
        var entries = _ledger.Read().QuarantinedDirectories
            .Where(entry => entry.IsOpen && entry.SettledLeaseGeneration > 0 && entry.TaskId.HasValue
                && entry.Class == "custody" && entry.Reason == "lingering")
            .OrderBy(entry => entry.LastAutoCheckAt).ThenBy(entry => entry.At)
            .Take(QuarantineChecksPerPass).ToList();
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            string? held;
            try
            {
                held = await CheckAndRemoveSettledQuarantineAsync(entry, ct);
            }
            catch (PhoneHomeAdmissionException)
            {
                held = "git_unavailable";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                held = "filesystem_unreadable";
            }

            if (held is not null)
                await MutateAsync(state =>
                {
                    var record = state.QuarantinedDirectories.First(item => item.DirId == entry.DirId);
                    record.LastAutoCheckAt = _clock.GetUtcNow();
                    record.Outcome = "automatic: " + held;
                });
            _logger?.LogInformation(
                "Workspace slot quarantine {DirId} slot {SlotId} task {TaskId} automatic recheck: {Outcome}",
                entry.DirId, entry.SlotId, entry.TaskId, held ?? "removed");
        }
    }

    // Null is confirmed removal. Any other result leaves the quarantine open with a stable reason.
    private async Task<string?> CheckAndRemoveSettledQuarantineAsync(QuarantinedDirectoryRecord entry, CancellationToken ct)
    {
        if (_ledger.Read().Slots.Any(slot => WorkspaceSlotStates.IsActive(slot.State)
            && RunnerWorkspaceService.PathsEqual(slot.Path, entry.Path)))
            return "active_slot";

        var gate = _service.WorkspaceUseGate;
        await using var admission = gate is null ? null : await gate.TryAcquireSlotQuarantineRemovalAsync(entry.Path, ct);
        if (gate is not null && admission is null)
            return "workspace_in_use_or_unknown";

        if (entry.AutoRemovalStarted && !Path.Exists(entry.Path))
        {
            // The previous process may have removed the directory and registration before recording the outcome.
            var registration = await RepositoryGitAsync(ct, "worktree", "list", "--porcelain", "-z");
            if (registration.ExitCode == 0
                && !registration.Stdout.Split('\0').Any(field => field.StartsWith("worktree ", StringComparison.Ordinal)
                    && RunnerWorkspaceService.PathsEqual(field["worktree ".Length..], entry.Path))
                && !Directory.EnumerateFileSystemEntries(_service.WorktreeRoot).Any(path =>
                    RunnerWorkspaceService.PathsEqual(path, entry.Path)))
            {
                await CloseQuarantineAsync(entry, "Pushed", AutomaticQuarantineReason, automatic: true);
                return null;
            }
        }

        var lease = new WorkspaceSlotRecord
        {
            Id = entry.SlotId,
            Path = entry.Path,
            TaskId = entry.TaskId,
            DirectoryGeneration = entry.DirectoryGeneration,
            LeaseGeneration = entry.SettledLeaseGeneration!.Value,
        };
        if (ProveOwnership(lease, requireLease: true).Owned is not { } owned)
            return "identity";
        var scan = ScanHolders(entry.Path);
        if (!scan.Complete || scan.Holders.Count > 0)
            return scan.Complete ? "holders" : "holder_scan_incomplete";

        // Refresh the same origin head namespace used by Pushed. A failed fetch or a deleted origin
        // ref must not let a stale remote-tracking ref supply automatic removal authority.
        using var refreshBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        refreshBudget.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var fetch = await RepositoryGitAsync(refreshBudget.Token, "fetch", "--atomic", "--prune", "--no-tags", "origin",
                "+refs/heads/*:refs/remotes/origin/*");
            if (fetch.ExitCode != 0)
                return "origin_unavailable";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "origin_unavailable";
        }
        catch (PhoneHomeAdmissionException)
        {
            return "origin_unavailable";
        }

        if (entry.Head is null || string.IsNullOrEmpty(entry.Branch)
            || await UnpushedAsync(entry.Path, entry.Branch, ct, fetch: false, quarantineHead: entry.Head) is not null)
            return "unpushed_or_history_unknown";
        if (MarkerIn(owned.AdminDir) is not null || await DirtAsync(entry.Path, ct, verifyTrackedIndex: true) is not null)
            return "dirty_or_status_unknown";

        try { RetainEvidence(lease, entry.TaskId!.Value); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "evidence_retention_failed"; }

        scan = ScanHolders(entry.Path);
        if (!scan.Complete || scan.Holders.Count > 0)
            return scan.Complete ? "holders" : "holder_scan_incomplete";
        await MutateAsync(state => state.QuarantinedDirectories.First(item => item.DirId == entry.DirId).AutoRemovalStarted = true);
        var result = await RemoveQuarantineAsync(entry, "Pushed", AutomaticQuarantineReason, ct, automatic: true);
        return result.Outcome == "removed" ? null : result.Outcome;
    }

    private async Task<(string Diff, string Untracked, string Commits)> LossAsync(QuarantinedDirectoryRecord entry, CancellationToken ct)
    {
        var diff = await SlotGitAsync(entry.Path, ct, "diff", "HEAD", "--binary");
        var untracked = await SlotGitAsync(entry.Path, ct, "ls-files", "--others", "--exclude-standard");
        var commits = await SlotGitAsync(entry.Path, ct, "log", "-p", "--binary", "HEAD", "--not", "--remotes=origin");
        if (diff.ExitCode != 0 || untracked.ExitCode != 0)
            throw Refuse("The quarantined directory's diff could not be read; nothing was removed.");
        return (diff.Stdout, untracked.Stdout, commits.ExitCode == 0 ? commits.Stdout : "");
    }

    private void RetainLoss(QuarantinedDirectoryRecord entry, (string Diff, string Untracked, string Commits) loss)
    {
        var root = RetainedRoot + "/quarantine/" + entry.DirId;
        _fileSystem.CreateDirectory(root);
        File.WriteAllText(root + "/diff.patch", loss.Diff);
        File.WriteAllText(root + "/untracked.txt", loss.Untracked);
        File.WriteAllText(root + "/commits.patch", loss.Commits);
        File.WriteAllText(root + "/head.txt", (entry.Head ?? "") + "\n" + entry.Path + "\n");
        foreach (var name in loss.Untracked.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var source = entry.Path + "/" + name;
            if (File.Exists(source))
                _fileSystem.CopyVerified(source, root + "/untracked/" + name);
        }
    }

    // ---------------------------------------------------------------- cold reset

    public async Task<PhoneHomeWorkspaceSlotColdResetResponse> ColdResetAsync(
        PhoneHomeWorkspaceSlotColdResetRequest request, CancellationToken ct)
    {
        var outcomes = new List<PhoneHomeWorkspaceSlotColdResetOutcome>();
        var run = new List<WorkspaceSlotRecord>();
        // D-10: a held or unreadable qualification lock records pending and does not consume the request.
        var fenceHeld = _fence.Held();
        var record = new WorkspaceSlotColdResetRecord
        {
            RequestId = request.RequestId.ToString("D"),
            Requester = request.Requester,
            Reason = request.Reason,
            At = _clock.GetUtcNow(),
        };
        await MutateAsync(state =>
        {
            var targets = request.All
                ? state.Slots.Where(slot => WorkspaceSlotStates.IsActive(slot.State)).Select(slot => slot.Id).ToList()
                : (request.Slots ?? []).ToList();
            if (state.ColdResetRequests.Contains(record.RequestId))
            {
                outcomes.AddRange(targets.Select(id => new PhoneHomeWorkspaceSlotColdResetOutcome(id, "duplicate")));
                return;
            }

            if (fenceHeld)
            {
                foreach (var id in targets)
                {
                    var held = state.Slot(id);
                    if (held is null || !WorkspaceSlotStates.IsActive(held.State))
                        outcomes.Add(new(id, "unknown"));
                    else
                    {
                        held.ColdResetPending ??= record;
                        outcomes.Add(new(id, "pending"));
                    }
                }

                return;
            }

            state.ColdResetRequests.Add(record.RequestId);
            foreach (var id in targets)
            {
                var slot = state.Slot(id);
                if (slot is null || !WorkspaceSlotStates.IsActive(slot.State))
                {
                    outcomes.Add(new(id, "unknown"));
                }
                else if (slot.State == WorkspaceSlotStates.Free)
                {
                    slot.State = WorkspaceSlotStates.ColdResetting;
                    run.Add(Clone(slot));
                    outcomes.Add(new(id, "cold_reset"));
                }
                else
                {
                    // Never while leased: it runs inside that slot's release, before the slot is Free.
                    slot.ColdResetPending ??= record;
                    outcomes.Add(new(id, "pending"));
                }
            }
        });

        foreach (var slot in run)
        {
            PhaseCut?.Invoke("cold-resetting");
            var (failure, _) = await CleanColdSlotAsync(slot, ct, direct: false);
            if (failure is not null)
            {
                await QuarantineAndRehomeAsync(slot, failure.Class, failure.Reason, failure.Detail, ct);
                var index = outcomes.FindIndex(item => item.SlotId == slot.Id);
                outcomes[index] = new(slot.Id, "quarantined");
                continue;
            }

            await MutateAsync(state =>
            {
                var current = state.Slot(slot.Id)!;
                current.State = WorkspaceSlotStates.Free;
                current.LastColdReset = record;
                current.LastResetKind = "cold";
                current.ColdResetPending = null;
            });
            SignalFreed();
        }

        return new PhoneHomeWorkspaceSlotColdResetResponse(request.RequestId, outcomes);
    }

    internal void RequireDirectColdReset(PhoneHomeWorkspaceSlotColdResetRequest request) =>
        ReadDirectColdReset(_ledger.Read(), request);

    private DirectColdResetReceipt? ReadDirectColdReset(
        WorkspaceSlotLedgerState state, PhoneHomeWorkspaceSlotColdResetRequest request)
    {
        if (request.RequestId == Guid.Empty || request.All || request.Targets is not { Count: > 0 } targets
            || targets.Any(target => target is null || string.IsNullOrWhiteSpace(target.SlotId) || target.Generation <= 0 || target.PreparationId == Guid.Empty))
            throw Refuse(WorkspaceSlotCodes.GenerationMismatch);
        var ids = targets.Select(target => target.SlotId).ToHashSet(StringComparer.Ordinal);
        if (ids.Count != targets.Count || request.Slots is { } named && !ids.SetEquals(named))
            throw Refuse(WorkspaceSlotCodes.GenerationMismatch);

        var receipt = state.DirectColdResetReceipts?.GetValueOrDefault(request.RequestId);
        if (receipt is not null && !receipt.Targets.SequenceEqual(targets))
            throw Refuse(WorkspaceSlotCodes.GenerationMismatch);
        foreach (var target in targets)
        {
            if (receipt?.Completed.ContainsKey(target.SlotId) == true)
                continue;
            var slot = state.Slot(target.SlotId);
            if (slot is null || target.Generation != slot.LeaseGeneration
                || (slot.PreparationId ?? slot.LastPreparationId) != target.PreparationId
                || slot.State is not (WorkspaceSlotStates.Free or WorkspaceSlotStates.Leased or WorkspaceSlotStates.ColdResetting)
                || slot.ReleaseRequested
                || slot.ColdResetPending is { BoundToLease: true } pending && pending.RequestId != request.RequestId.ToString("D")
                || ProveOwnership(slot, requireLease: slot.State == WorkspaceSlotStates.Leased).Owned is null)
                throw Refuse(WorkspaceSlotCodes.GenerationMismatch);
        }
        return receipt;
    }

    internal async Task<PhoneHomeWorkspaceSlotColdResetResponse> ColdResetDirectAsync(
        PhoneHomeWorkspaceSlotColdResetRequest request, CancellationToken ct)
    {
        var state = _ledger.Read();
        var receipt = ReadDirectColdReset(state, request);
        var intent = new WorkspaceSlotColdResetRecord
        {
            RequestId = request.RequestId.ToString("D"), Requester = request.Requester,
            Reason = request.Reason, At = _clock.GetUtcNow(), BoundToLease = true,
        };
        var outcomes = new List<PhoneHomeWorkspaceSlotColdResetOutcome>();
        foreach (var target in request.Targets!)
        {
            if (receipt?.Completed.TryGetValue(target.SlotId, out var completed) == true)
            {
                outcomes.Add(new(target.SlotId, completed));
                continue;
            }

            var slot = state.Slot(target.SlotId)!;
            var outcome = "pending";
            var leased = slot.State == WorkspaceSlotStates.Leased;
            if (leased || !_fence.Held())
            {
                slot = await MutateAsync(current =>
                {
                    var receipts = current.DirectColdResetReceipts ??= [];
                    receipts.TryAdd(request.RequestId, new(request.Targets!, []));
                    var row = current.Slot(target.SlotId)!;
                    row.ColdResetPending = intent;
                    if (!leased)
                        row.State = WorkspaceSlotStates.ColdResetting;
                    return Clone(row);
                });
                if (!leased)
                    outcome = await FinishDirectColdResetAsync(slot, ct);
            }
            outcomes.Add(new(target.SlotId, outcome));
        }
        return new(request.RequestId, outcomes);
    }

    private async Task<string> FinishDirectColdResetAsync(WorkspaceSlotRecord slot, CancellationToken ct)
    {
        PhaseCut?.Invoke("cold-resetting");
        ct.ThrowIfCancellationRequested();
        var (failure, fenced) = await CleanColdSlotAsync(slot, ct, direct: true);
        if (failure is not null)
        {
            await QuarantineAndRehomeAsync(slot, failure.Class, failure.Reason, failure.Detail, ct);
            return "quarantined";
        }
        await MutateAsync(state =>
        {
            var current = state.Slot(slot.Id)!;
            current.State = WorkspaceSlotStates.Free;
            if (fenced)
                return;
            current.LastColdReset = Stamp(current.ColdResetPending!);
            current.LastResetKind = "cold";
            CompleteDirectColdReset(state, current, "cold_reset");
        });
        SignalFreed();
        return fenced ? "pending" : "cold_reset";
    }

    private static void CompleteDirectColdReset(WorkspaceSlotLedgerState state, WorkspaceSlotRecord slot, string outcome)
    {
        if (slot.ColdResetPending is not { BoundToLease: true } intent)
            return;
        if (Guid.TryParse(intent.RequestId, out var id) && state.DirectColdResetReceipts?.GetValueOrDefault(id) is { } receipt)
            receipt.Completed.Add(slot.Id, outcome);
        slot.ColdResetPending = null;
    }

    // Cold reset uses the lease's preflight and preserves any directory the lease would quarantine.
    private async Task<(Failure? Failure, bool Fenced)> CleanColdSlotAsync(
        WorkspaceSlotRecord slot, CancellationToken ct, bool direct)
    {
        if (direct && _fence.Held())
            return (null, true);
        var failure = await PreflightFreeAsync(slot, ct);
        if (failure is not null)
            return (failure, false);

        var owned = ProveOwnership(slot);
        if (direct && _fence.Held())
            return (null, true);
        var clean = owned.Owned is { } proven
            ? await SlotGitAsync(proven.Path, ct, [.. WorkspaceSlotResetPolicy.CleanArguments(cold: true)])
            : (ExitCode: 1, Stdout: "", Stderr: owned.Failure!.Detail);
        failure = clean.ExitCode != 0
            ? new Failure("filesystem", "cold-reset", "clean: " + Bound(clean.Stderr))
            : await CheckFreeAsync(slot, ct);
        return (failure, false);
    }


    // ---------------------------------------------------------------- maintenance and recovery

    /// <summary>Pool maintenance on slot operations: schedule marks, deferred releases, quarantine rechecks, idle retirement.</summary>
    public async Task MaintainAsync(CancellationToken ct)
    {
        if (_ledger.IsDirect)
            foreach (var slot in _ledger.Read().Slots.Where(IsDirectResetInProgress))
                await FinishDirectColdResetAsync(slot, ct);
        await MarkScheduleAsync();
        var now = _clock.GetUtcNow();
        foreach (var slot in _ledger.Read().Slots.Where(slot => slot.State == WorkspaceSlotStates.Leased
                     && slot.ReleaseRequested && slot.NextLingerAt <= now).ToList())
            await SettleAsync(slot.Id, allowDefer: true, ct);
        await RecheckSettledQuarantinesAsync(ct);
        await RetireIdleAsync(ct);
        PruneRetained();
    }

    private Task MarkScheduleAsync() => MutateAsync(state =>
    {
        // D-10: record the scheduled mark while a qualification lock is held. The wipe itself waits
        // in the lease and release, which leave ColdResetPending set until the lock is gone.
        if (LatestBoundary(_clock.GetUtcNow()) is not { } boundary)
            return;
        if (state.LastScheduledBoundary is null)
        {
            state.LastScheduledBoundary = boundary;
            return;
        }

        if (boundary <= state.LastScheduledBoundary)
            return;
        var record = new WorkspaceSlotColdResetRecord
        {
            RequestId = "schedule:" + boundary.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            Requester = "schedule",
            Reason = Settings.ColdResetSchedule + " cold reset",
            At = _clock.GetUtcNow(),
        };
        foreach (var slot in state.Slots.Where(slot => WorkspaceSlotStates.IsActive(slot.State)))
            slot.ColdResetPending ??= record;
        state.ScheduledMarks++;
        state.LastScheduledBoundary = boundary;
    });

    private DateTimeOffset? LatestBoundary(DateTimeOffset now)
    {
        var hour = Math.Clamp(Settings.ColdResetHourUtc, 0, 23);
        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero).AddHours(hour);
        switch (Settings.ColdResetSchedule)
        {
            case "Daily":
                return today <= now ? today : today.AddDays(-1);
            case "Weekly":
                var back = ((int)now.UtcDateTime.DayOfWeek - (int)Settings.ColdResetDayOfWeek + 7) % 7;
                var candidate = today.AddDays(-back);
                return candidate <= now ? candidate : candidate.AddDays(-7);
            default:
                return null;
        }
    }

    private async Task RetireIdleAsync(CancellationToken ct)
    {
        while (true)
        {
            var candidate = await MutateAsync(state =>
            {
                var active = state.Slots.Where(slot => WorkspaceSlotStates.IsActive(slot.State)).ToList();
                if (active.Count <= Target)
                    return null;
                var cutoff = _clock.GetUtcNow() - TimeSpan.FromHours(Settings.IdleRetireHours);
                var slot = active.Where(item => item.State == WorkspaceSlotStates.Free && item.IdleSince <= cutoff
                        && item.ColdResetPending?.BoundToLease != true)
                    .OrderByDescending(item => item.Number).FirstOrDefault();
                if (slot is null)
                    return null;
                slot.State = WorkspaceSlotStates.Retiring;
                return Clone(slot);
            });
            if (candidate is null)
                return;

            var failure = await PreflightFreeAsync(candidate, ct);
            if (failure is null)
            {
                var remove = await RepositoryGitAsync(ct, "worktree", "remove", "--force", candidate.Path);
                if (remove.ExitCode != 0 || Directory.Exists(candidate.Path))
                    failure = new Failure("filesystem", "retire", "worktree remove: " + Bound(remove.Stderr));
            }

            var quarantine = failure is null ? null
                : await PrepareQuarantineAsync(candidate, failure.Class, failure.Reason, failure.Detail, ct);
            await MutateAsync(state =>
            {
                if (quarantine is not null)
                    RecordQuarantine(state, quarantine);
                var record = state.Slot(candidate.Id)!;
                record.State = WorkspaceSlotStates.Retired;
                record.Detail = failure is null ? "idle retirement" : "retired; directory quarantined";
            });
        }
    }

    /// <summary>
    /// §3.5 crash recovery. Every slot in a transitional state, and every Leased slot the server did not
    /// confirm (when <paramref name="confirmed"/> is given), is settled by the release check: reset to Free
    /// or quarantined and re-homed. Null (a plain restart) KEEPS every Leased slot: the runner cannot tell a
    /// terminal task from a queued one, and the server still owes the release. The task row keeps the runner
    /// id, slot id and generation with no release stamp, so the reconciler releases it once the task is
    /// terminal and a drain re-arm releases it on this runner before the task may move (D-3, review 3a354688).
    /// </summary>
    public async Task RecoverAsync(IReadOnlyCollection<(string SlotId, int Generation)>? confirmed, CancellationToken ct)
    {
        foreach (var slot in _ledger.Read().Slots.ToList())
        {
            switch (slot.State)
            {
                case WorkspaceSlotStates.ColdResetting when _ledger.IsDirect && IsDirectResetInProgress(slot):
                    await FinishDirectColdResetAsync(slot, ct);
                    break;
                case WorkspaceSlotStates.Leasing or WorkspaceSlotStates.Releasing or WorkspaceSlotStates.ColdResetting:
                    await SettleAsync(slot.Id, allowDefer: false, ct);
                    break;
                case WorkspaceSlotStates.Leased when confirmed is not null && !confirmed.Contains((slot.Id, slot.LeaseGeneration)):
                    await SettleAsync(slot.Id, allowDefer: false, ct);
                    break;
                case WorkspaceSlotStates.Rehoming:
                    await RehomeAsync(slot.Id, ct);
                    break;
                case WorkspaceSlotStates.Retiring:
                    await MutateAsync(state => state.Slot(slot.Id)!.State = WorkspaceSlotStates.Free);
                    break;
            }
        }
    }

    public async Task StartAsync(CancellationToken ct)
    {
        await RecoverAsync(null, ct);
        await MaintainAsync(ct);
    }

    private static bool IsDirectResetInProgress(WorkspaceSlotRecord slot) =>
        slot.State == WorkspaceSlotStates.ColdResetting && slot.ColdResetPending?.BoundToLease == true;

    // ---------------------------------------------------------------- git and ledger plumbing

    /// <summary>CARD-1817. The repository lock is the runner's lease. Maintenance skips while it is held.</summary>
    internal async Task RunUnderRepositoryLockAsync(Func<Task> action, CancellationToken ct)
    {
        await _repository.WaitAsync(ct);
        using var lease = _activity?.EnterLease();
        try { await action(); }
        finally { _repository.Release(); }
    }

    private async Task FetchExactAsync(string branch, string sha, CancellationToken ct)
    {
        await _repository.WaitAsync(ct);
        using var lease = _activity?.EnterLease();
        try
        {
            var fetch = await SlotGitAsync(_service.PrimaryRepository, ct, "fetch", "origin",
                "+refs/heads/" + branch + ":refs/remotes/origin/" + branch);
            if (fetch.ExitCode != 0)
                throw Refuse("Mirror fetch failed: " + Bound(fetch.Stderr));
            // G-27: the fetched tip must be exactly the sha the desktop pushed.
            var tip = await SlotGitAsync(_service.PrimaryRepository, ct, "rev-parse", "refs/remotes/origin/" + branch);
            if (tip.ExitCode != 0 || tip.Stdout.Trim() != sha)
                throw Refuse($"Fetched tip of {branch} is not {sha}.");
        }
        finally
        {
            _repository.Release();
        }
    }

    /// <summary>D-9: Free slots park detached at the fetched published-branch tip.</summary>
    private async Task<string> PublishedShaAsync(CancellationToken ct)
    {
        var branch = _service.PublishedBranch;
        await RepositoryGitAsync(ct, "fetch", "origin", "+refs/heads/" + branch + ":refs/remotes/origin/" + branch);
        var tip = await SlotGitAsync(_service.PrimaryRepository, ct, "rev-parse", "refs/remotes/origin/" + branch);
        if (tip.ExitCode != 0 || tip.Stdout.Trim().Length != 40)
            throw Refuse("The published branch " + branch + " has no fetched tip.");
        return tip.Stdout.Trim();
    }

    /// <summary>
    /// CARD-0824 S3. Every slot git call opts into long paths. Legacy <c>task-&lt;id&gt;</c> mirrors call
    /// <see cref="RunnerWorkspaceService.GitAsync"/> directly and stay byte-identical.
    /// </summary>
    private Task<(int ExitCode, string Stdout, string Stderr)> SlotGitAsync(
        string workingDirectory, CancellationToken ct, params string[] args) =>
        _service.GitAsync(workingDirectory, ct, ["-c", "core.longpaths=true", ..args]);

    private async Task<(int ExitCode, string Stdout, string Stderr)> RepositoryGitAsync(CancellationToken ct, params string[] args)
    {
        await _repository.WaitAsync(ct);
        using var lease = _activity?.EnterLease();
        try
        {
            return await SlotGitAsync(_service.PrimaryRepository, ct, args);
        }
        finally
        {
            _repository.Release();
        }
    }

    private async Task<string?> GitDirectoryAsync(string path, CancellationToken ct)
    {
        if (!Directory.Exists(path))
            return null;
        var gitDir = await SlotGitAsync(path, ct, "rev-parse", "--path-format=absolute", "--git-dir");
        return gitDir.ExitCode == 0 && gitDir.Stdout.Trim().Length > 0 ? Normalize(gitDir.Stdout.Trim()) : null;
    }

    private async Task MutateAsync(Action<WorkspaceSlotLedgerState> change)
    {
        await _lock.WaitAsync();
        try
        {
            var state = _ledger.Read();
            change(state);
            _ledger.Write(state);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<T> MutateAsync<T>(Func<WorkspaceSlotLedgerState, T> change)
    {
        await _lock.WaitAsync();
        try
        {
            var state = _ledger.Read();
            var result = change(state);
            _ledger.Write(state);
            return result;
        }
        finally
        {
            _lock.Release();
        }
    }

    private void MutateSync(Action<WorkspaceSlotLedgerState> change)
    {
        _lock.Wait();
        try
        {
            var state = _ledger.Read();
            change(state);
            _ledger.Write(state);
        }
        finally
        {
            _lock.Release();
        }
    }

    private void Attention(WorkspaceSlotLedgerState state, string key, string slotId, string? path, string? detail) =>
        state.Attention.Add(new WorkspaceSlotAttention { Key = key, SlotId = slotId, Path = path, Detail = detail, At = _clock.GetUtcNow() });

    private WorkspaceSlotColdResetRecord Stamp(WorkspaceSlotColdResetRecord pending) => new()
    {
        RequestId = pending.RequestId,
        Requester = pending.Requester,
        Reason = pending.Reason,
        At = _clock.GetUtcNow(),
    };

    private void SignalFreed() =>
        Interlocked.Exchange(ref _freed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    private static WorkspaceSlotRecord Clone(WorkspaceSlotRecord record) =>
        JsonSerializer.Deserialize<WorkspaceSlotRecord>(JsonSerializer.Serialize(record, StampJson), StampJson)!;

    private static void DeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).Replace('\\', '/');

    private static string Bound(string text)
    {
        var trimmed = text.Replace("\r", "").Trim();
        return trimmed.Length > ErrorLimit ? trimmed[..ErrorLimit] : trimmed;
    }

    private static PhoneHomeAdmissionException Refuse(string message) =>
        new(PhoneHomeProblemTypes.UnsupportedTarget, message, 409);
}
