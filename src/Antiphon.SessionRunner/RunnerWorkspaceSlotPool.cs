using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.GitInProcess;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>A lease request after the runner's admission (name, sha, branch, repository) passed.</summary>
public sealed record WorkspaceSlotLeaseRequest(
    Guid TaskId, Guid PreparationId, string Branch, string Sha, bool Cold = false, int? BoundAttempt = null,
    WorkspaceSlotRecipient? Recipient = null);

public sealed record WorkspaceSlotLease(string SlotId, int Generation, string Path);

/// <summary>
/// CARD-0824 S1. The runner's bounded pool of reusable workspace slots (<c>&lt;allowed&gt;/worktrees/ws-NN</c>).
///
/// A lease resets a Free slot to the exact requested sha and branch with a clean tree; only native build
/// output survives a warm reset (§3.4). A release first proves nothing is lost: no lingering process, no
/// commit outside origin in the slot's own history (CARD-2689 preservation check), no dirt. Otherwise the DIRECTORY is quarantined in
/// place, locked and reported, and the slot is re-homed to <c>ws-NN-dK</c> (§3.5a). The pool grows bounded
/// overflow slots when every slot is leased (§3.2a) and cold-resets only on request, schedule or pre-rc
/// (§3.12), never while leased. The ledger journals every transition before the git work it announces.
/// Resets, re-homes and overflow creation are git and filesystem work only and take no build slot.
/// </summary>
public sealed partial class RunnerWorkspaceSlotPool : IDisposable
{
    private const long GiB = 1024L * 1024 * 1024;
    private const int ErrorLimit = 4096;
    private const int QuarantineChecksPerPass = 4;
    private const int HistoryChecksPerPass = 3;
    private const string CheckpointOutputLock = "antiphon-build-output.lock";
    private const int ResetIncompleteScanRetries = 2;
    private const string AutomaticQuarantineReason = "automatic settled-task recheck";
    private static readonly Regex SlotLeaf = new(@"^(?<id>ws-(?<n>[0-9]{2,}))(-d(?<k>[0-9]+))?$", RegexOptions.Compiled);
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
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _spillGates = new();
    // Under the dispatcher's mutation lock. Releasing survives a restart, this writer does not.
    private sealed record Cleaner(string? Branch, RunSlotCleanup Outside)
    {
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private readonly Dictionary<string, Cleaner> _cleaning = [];
    // Repository-level git (fetch, worktree add/remove/lock) is serialized; per-slot git is not.
    private readonly SemaphoreSlim _repository = new(1, 1);
    // One quarantine removal at a time. A second sweep records the refusal and does not wait.
    private int _quarantineRemoval;
    private readonly RunnerRepositoryActivity? _activity;
    private readonly ILogger? _logger;
    private TaskCompletionSource _freed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private const long TransitionWarningSeconds = 300;
    private volatile WorkspaceSlotTransition[]? _transitions;
    private DateTimeOffset? _legacySince;
    internal string? RunnerId { get; set; }

    public RunnerWorkspaceSlotPool(
        RunnerWorkspaceService service, PhoneHomeWorkspaceSlotSettings settings, int capacity,
        TimeProvider? clock = null, IWorkspaceSlotFileSystem? fileSystem = null,
        IWorkspaceSlotProcessProbe? processes = null, IWorkspaceSlotDiskProbe? disk = null,
        RunnerRepositoryActivity? activity = null, IWorkspaceSlotFence? fence = null, ILogger? logger = null,
        RunnerWorkspaceSlotLedger? ledger = null)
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
        _ledger = ledger ?? RunnerWorkspaceSlotLedger.ForWorkspace(service.AllowedRoot);
        _ledger.ColdResetDropped = (request, slots) => _logger?.LogWarning(
            "Dropped the pending cold reset {RequestId} of slots {Slots}: an older version asked for more than one slot",
            request, string.Join(",", slots));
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
    internal Action<string>? BeforeTrimEntry { get; set; }
    /// <summary>Test seam: the owner stamp of this slot directory is read next.</summary>
    internal Action<string>? ReadingOwnerStamp { get; set; }
    /// <summary>Test seam: a clean's candidate passed its checks and is deleted next.</summary>
    internal Action<string>? BeforeCandidate { get; set; }
    internal Func<string[]>? ReadMounts { get; set; }
    internal Func<int, string, ulong?>? ReadMountId { get; set; }

    /// <summary>Test seam: invoked when a lease starts waiting for a Releasing slot (after its timer exists).</summary>
    internal Action? WaitingForRelease { get; set; }

    public WorkspaceSlotLedgerState Ledger() => _ledger.Read();

    // After adoption, before the first connection. A missing ledger is a known empty pool.
    internal void SeedTransitions()
    {
        try { _transitions = CaptureTransitions(_ledger.LoadIfPresent() ?? new()); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            _transitions = null;
            _logger?.LogWarning(ex, "Could not read workspace slot transitions for runner {Runner}", RunnerId);
        }
    }

    // The heartbeat only reads a published snapshot. It never waits for Git or the writer.
    internal IReadOnlyList<WorkspaceSlotTransition>? OverdueTransitions()
    {
        var now = _clock.GetUtcNow();
        return _transitions?.Select(row => row with { AgeSeconds = AgeSeconds(now, row.SinceUtc) })
            .Where(row => row.AgeSeconds >= TransitionWarningSeconds).ToArray();
    }

    private static long AgeSeconds(DateTimeOffset now, DateTimeOffset since) =>
        Math.Max(0, (now - since).Ticks / TimeSpan.TicksPerSecond);

    private static bool IsTransition(WorkspaceSlotRecord slot) =>
        slot.State is WorkspaceSlotStates.Leasing or WorkspaceSlotStates.Releasing or WorkspaceSlotStates.Rehoming;

    private void BeginTransition(WorkspaceSlotRecord slot, string state)
    {
        if (!_ledger.IsDirect && slot.State != state)
            slot.TransitionStartedAtUtc = _clock.GetUtcNow();
        slot.State = state;
    }

    private WorkspaceSlotTransition[] CaptureTransitions(WorkspaceSlotLedgerState state)
    {
        var rows = new List<WorkspaceSlotTransition>();
        foreach (var slot in state.Slots)
        {
            if (slot is null)
                throw new InvalidDataException("Unreadable workspace slot record.");
            if (!slot.ReleaseRequested || IsReleased(slot))
                slot.ReleaseRequestedAtUtc = null;
            if (!IsTransition(slot))
            {
                slot.TransitionStartedAtUtc = null;
                continue;
            }

            // All undated rows predate this pool. Carry the first observation through unrelated writes.
            slot.TransitionStartedAtUtc ??= _legacySince ??= _clock.GetUtcNow();
            rows.Add(new(slot.Id, slot.LeaseGeneration, slot.State, slot.TransitionStartedAtUtc.Value, 0));
        }
        return rows.ToArray();
    }

    // Called under the ledger lock. Publish only after the atomic replace succeeds.
    private void WriteLedger(WorkspaceSlotLedgerState state)
    {
        var transitions = _ledger.IsDirect ? null : CaptureTransitions(state);
        _ledger.Write(state);
        _transitions = transitions;
    }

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
    internal static string? SlotIdForLeaf(string leaf) =>
        SlotLeaf.Match(leaf) is { Success: true } match ? match.Groups["id"].Value : null;

    internal WorkspaceSlotRecord? SlotByPath(string path)
    {
        var normalized = Normalize(path);
        return _ledger.Read().Slots.FirstOrDefault(slot => Normalize(slot.Path) == normalized);
    }

    // HEAD is detached before the Linux clean, but settlement still owns the branch until ref cleanup.
    internal bool IsCleaningBranch(string branch) => _cleaning.Values.Any(writer => writer.Branch == branch);

    /// <summary>GitHub #395: the active slot whose directory is <paramref name="path"/> or holds it; null for none (or a path that does not parse).</summary>
    internal WorkspaceSlotRecord? SlotContaining(string path) =>
        _ledger.Read().Slots.FirstOrDefault(slot => WorkspaceSlotStates.IsActive(slot.State) && Within(slot.Path, path));

    /// <summary>GitHub #395: whether <paramref name="path"/> is <paramref name="directory"/> or under it (case-insensitive on Windows).</summary>
    internal static bool Within(string directory, string path)
    {
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            var root = Normalize(directory);
            var candidate = Normalize(path);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return candidate.Equals(root, comparison) || candidate.StartsWith(root + "/", comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- lease

    public async Task<WorkspaceSlotLease> LeaseAsync(WorkspaceSlotLeaseRequest request, CancellationToken ct)
    {
        PhaseCut?.Invoke("enter");
        var current = _ledger.Read();
        // Startup can leave a failed transition in custody. Even a new preparation
        // for that task must not take a free sibling while the first lease is unresolved.
        if (request.Recipient is not null && current.Slots.Any(s => s.TaskId == request.TaskId && IsTransition(s)))
            throw Refuse("Workspace slot recovery is incomplete for task " + request.TaskId);
        // D-A replay: a lost reply resends the same preparation and gets the same slot back.
        var replay = current.Slots.FirstOrDefault(slot => slot.State == WorkspaceSlotStates.Leased
            && slot.TaskId == request.TaskId && slot.PreparationId == request.PreparationId);
        if (replay is not null && Directory.Exists(replay.Path))
        {
            if (replay.ReleaseRequested || request.BoundAttempt is not null && (replay.BoundAttempt != request.BoundAttempt
                || replay.Branch != request.Branch || replay.Sha != request.Sha
                || replay.Cold != request.Cold || ProveOwnership(replay, requireLease: true).Owned is null))
                throw Refuse("slot_preparation_mismatch");
            return new WorkspaceSlotLease(replay.Id, replay.LeaseGeneration, replay.Path);
        }
        RequireNewAttempt(current, request);
        RequirePoolAdmission(current);
        if (BranchCheckedOut(request.Branch, except: null))
            throw Refuse(WorkspaceSlotCodes.BranchCheckedOut + ": " + request.Branch + " is checked out in another worktree.");
        await FetchExactAsync(request.Branch, request.Sha, ct);

        WorktreeMounts? mounts = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var (slot, created) = await PickAsync(request, ct);
            PhaseCut?.Invoke("leasing");
            if (created)
            {
                if (await AddDirectoryAsync(slot.Id, slot.Path, slot.Creation!, ct) is { } error)
                {
                    await MutateAsync(state => Fail(state, slot.Id, "creation failed: " + error));
                    continue;
                }
            }
            else if (await PreflightFreeAsync(slot, mounts ??= CaptureMounts(), ct) is { } failure)
            {
                await QuarantineAndRehomeAsync(slot, failure.Class, failure.Reason, failure.Detail, ct);
                continue;
            }

            // D-10: a qualification lock keeps this lease warm and leaves the cold request pending.
            var pendingColdReset = slot.ColdResetPending;
            var coldRequested = request.Cold || pendingColdReset is not null;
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
                record.Creation = null;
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
                    record.LastColdReset = pendingColdReset is { } pending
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

    internal static WorkspaceSlotPoolSummary WithVolume(WorkspaceSlotPoolSummary summary,
        IWorkspaceSlotDiskProbe disk, string worktreeRoot)
    {
        if (summary.BlocksNewLeases || summary.OpenQuarantines == 0) return summary;
        var (free, total) = disk.Volume(worktreeRoot);
        return summary with { FreeBytes = free, FloorBytes = FreeFloorBytes(total) };
    }

    private void RequirePoolAdmission(WorkspaceSlotLedgerState state)
    {
        var summary = WithVolume(state.PoolSummary(Settings.MaxQuarantinedDirectories), _disk, _service.WorktreeRoot);
        if (summary.AdmissionReason is not { } reason) return;
        if (reason == "quarantine_count")
            _logger?.LogWarning("Workspace slot pool degraded: {OpenQuarantines} open quarantined directories exceed {Maximum}",
                summary.OpenQuarantines, summary.MaxQuarantinedDirectories);
        else
            _logger?.LogWarning("Workspace slot pool degraded: {OpenQuarantines} open quarantined directories, " +
                "{FreeBytes} free bytes below floor {FloorBytes}", summary.OpenQuarantines, summary.FreeBytes, summary.FloorBytes);
        throw Refuse(WorkspaceSlotCodes.PoolDegraded);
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
                // A previous attempt can open a quarantine and re-home the slot before this reservation.
                RequirePoolAdmission(state);
                if (request.BoundAttempt is not null && state.Slots.Count(slot =>
                    slot.TaskId is not null && WorkspaceSlotStates.IsActive(slot.State)) >= Capacity)
                    throw Refuse(WorkspaceSlotCodes.UnavailableDetail(WorkspaceSlotCodes.TaskCapacity));
                var created = false;
                var picked = state.Slots.Where(slot => slot.State == WorkspaceSlotStates.Free)
                    .OrderBy(slot => slot.Number).FirstOrDefault();
                if (picked is null)
                {
                    var active = state.Slots.Where(slot => WorkspaceSlotStates.IsActive(slot.State)).ToList();
                    // A dispatcher mirror cannot wait here for a writer that needs its gate to finish.
                    if (!waited && active.Any(slot => slot.State == WorkspaceSlotStates.ColdResetting
                            || slot.State == WorkspaceSlotStates.Releasing && !_cleaning.ContainsKey(slot.Id)))
                        freed = _freed.Task;
                    else if (active.Count < Target)
                        (picked, created) = (NewSlot(state, "base", request.TaskId), true);
                    else if (active.Count - Target >= Settings.MaxOverflowSlots)
                        refusal = WorkspaceSlotCodes.OverflowCap;
                    else if (!DiskAllowsOverflow(state, ct))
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
                    BeginTransition(picked, WorkspaceSlotStates.Leasing);
                    picked.Creation = created ? new(picked.DirectoryGeneration, request.Sha) : null;
                    picked.TaskId = request.TaskId;
                    picked.Recipient = request.Recipient;
                    picked.PreparationId = request.PreparationId;
                    picked.BoundAttempt = request.BoundAttempt;
                    picked.Branch = request.Branch;
                    picked.Sha = request.Sha;
                    picked.Cold = request.Cold;
                    picked.LeaseGeneration++;
                    CompleteDirectColdReset(state, picked, "superseded");
                    picked.LingerAttempts = 0;
                    picked.HistoryAttempts = 0;
                    picked.NextLingerAt = null;
                    picked.ReleaseRequested = false;
                    picked.SettledRelease = false;
                    picked.TerminalReleaseVerified = false;
                    picked.Detail = null;
                    WriteLedger(state);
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

    private static long FreeFloorBytes(long total) => Math.Max(20 * GiB, total / 10);

    private bool CanonicalRoot(string path, string id, int generation) =>
        generation > 0 && TerminalSlotRelease.IsSlotId(id) &&
        path == _service.WorktreeRoot + "/" + id + (generation == 1 ? "" : "-d" +
            generation.ToString(System.Globalization.CultureInfo.InvariantCulture));

    // Validate the ledger namespace without opening sibling slots. A path shared by an active
    // directory and an open quarantine cannot be assigned a size or a discretionary clean.
    private bool DistinctRoots(WorkspaceSlotLedgerState state)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slot in state.Slots.Where(s => WorkspaceSlotStates.IsActive(s.State)))
            if (!CanonicalRoot(slot.Path, slot.Id, slot.DirectoryGeneration) || !ids.Add(slot.Id) || !paths.Add(slot.Path))
                return false;
        foreach (var entry in state.QuarantinedDirectories.Where(q => q.IsOpen))
            if (!CanonicalRoot(entry.Path, entry.SlotId, entry.DirectoryGeneration) || !paths.Add(entry.Path))
                return false;
        return true;
    }

    private long? MeasureRoots(IEnumerable<string> roots, WorkspaceSlotWalk budget)
    {
        long total = 0;
        foreach (var root in roots)
        {
            var size = _disk.Measure(root, budget);
            if (size.Bytes is not long bytes || bytes < 0 || bytes > long.MaxValue - total)
            {
                _logger?.LogWarning("Workspace pool measurement incomplete: {Reason}", size.Unknown ?? "overflow");
                return null;
            }
            total += bytes;
        }
        return total;
    }

    internal bool DiskAllowsOverflow(WorkspaceSlotLedgerState state, CancellationToken ct)
    {
        var estimate = Settings.SlotBytesEstimateGiB * GiB;
        var (free, total) = _disk.Volume(_service.WorktreeRoot);
        if (free < FreeFloorBytes(total) + 2 * estimate || !DistinctRoots(state))
            return false;
        var roots = state.Slots.Where(slot => WorkspaceSlotStates.IsActive(slot.State)).Select(slot => slot.Path)
            .Concat(state.QuarantinedDirectories.Where(entry => entry.IsOpen).Select(entry => entry.Path));
        var pool = MeasureRoots(roots, new(_clock, TimeSpan.FromSeconds(60), ct));
        return pool <= Settings.PoolDiskBudgetGiB * GiB - estimate;
    }

    private long Allowance(WorkspaceSlotLedgerState state, long quarantine)
    {
        var configured = (long)Capacity + Math.Max(0, Settings.Headroom) + Math.Max(0, Settings.MaxOverflowSlots);
        var count = Math.Max(configured, state.Slots.Count(s => WorkspaceSlotStates.IsActive(s.State)));
        var remaining = Math.Max(0, Settings.PoolDiskBudgetGiB * GiB - Settings.SlotBytesEstimateGiB * GiB);
        return Math.Max(0, remaining - quarantine) / count;
    }

    private sealed record ResetMode(bool Cold, IReadOnlySet<string>? Output = null)
    {
        public string Kind => Cold ? "cold" : Output is null ? "warm" : "trim";
    }

    private WorkspaceSlotMeasurement MeasureForTrim(WorkspaceSlotRecord slot, long allowance, WorkspaceSlotWalk budget)
    {
        var size = _disk.Measure(slot.Path, budget, collectOutput: true);
        if (size.Bytes is null)
            _logger?.LogWarning("Workspace slot {SlotId} trim deferred: {Reason}", slot.Id, size.Unknown);
        else
            _logger?.LogInformation("Workspace slot {SlotId} bytes={Bytes} allowance={Allowance} eligible={Eligible}",
                slot.Id, size.Bytes, allowance, size.Output?.Count ?? 0);
        return size;
    }

    private ResetMode SettlementMode(WorkspaceSlotRecord slot, CancellationToken ct)
    {
        if (slot.ColdResetPending is not null) return new(!_fence.Held());
        if (!OperatingSystem.IsLinux() || _ledger.IsDirect || !slot.ReleaseRequested || !slot.SettledRelease
            || slot.TaskId is null || slot.TerminalReleaseVerified || _fence.Held())
            return new(false);

        var state = _ledger.Read();
        if (!DistinctRoots(state)) return new(false);
        long quarantine = 0;
        foreach (var entry in state.QuarantinedDirectories.Where(q => q.IsOpen))
        {
            if (entry.Bytes <= 0 || entry.Bytes > long.MaxValue - quarantine)
            {
                _logger?.LogInformation("Workspace slot {SlotId} trim deferred: quarantine size unknown", slot.Id);
                return new(false);
            }
            quarantine += entry.Bytes;
        }
        var allowance = Allowance(state, quarantine);
        var size = MeasureForTrim(slot, allowance, new(_clock, TimeSpan.FromSeconds(8), ct));
        if (size.Bytes is not long bytes || size.Output is not { Count: > 0 } output)
            return new(false);
        if (bytes > allowance)
            return new(false, output);

        // A generous pool share can otherwise keep a whole solution's test build in one slot.
        if (bytes <= 2L * Settings.SlotBytesEstimateGiB * GiB)
            return new(false);
        var tests = output.Where(path => path.StartsWith("tests/", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        return new(false, tests.Count > 0 ? tests : null);
    }

    private async Task<string?> ResetForLeaseAsync(WorkspaceSlotRecord slot, WorkspaceSlotLeaseRequest request, bool cold, CancellationToken ct)
    {
        // D-1: nothing destructive runs until this directory is proven to be this slot's own worktree.
        var (owned, broken) = ProveOwnership(slot);
        if (owned is null)
            return "identity: " + broken!.Detail;
        if (await ResetSlotCheckoutAsync(slot, owned, new(cold), ct, resetScans: null, "-B", request.Branch, request.Sha) is { } refusal)
            return refusal;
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

    private async Task<string?> AddDirectoryAsync(string slotId, string path, WorkspaceSlotCreation creation, CancellationToken ct)
    {
        var add = await RepositoryGitAsync(ct, "worktree", "add", "--detach", path, creation.Sha);
        if (add.ExitCode != 0)
            return Bound(add.Stderr);
        if (creation.Generation > 1)
            PhaseCut?.Invoke("replacement-added");
        if (await GitDirectoryAsync(path, ct) is not { } gitDir)
            return "git directory unreadable";
        try
        {
            WriteStamp(gitDir, slotId, creation.Generation, 0, null, null);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "owner stamp failed: " + Bound(ex.Message);
        }
    }

    // File.Exists also returns false on access failures. A dangling link or an unreadable
    // registration must never authorize an add over an interrupted creation.
    private static bool MissingEntry(string path)
    {
        try { File.GetAttributes(path); return false; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
    }

    private async Task<bool> UncreatedAsync(string path, CancellationToken ct)
    {
        if (!MissingEntry(path))
            return false;
        var listed = await RepositoryGitAsync(ct, "worktree", "list", "--porcelain", "-z");
        if (listed.ExitCode != 0 || listed.Stderr.Length != 0 || !listed.Stdout.StartsWith("worktree ", StringComparison.Ordinal))
            throw new IOException("Cannot establish workspace slot registration absence.");
        return !listed.Stdout.Split('\0').Any(field => field.StartsWith("worktree ", StringComparison.Ordinal)
            && RunnerWorkspaceService.PathsEqual(field["worktree ".Length..], path));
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

    public Task<PhoneHomeWorkspaceSlotReleaseResponse> ReleaseAsync(
        PhoneHomeWorkspaceSlotReleaseRequest request, CancellationToken ct) => ReleaseAsync(request, null, ct);

    internal async Task<PhoneHomeWorkspaceSlotReleaseResponse> ReleaseAsync(
        PhoneHomeWorkspaceSlotReleaseRequest request, RunSlotCleanup? outside, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var state = _ledger.Read();
            var slot = state.Slot(request.SlotId) ?? throw Refuse(WorkspaceSlotCodes.UnknownSlot);
            if (IsReleased(slot) && slot.LeaseGeneration == request.Generation && slot.LastTaskId == request.TaskId)
                return new PhoneHomeWorkspaceSlotReleaseResponse("already_free", slot.Id, slot.LeaseGeneration)
                    { Settlement = state.Settlement(request) };
            if (slot.LeaseGeneration != request.Generation)
                throw Refuse(WorkspaceSlotCodes.GenerationMismatch);
            if (slot.TaskId != request.TaskId)
                throw Refuse(WorkspaceSlotCodes.TaskMismatch);
            if (slot.State == WorkspaceSlotStates.Releasing)
                return Deferred(slot, "release in progress");
            if (slot.State != WorkspaceSlotStates.Leased)
                throw Refuse("Slot " + slot.Id + " is " + slot.State + ", not leased.");
            var waiting = slot.ReleaseRequested && slot.NextLingerAt > _clock.GetUtcNow();
            if (!waiting || (request.TaskSettled && !slot.SettledRelease))
            {
                slot.SettledRelease |= request.TaskSettled;
                slot.ReleaseRequested = true;
                if (!_ledger.IsDirect)
                    slot.ReleaseRequestedAtUtc ??= _clock.GetUtcNow();
                WriteLedger(state);
            }
            if (waiting)
                return Deferred(slot, slot.LingerAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        finally
        {
            _lock.Release();
        }

        return await SettleAsync(request.SlotId, allowDefer: true, ct, outside);
    }

    // Called only inside the phone-home dispatcher's mutation lock. A historical
    // receipt can answer without inspecting or acquiring a successor's tree.
    internal async Task<PhoneHomeWorkspaceSlotReleaseResponse> ReleaseTerminalAsync(TerminalSlotRelease lease,
        Func<string, bool> inUse, Func<CancellationToken, Task> requireAuthority, CancellationToken ct)
    {
        var request = new PhoneHomeWorkspaceSlotReleaseRequest(lease.SlotId, lease.Generation, lease.TaskId, true);
        var state = _ledger.Read();
        if (state.Settlement(request) is { } prior)
            return Confirm(prior);

        var slot = ReadReleaseOwner(state, request);
        var recipient = new WorkspaceSlotRecipient(lease.RunnerId, lease.RunnerStoreId);
        if (lease.PreparationId == Guid.Empty || slot.PreparationId != lease.PreparationId
            || slot.Branch != lease.Branch || slot.Path != lease.Path || slot.Recipient != null && slot.Recipient != recipient)
            throw Refuse("identity");
        if (inUse(slot.Path))
            throw Refuse(WorkspaceRetentionCodes.WorkspaceInUse);
        var gate = _service.WorkspaceUseGate;
        await using var admission = gate == null ? null : await gate.TryAcquireSlotQuarantineRemovalAsync(slot.Path, ct);
        if (gate != null && admission == null)
            throw Refuse("workspace_in_use_or_unknown");

        if (slot.State is WorkspaceSlotStates.Releasing or WorkspaceSlotStates.Rehoming)
        {
            // Automatic release records settlement intent before checking publication.
            // Only a terminal intent has already proved the primary HEAD history.
            if (!slot.ReleaseRequested || !slot.SettledRelease || !slot.TerminalReleaseVerified || slot.Recipient != recipient)
                throw Refuse("release_pending");
            await requireAuthority(ct);
            await RecoverTransitionAsync(slot, isolateFailure: false, ct);
        }
        else
        {
            if (slot.State != WorkspaceSlotStates.Leased || slot.ReleaseRequested && slot.NextLingerAt > _clock.GetUtcNow())
                throw Refuse("release_pending");
            if (ProveOwnership(slot, requireLease: true, lease.PreparationId).Owned is not { } owned)
                throw Refuse("identity");
            var scan = ScanHolders(slot.Path, ct);
            if (!scan.Complete || scan.Holders.Count != 0)
                throw Refuse(scan.Complete ? "holders" : "holder_scan_incomplete");

            var published = await VerifyTerminalTreeAsync(slot, owned, ct);
            await requireAuthority(ct);
            var releasing = await BeginSettlementAsync(slot.Id, current =>
            {
                ct.ThrowIfCancellationRequested();
                var selected = ReadReleaseOwner(current, request);
                if (selected.State != WorkspaceSlotStates.Leased || selected.PreparationId != lease.PreparationId)
                    throw Refuse("identity");
                selected.Recipient = recipient;
                selected.ReleaseRequestedAtUtc ??= _clock.GetUtcNow();
                selected.ReleaseRequested = true;
                selected.SettledRelease = true;
                selected.TerminalReleaseVerified = true;
                return BeginSettlement(selected);
            }, ct);
            PhaseCut?.Invoke("releasing");
            if (MountFailure(releasing, CaptureMounts()) is { } hit)
                await QuarantineAndRehomeAsync(releasing, hit.Class, hit.Reason, hit.Detail, ct);
            else
                await FinishSettlementAsync(releasing, published, ct);
        }
        return Confirm(_ledger.Read().Settlement(request));

        PhoneHomeWorkspaceSlotReleaseResponse Confirm(WorkspaceSlotSettlement? receipt)
        {
            if (receipt == null || !lease.Matches(receipt))
                throw Refuse("identity");
            return new(receipt.Outcome, receipt.SlotId, receipt.Generation) { Settlement = receipt };
        }
    }

    private async Task<string> VerifyTerminalTreeAsync(WorkspaceSlotRecord slot, Owned owned, CancellationToken ct)
    {
        // RefusalCode admits only the bounded code. The diagnostic stays on the ledger.
        if (await RefreshOriginAsync(ct) is not null)
            throw Refuse("origin_unavailable");
        var head = await SlotGitAsync(slot.Path, ct, "rev-parse", "--verify", "HEAD");
        var sha = head.Stdout.Trim();
        if (head.ExitCode != 0 || !IsFullSha(sha))
            throw Refuse("unpushed_or_history_unknown");
        var tip = await RemoteTipAsync(slot.Branch!, ct);
        if (tip is null)
            throw Refuse("task_ref_missing");
        if (tip != sha)
            throw Refuse("unpushed_or_history_unknown");
        var published = await RemoteTipAsync(_service.PublishedBranch, ct) ?? throw Refuse("origin_unavailable");
        if (await PublicationRefusalAsync(owned, slot.Branch, sha, ct, terminal: true) is { } held)
            throw Refuse(held);

        // Inventory exactly the output a reset could remove. No cleanup before
        // authority, even for a pending cold reset that would include native output.
        if (await CheckOrCleanLinuxAsync(slot.Path, new(slot.ColdResetPending != null), ct, null, inspectOnly: true) is { } error)
            throw Refuse(WorkspaceSlotNestedRepositories.Reason(error) ?? "dirty_or_status_unknown");
        return published;
    }

    private async Task<string?> RemoteTipAsync(string branch, CancellationToken ct)
    {
        var tip = await SlotGitAsync(_service.PrimaryRepository, ct, "rev-parse", "--verify",
            "refs/remotes/origin/" + branch + "^{commit}");
        return tip.ExitCode == 0 && IsFullSha(tip.Stdout.Trim()) ? tip.Stdout.Trim() : null;
    }

    private PhoneHomeWorkspaceSlotReleaseResponse Deferred(WorkspaceSlotRecord slot, string reason)
    {
        var since = slot.ReleaseRequestedAtUtc ?? slot.TransitionStartedAtUtc;
        long? age = since is null ? null : AgeSeconds(_clock.GetUtcNow(), since.Value);
        _logger?.LogInformation(
            "Workspace slot release deferred on runner {Runner} slot {Slot} generation {Generation} task {Task} ageSeconds={AgeSeconds} reason={Reason}",
            RunnerId, slot.Id, slot.LeaseGeneration, slot.TaskId, (object?)age ?? "unknown", reason);
        return new("deferred", slot.Id, slot.LeaseGeneration, reason) { AgeSeconds = age };
    }

    private Task DeferSettlementAsync(WorkspaceSlotRecord slot, string detail, bool history) =>
        MutateAsync(state =>
        {
            var record = state.Slot(slot.Id)!;
            var attempts = history ? ++record.HistoryAttempts : ++record.LingerAttempts;
            record.State = WorkspaceSlotStates.Leased;
            record.NextLingerAt = _clock.GetUtcNow() + Backoff(attempts);
            record.Detail = detail;
        });

    /// <summary>
    /// The release and crash-recovery check (§3.5). Only a clean, published slot with no holder
    /// is reset. Defer transient failures or quarantine in place and re-home.
    /// </summary>
    private async Task<PhoneHomeWorkspaceSlotReleaseResponse> SettleAsync(string slotId, bool allowDefer,
        CancellationToken ct, RunSlotCleanup? outside = null)
    {
        var (slot, alreadyQuarantined) = await BeginSettlementAsync(slotId, state =>
        {
            var record = state.Slot(slotId)!;
            var resumingQuarantine = record.State == WorkspaceSlotStates.Releasing
                && state.QuarantinedDirectories.Any(entry => entry.IsOpen && entry.SlotId == record.Id
                    && entry.Path == record.Path && entry.DirectoryGeneration == record.DirectoryGeneration
                    && entry.TaskId == record.TaskId
                    && (entry.SettledLeaseGeneration is null || entry.SettledLeaseGeneration == record.LeaseGeneration));
            return (BeginSettlement(record), resumingQuarantine);
        });
        PhaseCut?.Invoke("releasing");
        if (outside is null)
            return await SettleReservedAsync(slot, alreadyQuarantined, allowDefer, ct);
        var writer = new Cleaner(slot.Branch, outside);
        _cleaning.Add(slot.Id, writer);
        try { return await SettleReservedAsync(slot, alreadyQuarantined, allowDefer, ct); }
        finally
        {
            _cleaning.Remove(slot.Id);
            writer.Finished.SetResult();
        }
    }

    private async Task<PhoneHomeWorkspaceSlotReleaseResponse> SettleReservedAsync(
        WorkspaceSlotRecord slot, bool alreadyQuarantined, bool allowDefer, CancellationToken ct)
    {
        var quarantined = new PhoneHomeWorkspaceSlotReleaseResponse("quarantined", slot.Id, slot.LeaseGeneration);

        // Older ledgers could record the quarantine before recording the re-home transition.
        // Complete that transition before settlement can reset the already-quarantined directory.
        if (alreadyQuarantined)
        {
            await RehomeQuarantinedSlotAsync(slot.Id, quarantine: null, ct);
            return quarantined;
        }

        if (MountFailure(slot, CaptureMounts()) is { } hit)
        {
            await QuarantineAndRehomeAsync(slot, hit.Class, hit.Reason, hit.Detail, ct);
            return quarantined;
        }

        // D-1: a directory that is not provably this slot's own worktree is quarantined before any git runs in it.
        var (owned, broken) = ProveOwnership(slot);
        if (broken is not null)
        {
            await QuarantineAndRehomeAsync(slot, broken.Class, broken.Reason, broken.Detail, ct);
            return quarantined;
        }

        // CARD-2627: a settle that cannot defer (recovery) gives an incomplete, holder-free scan the same two
        // bounded re-scans as CARD-2403; a named holder still returns at once.
        var scan = allowDefer
            ? ScanHolders(slot.Path, ct)
            : ScanResetHolders(slot.Path, ct, new System.Runtime.CompilerServices.StrongBox<int>(ResetIncompleteScanRetries));
        if (!scan.Complete || scan.Holders.Count > 0)
        {
            var attempts = slot.LingerAttempts + 1;
            var detail = HolderDetail(scan);
            var quarantine = !allowDefer || attempts > Settings.LingerRetries;
            if (slot.SettledRelease && slot.TaskId is { } taskId && _logger is not null)
            {
                // Raw process names and probe diagnostics stay in the custody record.
                var sample = string.Join(",", scan.Holders.Where(h => h.Pid > 0).Take(3)
                    .Select(h => $"{h.Pid}:{(h.Kind is "cwd" or "fd" ? h.Kind : "other")}"));
                _logger.LogWarning(
                    "Settled workspace slot {SlotId} lease {LeaseGeneration} directory {DirectoryGeneration} task {TaskId} " +
                    "holder scan attempt {Attempt} decision={Decision} complete={ScanComplete} count={HolderCount} sample={Sample}",
                    slot.Id, slot.LeaseGeneration, slot.DirectoryGeneration, taskId, attempts, quarantine ? "quarantine" : "defer",
                    scan.Complete, scan.Holders.Count, sample.Length == 0 ? "none" : sample);
            }
            if (quarantine)
            {
                await QuarantineAndRehomeAsync(slot, "custody", "lingering", detail, ct);
                return quarantined;
            }

            await DeferSettlementAsync(slot, detail, history: false);
            return Deferred(slot, attempts.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        var narrow = slot.ReleaseRequested && slot.SettledRelease && !slot.TerminalReleaseVerified;
        var (refresh, live) = await RefreshOriginAsync(narrow ? slot.Branch : null, ct);
        var published = new System.Runtime.CompilerServices.StrongBox<string>();
        var failure = refresh is not null && live is null ? new HistoryFailure(refresh.Detail)
            : await PreservationRefusalAsync(owned!, slot.Branch, ct, publishedTip: published, live: live);
        if (failure is not null)
        {
            // A shared repository outage says nothing about this directory. Keep the release
            // intent and generation, including across recovery. All checks run again on retry.
            if (refresh is not null && slot.ReleaseRequested)
            {
                // A different head might contain the only published copy. A narrow miss
                // cannot prove the task has private history, even after repeated attempts.
                var detail = live is null ? refresh.Detail : Bound("rev-list proof incomplete. " + refresh.Detail);
                await MutateAsync(state =>
                {
                    var record = state.Slot(slot.Id)!;
                    record.State = WorkspaceSlotStates.Leased;
                    record.NextLingerAt = _clock.GetUtcNow();
                    record.Detail = detail;
                });
                return Deferred(slot, detail);
            }
            // A settled task has a reconciler to retry the same lease. Never defer known unpublished work.
            // History failures have their own budget, so holder deferrals cannot use it up, or the reverse.
            if (failure.Unreadable && allowDefer && slot.SettledRelease && slot.HistoryAttempts < Settings.LingerRetries)
            {
                await DeferSettlementAsync(slot, failure.Detail, history: true);
                return Deferred(slot, failure.Detail);
            }
            await QuarantineAndRehomeAsync(slot, "custody", "unpushed", failure.Detail, ct);
            return quarantined;
        }

        if (await DirtAsync(slot.Path, ct) is { } dirt)
        {
            await QuarantineAndRehomeAsync(slot, "custody", "dirty", dirt, ct);
            return quarantined;
        }

        return await FinishSettlementAsync(slot, published.Value!, ct);
    }

    // A spill holds only its slot's gate. Settlement drains the last write before committing
    // Releasing, then later spills can refuse immediately, even while cleanup is running.
    private SemaphoreSlim SpillGate(string slotId) => _spillGates.GetOrAdd(slotId, _ => new SemaphoreSlim(1, 1));

    internal async Task WriteSpillAsync(string slotId, string path, PhoneHomeInputSpill spill, CancellationToken ct)
    {
        var gate = SpillGate(slotId);
        await gate.WaitAsync(ct);
        try
        {
            if (_ledger.Read().Slot(slotId) is not { State: WorkspaceSlotStates.Leased, ReleaseRequested: false } slot
                || !Within(slot.Path, path))
                throw Refuse(DirectWorkspaceSlotLaunchGate.NotLeased);
            await _service.WriteSpillAsync(path, spill, ct);
        }
        finally { gate.Release(); }
    }

    private async Task<T> BeginSettlementAsync<T>(string slotId, Func<WorkspaceSlotLedgerState, T> change,
        CancellationToken ct = default)
    {
        var gate = SpillGate(slotId);
        await gate.WaitAsync(ct);
        try { return await MutateAsync(change, ct); }
        finally { gate.Release(); }
    }

    private WorkspaceSlotRecord BeginSettlement(WorkspaceSlotRecord record)
    {
        BeginTransition(record, WorkspaceSlotStates.Releasing);
        record.Creation = null;
        return Clone(record);
    }

    private Task RunCleanupAsync(WorkspaceSlotRecord slot, Func<Task> work) =>
        _cleaning.TryGetValue(slot.Id, out var writer) ? writer.Outside(work) : work();

    private async Task<PhoneHomeWorkspaceSlotReleaseResponse> FinishSettlementAsync(
        WorkspaceSlotRecord slot, string published, CancellationToken ct)
    {
        var quarantined = new PhoneHomeWorkspaceSlotReleaseResponse("quarantined", slot.Id, slot.LeaseGeneration);
        ResetMode mode = new(false);
        string? evidenceError = null;
        await RunCleanupAsync(slot, () =>
        {
            try
            {
                if (slot.TaskId is { } task)
                    RetainEvidence(slot, task);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                evidenceError = ex.GetType().Name + ": " + ex.Message;
                return Task.CompletedTask;
            }
            PhaseCut?.Invoke("before-clean");
            // D-10: warm release continues while the qualification lock is held. The pending cold wipe waits.
            mode = SettlementMode(slot, ct);
            return Task.CompletedTask;
        });
        if (evidenceError is not null)
        {
            await QuarantineAndRehomeAsync(slot, "filesystem", "evidence", evidenceError, ct);
            return quarantined;
        }

        var resetScans = new System.Runtime.CompilerServices.StrongBox<int>(ResetIncompleteScanRetries);
        var error = await ResetForFreeAsync(slot, published, mode, ct, resetScans);
        if (error is null && await CheckFreeAsync(slot, ct, resetScans) is not null)
        {
            // One retry for a residue the first pass left; a second failure is an undeletable residue.
            error = await ResetForFreeAsync(slot, published, mode, ct, resetScans);
            if (error is null && await CheckFreeAsync(slot, ct, resetScans) is { } residue)
                error = "residue: " + residue.Detail;
        }

        if (error is not null)
        {
            // CARD-2505 D-7: nested repository custody is at-risk work, not a filesystem refusal.
            if (WorkspaceSlotNestedRepositories.Reason(error) is { } custody)
                await QuarantineAndRehomeAsync(slot, "custody", custody, error, ct);
            else
                await QuarantineAndRehomeAsync(slot, "filesystem", "reset", error, ct);
            return quarantined;
        }

        PhaseCut?.Invoke("free");
        await MutateAsync(state =>
        {
            var record = state.Slot(slot.Id)!;
            MarkFree(state, record);
            record.LastResetKind = mode.Kind;
            if (mode.Cold && record.ColdResetPending is { } pending)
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

    // Commit the receipt in the same atomic write that ends the transition, before reuse can wake.
    // A failed preparation or a maintenance reset has no server release obligation.
    private static void RecordSettlement(WorkspaceSlotLedgerState state, WorkspaceSlotRecord record, string outcome)
    {
        if (record.ReleaseRequested && record.TaskId is Guid task && record.Recipient is { } recipient)
            (state.Settlements ??= []).Add(new(recipient.RunnerId, recipient.StoreId, record.Id,
                record.LeaseGeneration, task, outcome) { PreparationId = record.PreparationId });
    }

    private void MarkFree(WorkspaceSlotLedgerState state, WorkspaceSlotRecord record)
    {
        RecordSettlement(state, record, record.State == WorkspaceSlotStates.Rehoming ? "quarantined" : "released");
        // Recovery of a Free-slot maintenance pass did not start a new idle period.
        if (record.TaskId is not null || record.State == WorkspaceSlotStates.Rehoming)
            record.IdleSince = _clock.GetUtcNow();
        record.Recipient = null;
        record.State = WorkspaceSlotStates.Free;
        record.Creation = null;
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
        record.HistoryAttempts = 0;
        record.NextLingerAt = null;
        record.ReleaseRequested = false;
        record.SettledRelease = false;
        record.TerminalReleaseVerified = false;
        record.Detail = null;
    }

    private async Task<string?> ResetForFreeAsync(WorkspaceSlotRecord slot, string published, ResetMode mode, CancellationToken ct,
        System.Runtime.CompilerServices.StrongBox<int> resetScans)
    {
        // D-1: re-proved here, immediately before the first destructive command, not only at the preflight.
        var (owned, broken) = ProveOwnership(slot);
        if (owned is null)
            return "identity: " + broken!.Detail;
        var path = owned.Path;
        var holders = ScanResetHolders(path, ct, resetScans);
        if (!holders.Complete || holders.Holders.Count != 0)
            return "lingering: " + HolderDetail(holders);
        var branch = slot.Branch;
        if (await ResetSlotCheckoutAsync(slot, owned, mode, ct, resetScans, "--detach", published) is { } refusal)
            return refusal;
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

    private async Task<string?> ResetSlotCheckoutAsync(WorkspaceSlotRecord slot, Owned owned, ResetMode mode,
        CancellationToken ct, System.Runtime.CompilerServices.StrongBox<int>? resetScans, params string[] target)
    {
        var path = owned.Path;
        async Task<string?> CleanAsync()
        {
            string? error = null;
            await RunCleanupAsync(slot, async () =>
            {
                error = await CleanSlotAsync(path, mode, ct, resetScans);
                // A nested obj/, bin/ or node_modules/ makes git clean -e keep the ignored parent.
                if (error is null && !OperatingSystem.IsLinux() && !mode.Cold && target is ["--detach", _])
                    error = await ClearRejectedIgnoredAsync(path, ct);
            });
            return error;
        }
        if (!OperatingSystem.IsLinux())
        {
            // CARD-2943: checkout --force and git clean delete an ignored repository without a word.
            if (await RefuseOffLinuxAsync(path, mode, target[^1], ct) is { } nested)
            {
                // The branch must be free for a replacement slot, as after a refused clean on Linux.
                if (target is ["--detach", _]) await DetachReleaseHeadAsync(slot, owned, ct);
                return nested;
            }
            await AbortSequencersAsync(owned, ct);
            var forced = await SlotGitAsync(path, ct, ["checkout", "--force", .. target]);
            return forced.ExitCode == 0 ? await CleanAsync() : "checkout: " + Bound(forced.Stderr);
        }

        if (await DirtAsync(path, ct, verifyTrackedIndex: true) is { } dirt)
            return "dirty: " + dirt;
        // CARD-2370: one readable, non-writable regular logs/HEAD, before update-ref and checkout.
        UnlinkUnwritableHeadReflog(owned.AdminDir);
        if (target is ["--detach", _] && await DetachReleaseHeadAsync(slot, owned, ct) is { } detach)
            return detach;
        if (await CleanAsync() is { } blocked)
            return blocked;

        // Quit sequencers without replaying their saved index or applying an autostash.
        await AbortSequencersAsync(owned, ct, quitOnly: true);
        if (ProveOwnership(slot).Owned != owned)
            return "checkout: slot identity changed";
        var holders = ScanResetHolders(path, ct, resetScans);
        if (!holders.Complete || holders.Holders.Count > 0)
            return "lingering: " + HolderDetail(holders);
        // Git's own final check also refuses a new collision, including under a keep-list path.
        var checkout = await SlotGitAsync(path, ct, ["checkout", "--no-overwrite-ignore", "--no-recurse-submodules", .. target]);
        return checkout.ExitCode == 0 ? null : "checkout: " + Bound(checkout.Stderr);
    }

    // A readable non-writable regular file is removed so this uid recreates it. A missing, linked,
    // unreadable or writable logs/HEAD stays: reflog show can exit 0 without the bytes the preservation check kept.
    // logs itself must be a real directory, and the resolved logs/HEAD must stay inside it. unlink follows
    // an intermediate symlink and would delete another directory's HEAD.
    private static void UnlinkUnwritableHeadReflog(string adminDir)
    {
        var logs = adminDir + "/logs";
        var path = logs + "/HEAD";
        try
        {
            if (IsLink(logs) || !Directory.Exists(logs))
                return;
            if (RunnerWorkspaceService.TryResolveFinal(path) is not { } resolved
                || !RunnerWorkspaceService.IsInside(resolved, logs))
                return;
            if (!File.Exists(path) || IsLink(path) || Directory.Exists(path))
                return;
            using (var read = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                _ = read.CanRead;

            try
            {
                using (var write = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                    _ = write.CanWrite;
            }
            catch (UnauthorizedAccessException)
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private async Task<string?> DetachReleaseHeadAsync(WorkspaceSlotRecord slot, Owned owned, CancellationToken ct)
    {
        // Keep the current commit and branch ref in quarantine while allowing a replacement slot
        // to lease that published branch. This updates only the reserved worktree's HEAD.
        var head = await SlotGitAsync(owned.Path, ct, "rev-parse", "--verify", "HEAD^{commit}");
        var sha = head.Stdout.Trim();
        if (head.ExitCode != 0 || !IsFullSha(sha) || ProveOwnership(slot).Owned != owned)
            return "detach: current slot HEAD could not be proven";
        var detached = await SlotGitAsync(owned.Path, ct, "-c", "core.hooksPath=/dev/null",
            "update-ref", "--no-deref", "HEAD", sha, sha);
        return detached.ExitCode == 0 ? null : "detach: " + Bound(detached.Stderr);
    }

    /// <summary>
    /// Quits sequencers with markers in the slot's admin directory. Other markers trigger the full verb
    /// sweep. Windows retains its abort before quit. A clean slot starts no sequencer commands, and
    /// VerifyLeaseAsync refuses a slot that keeps a marker.
    /// </summary>
    private async Task AbortSequencersAsync(Owned owned, CancellationToken ct, bool quitOnly = false)
    {
        foreach (var (verb, markers) in Sequencers)
        {
            if (!markers.Any(m => Path.Exists(owned.AdminDir + "/" + m))) continue;
            if (!quitOnly)
                await SlotGitAsync(owned.Path, ct, verb, "--abort");
            if (markers.Any(m => Path.Exists(owned.AdminDir + "/" + m)))
                await SlotGitAsync(owned.Path, ct, verb, "--quit");
        }
        if (!SweepMarkers.Any(m => Path.Exists(owned.AdminDir + "/" + m))) return;
        if (!quitOnly)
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

    // Keep our place in the dispatcher's queue for this short local read.
    private WorktreeMounts CaptureMounts() => WorktreeMounts.Read(_service.WorktreeRoot, ReadMounts);

    private static Failure? MountFailure(WorkspaceSlotRecord slot, WorktreeMounts mounts) =>
        mounts.Refusal(slot.Path) is { } refusal
            ? new Failure("filesystem", "mount", refusal) : null;

    private sealed record Owned(string Path, string AdminDir, bool NeedsStamp = false, StampedLease? Lease = null);

    /// <summary>The lease that an owner stamp names. No task and generation 0: the directory was never leased.</summary>
    private sealed record StampedLease(Guid? Task, int Generation);

    // Null when the stamp names neither a lease nor a directory that was never leased: its owner is unknown.
    private static StampedLease? ReadStampedLease(JsonElement stamp)
    {
        if (!stamp.TryGetProperty("leaseGeneration", out var lease) || lease.ValueKind != JsonValueKind.Number
            || !lease.TryGetInt32(out var generation) || !stamp.TryGetProperty("taskId", out var task))
            return null;
        if (task.ValueKind == JsonValueKind.Null)
            return generation == 0 ? new(null, 0) : null;
        return generation > 0 && task.ValueKind == JsonValueKind.String && task.TryGetGuid(out var id) && id != Guid.Empty
            ? new(id, generation) : null;
    }

    /// <summary>
    /// D-1 (review 3a354688). Read-only proof, required before any checkout, clean, update-ref or file delete,
    /// that the directory IS this slot's own worktree: it is <c>&lt;worktrees&gt;/&lt;this slot's leaf&gt;</c> by canonical
    /// path, with no link at the directory, its <c>.git</c> file or the registration; its <c>.git</c> file names a
    /// registration directly under <c>&lt;primary&gt;/.git/worktrees</c> (never the primary <c>.git</c>); that
    /// registration's <c>gitdir</c> back-pointer names this directory's <c>.git</c> (never a sibling's); and the
    /// pool's owner stamp there names this slot id and directory generation. Any doubt is a failure.
    /// </summary>
    private (Owned? Owned, Failure? Failure) ProveOwnership(WorkspaceSlotRecord slot, bool requireLease = false,
        Guid? preparation = null) => InspectRegistration(slot, requireLease, pendingReplacement: false, preparation);

    private (Owned? Owned, Failure? Failure) InspectRegistration(
        WorkspaceSlotRecord slot, bool requireLease, bool pendingReplacement, Guid? preparation = null)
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
            // Only the read-only inspection of a journalled replacement can see an
            // incomplete add. No checkout, reset or disposal accepts a missing stamp.
            if (pendingReplacement && MissingEntry(stamp))
                return (new Owned(path, Normalize(realAdmin), NeedsStamp: true), null);
            if (!File.Exists(stamp) || IsLink(stamp))
                return Broken("registration " + admin + " has no owner stamp");
            ReadingOwnerStamp?.Invoke(slot.Path);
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
            if (preparation != null && (!root.TryGetProperty("preparationId", out var property)
                || property.ValueKind != JsonValueKind.String || !property.TryGetGuid(out var stampedPreparation)
                || stampedPreparation != preparation))
                return Broken("owner stamp does not name the lease preparation");
            return (new Owned(path, Normalize(realAdmin), Lease: ReadStampedLease(root)), null);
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
    private async Task<Failure?> PreflightFreeAsync(WorkspaceSlotRecord slot, WorktreeMounts mounts, CancellationToken ct)
    {
        if (MountFailure(slot, mounts) is { } hit)
            return hit;
        if (await CheckFreeAsync(slot, ct) is { } failure)
            return failure;
        var (owned, broken) = ProveOwnership(slot);
        if (broken is not null)
            return broken;
        return await PreservationRefusalAsync(owned!, null, ct) is { } unpushed
            ? new Failure("custody", "unpushed", unpushed.Detail)
            : null;
    }

    /// <summary>
    /// CARD-0824 S3. A probe that can say its scan finished is lingering when it did not. A holders-only
    /// probe (the slot tests' fake) stays fail-open: an empty list is still "no holder".
    /// </summary>
    private HolderScan ScanHolders(string path, CancellationToken ct) =>
        _processes is IWorkspaceHolderScan scan
            ? scan.Scan(path, ct)
            : new HolderScan(true, _processes.Holders(path));

    // CARD-2403. An incomplete scan that names no holder is not holder-free. Two later attempts may
    // continue; the attempt that proceeds is itself complete and empty. A named holder returns immediately.
    private HolderScan ScanResetHolders(string path, CancellationToken ct, System.Runtime.CompilerServices.StrongBox<int>? resetScans)
    {
        if (resetScans is null)
            return ScanHolders(path, ct);
        while (true)
        {
            var scan = ScanHolders(path, ct);
            if (!scan.Complete)
                WarnIncompleteResetScan(path, scan);
            if (scan.Complete || scan.Holders.Count > 0 || resetScans.Value <= 0)
                return scan;
            resetScans.Value--;
        }
    }

    private void WarnIncompleteResetScan(string path, HolderScan scan)
    {
        var observation = scan.Observation;
        _logger?.LogWarning(
            "Workspace slot reset holder scan incomplete at {Path}: budgetMs={BudgetMs} exit={Exit} timedOut={TimedOut} stderr={Stderr}",
            path,
            observation is null ? "none" : observation.BudgetMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            observation?.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none",
            observation?.TimedOut == true ? "true" : "false",
            observation?.Stderr ?? "");
    }

    private static string HolderDetail(HolderScan scan)
    {
        var parts = new List<string>();
        if (!scan.Complete)
            parts.Add("scan incomplete");
        // CARD-2688: the start time tells a later reader whether that pid is still the same process.
        parts.AddRange(scan.Holders.Select(holder => ProcWorkspaceSlotProcessProbe.StartTime(holder.Pid) is { Length: > 0 } start
            ? $"pid={holder.Pid} start={start} argv0={holder.Argv0} kind={holder.Kind}"
            : $"pid={holder.Pid} argv0={holder.Argv0} kind={holder.Kind}"));
        if (!scan.Complete && scan.Observation is { } observation)
        {
            var exit = observation.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none";
            var timedOut = observation.TimedOut ? "true" : "false";
            parts.Add("budgetMs=" + observation.BudgetMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " exit=" + exit + " timedOut=" + timedOut + " stderr=" + observation.Stderr);
        }
        return string.Join("; ", parts);
    }

    /// <summary>The free invariant (§3.4): ownership, detached at a published sha, only keep-list residue, no markers, no holder.</summary>
    private async Task<Failure?> CheckFreeAsync(WorkspaceSlotRecord slot, CancellationToken ct,
        System.Runtime.CompilerServices.StrongBox<int>? resetScans = null)
    {
        var (owned, broken) = ProveOwnership(slot);
        if (owned is null)
            return broken;
        return await CheckFreeContentsAsync(owned, ct, resetScans);
    }

    private async Task<Failure?> CheckFreeContentsAsync(Owned owned, CancellationToken ct,
        System.Runtime.CompilerServices.StrongBox<int>? resetScans = null)
    {
        var path = owned.Path;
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
        var scan = ScanResetHolders(path, ct, resetScans);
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
    /// CARD-2943. Judges what this reset may delete or overwrite off Linux. A warm one leaves ignored keep-list output
    /// (bin/, obj/, node_modules/) alone, so what lies in there is no reason to refuse, unless <paramref name="checkout"/>
    /// has a file there. A slot whose content Git cannot list is refused, as on Linux.
    /// </summary>
    private async Task<string?> RefuseOffLinuxAsync(string path, ResetMode mode, string? checkout, CancellationToken ct)
    {
        var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!mode.Cold)
        {
            var status = await SlotGitAsync(path, ct, "status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignored=matching");
            if (status.ExitCode != 0) return "clean: " + Bound(status.Stderr);
            kept.UnionWith(StatusEntries(status.Stdout)
                .Where(entry => entry.Code == "!!" && entry.Path.EndsWith('/') && WorkspaceSlotResetPolicy.IsKeepListPath(entry.Path))
                .Select(entry => entry.Path.TrimEnd('/')));
            if (checkout is not null && kept.Count > 0)
            {
                // A file at a kept folder, inside it or in the place of one of its parents makes the checkout touch it.
                var tree = await SlotGitAsync(path, ct, "ls-tree", "-r", "-z", "--name-only", checkout);
                var files = tree.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
                kept.RemoveWhere(folder => tree.ExitCode != 0 || files.Any(file => Covers(file, folder) || Covers(folder, file)));
            }
        }
        return await WorkspaceSlotNestedRepositories.RefuseOffLinuxAsync(_service.InspectionGitAsync, path, kept, ct);

        static bool Covers(string outer, string inner) => inner.StartsWith(outer, StringComparison.OrdinalIgnoreCase)
            && (inner.Length == outer.Length || inner[outer.Length] == '/');
    }

    private async Task<string?> CleanSlotAsync(string path, ResetMode mode, CancellationToken ct,
        System.Runtime.CompilerServices.StrongBox<int>? resetScans = null)
    {
        if (!OperatingSystem.IsLinux())
        {
            // Also here: a cold reset comes without the checkout above, and a file may have arrived since.
            if (await RefuseOffLinuxAsync(path, mode, checkout: null, ct) is { } nested)
                return nested;
            var clean = await SlotGitAsync(path, ct, [.. WorkspaceSlotResetPolicy.CleanArguments(mode.Cold)]);
            return clean.ExitCode == 0 ? null : "clean: " + Bound(clean.Stderr);
        }

        return await CheckOrCleanLinuxAsync(path, mode, ct, resetScans, inspectOnly: false);
    }

    private async Task<string?> CheckOrCleanLinuxAsync(string path, ResetMode mode, CancellationToken ct,
        System.Runtime.CompilerServices.StrongBox<int>? resetScans, bool inspectOnly)
    {
        var status = await SlotGitAsync(path, ct, "status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignored=matching");
        if (status.ExitCode != 0 || status.Stdout.Length > 0 && status.Stdout[^1] != '\0')
            return "clean: " + Bound(status.Stderr);

        static bool Protected(string entry) =>
            Path.GetFileName(entry).Equals(".git", StringComparison.OrdinalIgnoreCase);

        static bool OutputRoot(string relative) => relative.Length == 0;

        var inventory = new List<(string Path, RunnerWorkspaceNoFollowDelete.LinuxLeaf Leaf,
            RunnerWorkspaceNoFollowDelete.Entry[] Entries, bool Trim)>();
        try
        {
            var selected = 0;
            foreach (var item in StatusEntries(status.Stdout))
            {
                if (item.Code is not ("??" or "!!")) continue;
                var trim = item.Code == "!!" && !mode.Cold && WorkspaceSlotResetPolicy.IsKeepListPath(item.Path);
                if (trim)
                {
                    if (mode.Output?.Contains(item.Path) != true) continue;
                    selected++;
                }
                var relative = item.Path.TrimEnd('/');
                if (relative.Length == 0 || Path.IsPathRooted(relative) || relative.Split('/').Any(segment =>
                        segment is "" or "." or ".." || Protected(segment)))
                    return "clean: unsafe status path";
                var candidate = Path.Combine(path, relative);
                var leaf = RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(candidate, ReadMountId, requireReadableRegular: true);
                if (leaf.Kind is not (0x4000 or 0x8000 or 0xa000))
                    return "clean: unsupported entry type";
                // Check every intermediate component between the slot and the candidate.
                for (var parent = Path.GetDirectoryName(candidate); parent != path; parent = Path.GetDirectoryName(parent!))
                    if (RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(parent!).Kind != 0x4000)
                        return "clean: invalid parent";
                RunnerWorkspaceNoFollowDelete.RequireInsideWorktree(candidate, path);
                var entries = leaf.Kind == 0x4000
                    ? await RunnerWorkspaceNoFollowDelete.InventoryAsync(candidate, leaf.Identity, ct,
                        allowLinks: true, metadataOnly: true, protectRepositoriesUnder: path,
                        ignoredBuildOutput: trim ? OutputRoot : null)
                    : [];
                inventory.Add((candidate, leaf, entries, trim));
            }
            if (!inspectOnly)
                _logger?.LogInformation("Workspace slot {SlotId} reset={Mode} trim selected={Selected}",
                    Path.GetFileName(path), mode.Kind, selected);

            // CARD-2505: custody of every nested repository between the inventory and the delete. The delete
            // re-inventories, so a repository or commit that appears after custody refuses changed_since_inventory.
            var repositories = inventory.SelectMany(candidate =>
                    WorkspaceSlotNestedRepositories.Signatures(candidate.Entries, skipRoot: false)
                        .Select(signature => signature with { Directory = Path.Combine(candidate.Path, signature.Directory) })
                        .Concat(WorkspaceSlotNestedRepositories.AncestorSignatures(candidate.Path, path)))
                .ToList();
            if (await WorkspaceSlotNestedRepositories.CustodyAsync(_service.InspectionGitAsync, path, repositories, ct)
                is { } custody)
                return custody;
            if (inspectOnly)
                return null;
            var custodied = repositories.Select(repository => repository.Directory).ToHashSet(StringComparer.Ordinal);
            void RequireCustodiedAncestors(string candidate)
            {
                RunnerWorkspaceNoFollowDelete.RequireInsideWorktree(candidate, path);
                if (WorkspaceSlotNestedRepositories.AncestorSignatures(candidate, path)
                        .FirstOrDefault(repository => !custodied.Contains(repository.Directory)) is { } unproven)
                    throw new RunnerWorkspaceNoFollowDelete.Refusal("changed_since_inventory", unproven.Directory);
            }

            void RequireNoHolder()
            {
                var scan = ScanResetHolders(path, ct, resetScans);
                if (!scan.Complete || scan.Holders.Count != 0)
                    throw new IOException("lingering: " + HolderDetail(scan));
            }

            // A scan reads every process on the host, so a phone-home slot pays for two and not for one per candidate:
            // before the first deletion and after the last. Between them the pool state keeps leases and
            // phone-home launches out. A direct runner starts sessions over
            // POST /sessions, which takes no slot lock, so it keeps the scan before every candidate.
            var scanEachCandidate = _ledger.IsDirect;
            var scanAround = !scanEachCandidate && inventory.Count > 0;
            if (scanAround)
                RequireNoHolder();

            // CARD-2688: one record of this clean's own unlinks, so the other names of an inode it removed may
            // show the new ctime and link count, across candidates too. A single-file candidate keeps the strict check.
            var links = new RunnerWorkspaceNoFollowDelete.LinkRemovals();
            foreach (var candidate in inventory)
            {
                ct.ThrowIfCancellationRequested();
                if (candidate.Leaf.Kind == 0x4000)
                    await RunnerWorkspaceNoFollowDelete.DeleteOwnedAsync(candidate.Path, candidate.Leaf.Identity,
                        candidate.Entries, candidate.Trim ? BeforeTrimEntry : null, null, ct, allowLinks: true, metadataOnly: true,
                        beforeDisposition: _ =>
                        {
                            RequireCustodiedAncestors(candidate.Path);
                            if (scanEachCandidate)
                                RequireNoHolder();
                            BeforeCandidate?.Invoke(candidate.Path);
                            return Task.CompletedTask;
                        }, expectedLeaf: candidate.Leaf, protectRepositoriesUnder: path, detachBuildOutput: candidate.Trim,
                        links: links, ignoredBuildOutput: candidate.Trim ? OutputRoot : null);
                else
                {
                    if (scanEachCandidate)
                        RequireNoHolder();
                    BeforeCandidate?.Invoke(candidate.Path);
                    RunnerWorkspaceNoFollowDelete.DeleteLinuxLeaf(candidate.Path, candidate.Leaf,
                        confirmBeforeUnlink: () => RequireCustodiedAncestors(candidate.Path));
                }
            }

            if (scanAround)
                RequireNoHolder();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return "clean: " + Bound(ex.Message);
        }
        return null;
    }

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

    private sealed record HistoryFailure(string Detail, bool Unreadable = true);

    /// <summary>
    /// CARD-2689. The one preservation check before anything destroys a slot's history. Every commit named by
    /// this worktree's own history must be reachable from origin: HEAD, ORIG_HEAD, every ref and reflog in its
    /// registration (both sides of each reflog entry), a stopped rebase or merge autostash (CARD-2690), the task
    /// branch and its reflog, and a quarantine's recorded head. Other worktrees' branches never count. An
    /// unreadable, malformed or failed read keeps the directory, including a Git that cannot start or times out;
    /// caller cancellation propagates. Callers refresh with pruning or supply exact live heads.
    /// Free slots already had their task history proved and deleted at release.
    /// </summary>
    private async Task<HistoryFailure?> PreservationRefusalAsync(Owned owned, string? branch, CancellationToken ct,
        string? requiredHead = null, bool terminal = false, System.Runtime.CompilerServices.StrongBox<string>? publishedTip = null,
        QuarantineRegistrationProof? recovery = null, LiveHeads? live = null)
    {
        try
        {
            if (publishedTip is not null)
            {
                if ((live?.PublishedTip ?? await RemoteTipAsync(_service.PublishedBranch, ct)) is not { } published)
                    return new("published tip read failed");
                publishedTip.Value = published;
            }

            var shas = new HashSet<string>(StringComparer.Ordinal);
            // After admission to registration deletion, HEAD itself may already be unlinked.
            // Its inventory was verified. Still check the recorded HEAD, branch and remaining logs.
            if (recovery?.RegistrationRemovalStarted != true)
            {
                var head = recovery is null
                    ? await SlotGitAsync(owned.Path, ct, "rev-parse", "--verify", "HEAD")
                    : await SlotGitAsync(owned.Path, ct, "--git-dir=" + owned.AdminDir, "rev-parse", "--verify", "HEAD");
                if (head.ExitCode != 0 || !IsFullSha(head.Stdout.Trim()))
                    return new("HEAD read failed");
                shas.Add(head.Stdout.Trim());
            }
            if (requiredHead is not null)
            {
                if (!IsFullSha(requiredHead))
                    return new("quarantine HEAD is unreadable");
                shas.Add(requiredHead);
            }

            string? branchLog = null;
            if (branch is not null)
            {
                var fullRef = "refs/heads/" + branch;
                if ((await SlotGitAsync(owned.Path, ct, "check-ref-format", fullRef)).ExitCode != 0)
                    return new("task branch is unreadable");
                var tip = await SlotGitAsync(owned.Path, ct, "show-ref", "--verify", "--hash", "--", fullRef);
                if (tip.ExitCode == 0 && IsFullSha(tip.Stdout.Trim()))
                    shas.Add(tip.Stdout.Trim());
                // Exit 2 from --exists is proven absence. An unreadable ref or a Git without --exists cannot certify it.
                else if (tip.ExitCode == 0 || (await SlotGitAsync(owned.Path, ct, "show-ref", "--exists", fullRef)).ExitCode != 2)
                    return new("task branch read failed");
                branchLog = _service.PrimaryRepository + "/.git/logs/" + fullRef;
            }

            string? headLogTip = null;
            if (ReadHistoryTree(owned.AdminDir, "refs", shas, ref headLogTip) is { } refs)
                return new(refs + " is unreadable");
            if (ReadHistoryTree(owned.AdminDir, "logs", shas, ref headLogTip) is { } logs)
                return new(logs + " is unreadable");
            if (!MissingEntry(owned.AdminDir + "/ORIG_HEAD") && !ReadHistoryFile(owned.AdminDir + "/ORIG_HEAD", false, shas, out _))
                return new("ORIG_HEAD is unreadable");
            // CARD-2690: a stopped rebase or merge keeps uncommitted work only in its autostash. Windows reset aborts,
            // re-applying it into the tree that checkout --force then discards; Linux quits it into the shared stash.
            string? autostash = null;
            foreach (var name in AutostashFiles)
            {
                if (MissingEntry(owned.AdminDir + "/" + name))
                    continue;
                if (!ReadHistoryFile(owned.AdminDir + "/" + name, false, shas, out var stashed))
                    return new(name + " is unreadable");
                autostash ??= name + " holds put-aside work in commit " + stashed;
            }
            if (branchLog is not null && !MissingEntry(branchLog) && !ReadHistoryFile(branchLog, true, shas, out _))
                return new("task branch reflog is unreadable");
            // Operator terminal intent needs the primary log itself, ending at the HEAD it verified.
            if (terminal && (headLogTip is null || headLogTip != requiredHead))
                return new("terminal commit history is unreadable");

            // N-4: on stdin, so a long history cannot pass the Windows command-line limit. --stdin precedes --not.
            string[] walk = ["-c", "core.longpaths=true", "--no-replace-objects", "rev-list", "--max-count=1", "--stdin"];
            var input = string.Concat(shas.Order(StringComparer.Ordinal).Select(sha => sha + "^{commit}\n"));
            if (live is null)
                walk = [.. walk, "--not", "--remotes=origin"];
            else
                input += "^" + live.TaskTip + "^{commit}\n^" + live.PublishedTip + "^{commit}\n";
            var missing = await _service.AuditHistoryAsync(_service.PrimaryRepository, owned.Path, walk, input, ct);
            if (missing.Output is null)
                return new(missing.Missing ?? "unpushed check failed: rev-list");
            var commit = missing.Output.Trim();
            return commit.Length == 0 ? null
                : new("commit " + commit + " is not on origin" + (autostash is null ? "" : "; " + autostash),
                    Unreadable: false);
        }
        catch (PhoneHomeAdmissionException ex)
        {
            return new(Bound(ex.Message));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new("history read timed out");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new("history files are unreadable: " + ex.GetType().Name);
        }
    }

    private static readonly string[] AutostashFiles = ["rebase-merge/autostash", "rebase-apply/autostash", "MERGE_AUTOSTASH"];

    // Every file under the registration's refs/ and logs/ is this worktree's own ref or reflog. Returns the
    // first unreadable source by name (logs/HEAD is "HEAD reflog"). Directories are allowed only for ref names.
    private static string? ReadHistoryTree(string adminDir, string relative, HashSet<string> shas, ref string? headLogTip)
    {
        var path = adminDir + "/" + relative;
        var reflog = relative.StartsWith("logs", StringComparison.Ordinal);
        var source = reflog ? relative is "logs" ? "reflogs" : relative["logs/".Length..] + " reflog" : relative;
        if (MissingEntry(path))
            return null;
        if (IsLink(path))
            return source;
        if (Directory.Exists(path))
        {
            if (relative is not ("refs" or "logs") && !relative.StartsWith("refs/", StringComparison.Ordinal)
                && !relative.StartsWith("logs/refs/", StringComparison.Ordinal) && relative != "logs/refs")
                return source;
            foreach (var child in Directory.EnumerateFileSystemEntries(path).Order(StringComparer.Ordinal))
                if (ReadHistoryTree(adminDir, relative + "/" + Path.GetFileName(child), shas, ref headLogTip) is { } bad)
                    return bad;
            return null;
        }
        if (relative is "refs" or "logs" || !ReadHistoryFile(path, reflog, shas, out var tip))
            return source;
        if (relative == "logs/HEAD")
            headLogTip = tip;
        return null;
    }

    // A loose ref is one SHA line; a reflog line is "<old> <new> <identity>\t<message>". Any other content,
    // a link or a special file is unreadable. Only a regular file is opened: a pipe would block the read.
    private static bool ReadHistoryFile(string path, bool reflog, HashSet<string> shas, out string? tip)
    {
        tip = null;
        if (OperatingSystem.IsLinux() ? TempSweepNative.LstatKind(path) != 0x8000 : IsLink(path) || !File.Exists(path))
            return false;
        string[] lines;
        try { lines = File.ReadAllLines(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        if (!reflog && lines.Length != 1)
            return false;
        foreach (var line in lines)
        {
            var named = !reflog ? new[] { line } : line.Split(' ', 3) is [var from, var to, _] ? new[] { from, to } : null;
            if (named is null || !named.All(IsFullSha))
                return false;
            foreach (var sha in named.Where(sha => sha.Any(c => c != '0')))
                shas.Add(sha);
            tip = named[^1];
        }
        return true;
    }

    private static bool IsFullSha(string value) => value.Length == 40 && value.All(Uri.IsHexDigit);

    private async Task<string?> DirtAsync(string path, CancellationToken ct, bool verifyTrackedIndex = false,
        HashSet<string>? ignoredBuildOutput = null)
    {
        string[] statusArgs = ["status", "--porcelain=v1", "-z", "--untracked-files=all"];
        if (verifyTrackedIndex)
            statusArgs = ["-c", "core.fsmonitor=false", .. statusArgs, "--ignore-submodules=none"];
        if (ignoredBuildOutput is not null)
            statusArgs = ["--no-optional-locks", .. statusArgs, "--no-renames", "--ignored=matching"];
        var status = await SlotGitAsync(path, ct, statusArgs);
        if (status.ExitCode != 0)
            return "status failed: " + Bound(status.Stderr);
        if (ignoredBuildOutput is not null && status.Stdout.EndsWith('\0'))
        {
            if (CollectIgnoredOutput(status.Stdout, ignoredBuildOutput) is { } dirt) return dirt;
        }
        else if (status.Stdout.Length != 0)
            return Bound(status.Stdout.Replace('\0', ' ').Trim());
        return verifyTrackedIndex
            ? await WorkspaceSlotNestedRepositories.TrackedIndexFailureAsync(SlotGitAsync, path, [], ct)
            : null;
    }

    private static string? CollectIgnoredOutput(string porcelain, HashSet<string> ignored)
    {
        string? dirt = null;
        foreach (var record in porcelain.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!record.StartsWith("!! ", StringComparison.Ordinal))
                dirt ??= Bound(record);
            // Only a whole directory reported by Git counts. An ignored ancestor proves no child root.
            else if (record.Length > 4 && record.EndsWith('/') && Path.GetFileName(record[3..^1]) is "bin" or "obj")
                ignored.Add(record[3..^1]);
        }
        return dirt;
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
        var enumeration = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var root in new[] { source, RetainedRoot, taskRoot, destination })
            if (Path.Exists(root) && IsLink(root))
                throw new IOException("evidence_link: " + Path.GetFileName(root));
        var used = Directory.Exists(taskRoot)
            ? Directory.EnumerateFiles(taskRoot, "*", enumeration).Sum(file => new FileInfo(file).Length)
            : 0;
        var truncated = false;
        var files = Directory.EnumerateFiles(source, "*", enumeration)
            .Select(file => Path.GetRelativePath(slot.Path, file).Replace('\\', '/'))
            .Where(relative => Regex.IsMatch(relative,
                @"^\.antiphon/(?:reports/[^/]+\.md|task-[0-9a-f]+\.md|checkpoints/[^/]+/report\.(?:md|json))\z",
                RegexOptions.CultureInvariant))
            .Order(StringComparer.Ordinal);
        foreach (var relative in files)
        {
            var sourceFile = slot.Path + "/" + relative;
            if (OperatingSystem.IsLinux() && TempSweepNative.LstatKind(sourceFile) != 0x8000)
                continue;
            var length = new FileInfo(sourceFile).Length;
            if (length > Settings.EvidenceFileCapBytes || used + length > Settings.EvidenceCapBytes)
            {
                truncated = true;
                continue;
            }

            var target = destination + "/" + relative;
            for (var parent = Path.GetDirectoryName(target); parent is not null && parent != taskRoot;
                 parent = Path.GetDirectoryName(parent))
                if (Path.Exists(parent) && IsLink(parent))
                    throw new IOException("evidence_link: " + Path.GetFileName(parent));
            if (Path.Exists(target) && IsLink(target))
                throw new IOException("evidence_link: " + Path.GetFileName(target));
            _fileSystem.CopyVerified(sourceFile, target);
            used += length;
        }

        if (truncated)
            MutateSync(state => Attention(state, WorkspaceSlotCodes.EvidenceTruncated, slot.Id, destination,
                "evidence_budget_exceeded: per-file or per-task retention cap reached"));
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
            record.Creation = null;
            CompleteDirectColdReset(state, record, "quarantined");
            var now = _clock.GetUtcNow();
            record.Rehomes.RemoveAll(at => at < now - TimeSpan.FromHours(24));
            record.Rehomes.Add(now);
            if (record.TaskId is { } task)
                record.LastTaskId = task;
            if (record.Rehomes.Count > Settings.MaxRehomesPerSlotPerDay)
            {
                RecordSettlement(state, record, "quarantined");
                record.State = WorkspaceSlotStates.Retired;
                record.Detail = "re-homed " + record.Rehomes.Count + " times in 24 h";
                Attention(state, WorkspaceSlotCodes.Retired, record.Id, record.Path, record.Detail);
                return true;
            }

            BeginTransition(record, WorkspaceSlotStates.Rehoming);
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
        if (reason != "mount" && !linked && CanonicalRoot(slot.Path, slot.Id, slot.DirectoryGeneration))
            await RunCleanupAsync(slot, () =>
            {
                bytes = _disk.Measure(slot.Path, new(_clock, TimeSpan.FromSeconds(60), ct)).Bytes ?? 0;
                return Task.CompletedTask;
            });
        var storedError = error.Length > ErrorLimit ? error[..ErrorLimit] : error;
        // CARD-2923. A settled Linux phone-home release also grants output trim on manual holds.
        // IsAutoRecheckable still decides independently whether the whole directory can be released.
        // A terminal inventory, an interrupted lease and an older unstamped row grant no such authority.
        var settledOutput = (cls == "custody" || cls == "filesystem" && reason is "reset" or "evidence") && OperatingSystem.IsLinux()
            && !_ledger.IsDirect && slot.ReleaseRequested && !slot.TerminalReleaseVerified;
        return new QuarantinedDirectoryRecord
        {
            DirId = Guid.NewGuid().ToString("N")[..12],
            Path = slot.Path,
            SlotId = slot.Id,
            DirectoryGeneration = slot.DirectoryGeneration,
            DirectoryIdentity = _ledger.IsDirect ? ReadDirectoryIdentity(slot.Path) : null,
            Class = cls,
            Reason = reason == "mount" ? storedError : reason,
            Error = storedError,
            Branch = slot.SettledRelease ? slot.Branch ?? branch : branch ?? slot.Branch,
            Head = head,
            TaskId = slot.TaskId,
            // Recorded also while the error names a live process. The process decides when a removal may be tried;
            // the lease decides what that removal must prove.
            SettledLeaseGeneration = slot.SettledRelease
                && (settledOutput || (cls == "custody" && reason == "lingering")
                    || IsRecheckableReset(cls, reason, storedError, gone: true))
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
            published = slot.Creation?.Sha ?? await PublishedShaAsync(ct);
        }
        catch (PhoneHomeAdmissionException ex)
        {
            await MutateAsync(state => Fail(state, slotId, "re-home failed: " + ex.Message));
            return;
        }

        string ReplacementPath(int number) => _service.WorktreeRoot + "/" + slot.Id + "-d"
            + number.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // Keep the old quarantine in place. A cut anywhere from add to the Free write
        // resumes the exact reserved generation and consumes no extra attempt.
        var generation = slot.DirectoryGeneration;
        QuarantinedDirectoryRecord? residue = null;
        for (var attempt = slot.Creation?.Attempt ?? 1; attempt <= 2; attempt++)
        {
            var creation = slot.Creation;
            if (creation is null)
            {
                do { generation++; } while (!MissingEntry(ReplacementPath(generation)));
                creation = new(generation, published, attempt);
                await MutateAsync(state =>
                {
                    if (residue is not null)
                        RecordQuarantine(state, residue);
                    state.Slot(slotId)!.Creation = creation;
                });
                residue = null;
            }

            generation = creation.Generation;
            var path = ReplacementPath(generation);
            var replacement = new WorkspaceSlotRecord { Id = slotId, Path = path, DirectoryGeneration = generation };
            var resume = slot.Creation is not null && !await UncreatedAsync(path, ct);
            var failure = resume
                ? await ResumeReplacementAsync(replacement, creation.Sha, ct)
                : await AddDirectoryAsync(slotId, path, creation, ct) is { } error
                    ? new Failure("filesystem", "creation", error) : null;
            if (failure is not null)
            {
                if (resume || !await UncreatedAsync(path, ct))
                    residue = await PrepareQuarantineAsync(replacement, failure.Class, failure.Reason, failure.Detail, ct);
                slot.Creation = null;
                continue;
            }
            PhaseCut?.Invoke("replacement-stamped");
            await MutateAsync(state =>
            {
                var record = state.Slot(slotId)!;
                MarkFree(state, record);
                record.Path = path;
                record.DirectoryGeneration = creation.Generation;
                record.LastPreparationId = null;
                record.LastResetKind = "rehome";
            });
            SignalFreed();
            return;
        }

        await MutateAsync(state =>
        {
            if (residue is not null)
                RecordQuarantine(state, residue);
            Fail(state, slotId, "both replacement directories failed");
        });
    }

    private async Task<Failure?> ResumeReplacementAsync(WorkspaceSlotRecord replacement, string sha, CancellationToken ct)
    {
        var (registration, broken) = InspectRegistration(replacement, requireLease: false, pendingReplacement: true);
        if (registration is null)
            return broken;
        var head = await SlotGitAsync(registration.Path, ct, "rev-parse", "HEAD");
        if (head.ExitCode != 0 || head.Stdout.Trim() != sha)
            return new("custody", "identity", "replacement HEAD differs from the recorded creation");
        if (await CheckFreeContentsAsync(registration, ct) is { } failure)
            return failure;
        if (await PreservationRefusalAsync(registration, null, ct) is { } unpushed)
            return new("custody", "unpushed", unpushed.Detail);
        if (registration.NeedsStamp)
            WriteStamp(registration.AdminDir, replacement.Id, replacement.DirectoryGeneration, 0, null, null);
        return null;
    }

    private void Fail(WorkspaceSlotLedgerState state, string slotId, string detail)
    {
        var record = state.Slot(slotId)!;
        if (record.State == WorkspaceSlotStates.Rehoming)
        {
            RecordSettlement(state, record, "quarantined");
            _logger?.LogWarning(
                "Workspace slot re-home failed on runner {Runner} slot {Slot} generation {Generation} task {Task} reason={Reason}",
                RunnerId, slotId, record.LeaseGeneration, record.TaskId, detail);
        }
        if (record.TaskId is { } task)
            record.LastTaskId = task;
        record.Creation = null;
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
        if (CaptureMounts().Refusal(entry.Path) is { } hit)
            return new(entry.DirId, "refused", hit);
        if (request.Disposition is "Pushed" or "Removed")
        {
            if (await RestoreLeaseGenerationAsync(entry) is not { } known)
                return new(entry.DirId, "refused", "identity");
            entry = known;
        }

        switch (request.Disposition)
        {
            case "Pushed" when entry.AutoRemovalStarted:
                var heldRegistration = await CheckAndRemoveSettledQuarantineAsync(entry, ct, request.Reason);
                return heldRegistration is null ? new(entry.DirId, "removed") : new(entry.DirId, "refused", heldRegistration);
            case "Removed" when entry.AutoRemovalStarted:
                return new(entry.DirId, "refused", "automatic removal incomplete");
            case "Pushed":
                if (await QuarantineHistoryRefusalAsync(entry, ct) is { } unpushed)
                    return new(entry.DirId, "refused", unpushed);
                if (await DirtAsync(entry.Path, ct) is { } dirt)
                    return new(entry.DirId, "refused", "dirty: " + dirt);
                break;
            case "AcceptLoss":
                RetainLoss(entry, await LossAsync(entry, ct));
                break;
            // CARD-2689: only AcceptLoss removes a directory whose history is not proved published.
            case "Removed":
                if (await QuarantineHistoryRefusalAsync(entry, ct) is { } held)
                    return new(entry.DirId, "refused", held);
                break;
            default:
                throw Refuse("Disposition must be Pushed, AcceptLoss or Removed.");
        }

        return await RemoveQuarantineAsync(entry, request.Disposition, request.Reason, ct);
    }

    private async Task<string?> QuarantineHistoryRefusalAsync(QuarantinedDirectoryRecord entry, CancellationToken ct)
    {
        var lease = QuarantineLease(entry);
        if (ProveOwnership(lease, requireLease: entry.SettledLeaseGeneration is not null).Owned is not { } owned)
            return "identity";
        if (await RefreshOriginAsync(ct) is { } failure) return failure.Detail;
        return (await PreservationRefusalAsync(owned, QuarantineBranch(entry), ct, requiredHead: entry.Head))?.Detail;
    }

    // An unsettled row has no lease stamp. Its ownership is the slot id and directory generation.
    private static WorkspaceSlotRecord QuarantineLease(QuarantinedDirectoryRecord entry) => new()
    {
        Id = entry.SlotId,
        Path = entry.Path,
        TaskId = entry.TaskId,
        DirectoryGeneration = entry.DirectoryGeneration,
        LeaseGeneration = entry.SettledLeaseGeneration ?? 0,
    };

    private async Task<PhoneHomeWorkspaceSlotQuarantineReleaseResponse> RemoveQuarantineAsync(
        QuarantinedDirectoryRecord entry, string disposition, string reason, CancellationToken ct)
    {
        PhaseCut?.Invoke("before-quarantine-removal");
        if (_ledger.IsDirect)
            RequireQuarantineOwner(entry);
        // The earlier read admitted inspection and loss retention. Admit removal before unlocking.
        if (CaptureMounts().Refusal(entry.Path) is { } hit)
            return new(entry.DirId, "refused", hit);
        await RepositoryGitAsync(ct, "worktree", "unlock", entry.Path);
        var remove = await RepositoryGitAsync(ct, "worktree", "remove", "--force", "--force", entry.Path);
        if (remove.ExitCode != 0 || Directory.Exists(entry.Path))
        {
            await RepositoryGitAsync(ct, "worktree", "lock", "--reason", "antiphon quarantine " + entry.SlotId + " " + entry.Class + " " + entry.Reason, entry.Path);
            var detail = Bound(remove.Stderr);
            await MutateAsync(state => state.QuarantinedDirectories.First(item => item.DirId == entry.DirId).Outcome = "removal_failed: " + detail);
            return new(entry.DirId, "removal_failed", detail);
        }

        await RepositoryGitAsync(ct, "worktree", "prune");
        await CloseQuarantineAsync(entry, disposition, reason, automatic: false);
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

    // CARD-2688. `gone`: every process the row names has exited since, so the row counts as naming none.
    private static bool NamesNoLiveProcess(string error, bool gone) =>
        gone || !error.Contains("pid=", StringComparison.Ordinal);

    private static bool IsIncompleteScanWithoutPid(string error, bool gone = false) =>
        error.Contains("scan incomplete", StringComparison.Ordinal) && NamesNoLiveProcess(error, gone);

    // CARD-2403/2440. Only incomplete scans and clean refusals naming no process qualify.
    // CARD-2688. Once every named holder is gone, a lingering refusal qualifies too.
    private static bool IsRecheckableReset(string cls, string reason, string error, bool gone = false) =>
        cls == "filesystem" && reason == "reset"
        && (IsIncompleteScanWithoutPid(error, gone) || IsCleanRefusal(error, gone)
            || gone && error.StartsWith("lingering: ", StringComparison.Ordinal));

    // CARD-2440. `clean: <reason>: <path>` from CleanSlotAsync, naming no process.
    private static bool IsCleanRefusal(string error, bool gone = false) =>
        error.StartsWith("clean: ", StringComparison.Ordinal) && NamesNoLiveProcess(error, gone);

    // CARD-2440 (b). A cold reset quarantines a Free slot only after PreflightFreeAsync passed, so a clean refusal
    // leaves ignored output and no task. The recheck proves custody again before any removal; the row grants nothing.
    private static bool IsColdResetCleanRefusal(QuarantinedDirectoryRecord entry, bool gone) =>
        entry.Class == "filesystem" && entry.Reason == "cold-reset" && entry.SettledLeaseGeneration is null
        && IsCleanRefusal(entry.Error, gone);

    internal static bool IsAutoRecheckable(QuarantinedDirectoryRecord entry)
    {
        if (!entry.IsOpen)
            return false;
        if (entry.Class == "custody" && entry.Reason == "unpushed")
            return OperatingSystem.IsLinux() && HasSettledOwner(entry);
        // CARD-2688. Read once. The recheck that follows still scans holders and proves custody before any removal.
        var gone = ProcWorkspaceSlotProcessProbe.NamedProcessesGone(entry.Error);
        if (IsColdResetCleanRefusal(entry, gone))
            return true;
        if (!entry.TaskId.HasValue || entry.SettledLeaseGeneration is <= 0)
            return false;

        // CARD-2627. Recovery may have abandoned an interrupted lease on an incomplete scan.
        if (entry.Class == "custody" && entry.Reason == "lingering")
            return entry.SettledLeaseGeneration.HasValue || IsIncompleteScanWithoutPid(entry.Error, gone);

        // CARD-2624. A lease-time reset can fail after the new task picked the slot but before
        // it received a lease stamp. Prove the abandoned directory independently of the live task.
        return IsRecheckableReset(entry.Class, entry.Reason, entry.Error, gone)
            && (entry.SettledLeaseGeneration.HasValue || !entry.Error.StartsWith("residue:", StringComparison.Ordinal));
    }

    // Older runners left the generation out when a settled release was refused for a named process, so the row looks
    // unsettled and its branch unchecked. The directory's owner stamp still names that lease. Only a stamp that names
    // another task, or none, proves the row unsettled: a new lessee's reset failed before the slot was stamped for it.
    // Null: the owner could not be read, so this attempt must not remove anything.
    private async Task<QuarantinedDirectoryRecord?> RestoreLeaseGenerationAsync(QuarantinedDirectoryRecord entry)
    {
        if (entry.SettledLeaseGeneration is not null || entry.AutoRemovalStarted || entry.TaskId is not { } task
            || !entry.Error.Contains("pid=", StringComparison.Ordinal)
            || !IsRecheckableReset(entry.Class, entry.Reason, entry.Error, gone: true))
            return entry;
        if (ProveOwnership(QuarantineLease(entry)).Owned?.Lease is not { } lease)
            return null;
        if (lease.Task != task)
            return entry;
        await MutateAsync(state =>
            state.QuarantinedDirectories.First(item => item.DirId == entry.DirId).SettledLeaseGeneration = lease.Generation);
        return _ledger.Read().QuarantinedDirectories.First(item => item.DirId == entry.DirId);
    }

    // A Free slot's recorded branch may since be another slot's live branch, so an unsettled row checks no branch.
    private static string? QuarantineBranch(QuarantinedDirectoryRecord entry) =>
        entry.SettledLeaseGeneration is null ? null : entry.Branch;

    private async Task RecheckSettledQuarantinesAsync(WorktreeMounts mounts, CancellationToken ct)
    {
        var state = _ledger.Read();
        var trim = OperatingSystem.IsLinux() && !_ledger.IsDirect && Settings.AutoReleaseVerifiedQuarantines
            && DistinctRoots(state) ? new QuarantineTrimPass(_clock, ct) : null;
        var entries = state.QuarantinedDirectories.Where(entry => entry.IsOpen)
            .OrderBy(entry => entry.LastAutoCheckAt).ThenBy(entry => entry.At);
        var remaining = QuarantineChecksPerPass;
        var remainingHistory = HistoryChecksPerPass;
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            var release = IsAutoRecheckable(entry);
            var output = trim is not null && HasSettledOwner(entry) && !entry.AutoRemovalStarted
                && entry.TrimmedOutputBytes is null && entry.At != default && _clock.GetUtcNow() - entry.At > TimeSpan.FromHours(1)
                ? trim : null;
            if (!release && output is null) continue;
            // Skip additional history rows without spending the remaining checks on them.
            if (entry.Reason == "unpushed")
            {
                if (_ledger.IsDirect || remainingHistory == 0)
                    continue;
                remainingHistory--;
            }
            string? held;
            try
            {
                held = mounts.Refusal(entry.Path) ?? await CheckAndRemoveSettledQuarantineAsync(entry, ct,
                    trim: output, release: release);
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
                    if (!record.IsOpen)
                        return;
                    // The owner may already have recorded its own reason after releasing the sweep.
                    if (held == "removal_in_progress" && Volatile.Read(ref _quarantineRemoval) == 0)
                        return;
                    record.LastAutoCheckAt = _clock.GetUtcNow();
                    record.Outcome = "automatic: " + held;
                });
            _logger?.LogInformation(
                "Workspace slot quarantine {DirId} slot {SlotId} task {TaskId} automatic recheck: {Outcome}",
                entry.DirId, entry.SlotId, entry.TaskId, held ?? "removed");
            if (--remaining == 0)
                break;
        }
    }

    private bool RemovalAuthorized(QuarantinedDirectoryRecord? quarantine) =>
        quarantine is null ? Settings.ScheduledExecute : Settings.AutoReleaseVerifiedQuarantines;

    private async Task<string?> PublicationRefusalAsync(Owned owned, string? branch, string requiredHead,
        CancellationToken ct, bool terminal = false, HashSet<string>? ignoredBuildOutput = null, LiveHeads? live = null)
    {
        if (await PreservationRefusalAsync(owned, branch, ct, requiredHead, terminal, live: live) is not null)
            return "unpushed_or_history_unknown";
        if (MarkerIn(owned.AdminDir) is not null
            || await DirtAsync(owned.Path, ct, verifyTrackedIndex: true, ignoredBuildOutput) is not null)
            return "dirty_or_status_unknown";
        return null;
    }

    // Null is confirmed removal. Any other result leaves the quarantine open with a stable reason.
    private async Task<string?> CheckAndRemoveSettledQuarantineAsync(QuarantinedDirectoryRecord entry, CancellationToken ct,
        string? pushedReason = null, QuarantineTrimPass? trim = null, bool release = true)
    {
        if (_ledger.Read().Slots.Any(slot => WorkspaceSlotStates.IsActive(slot.State)
            && RunnerWorkspaceService.PathsEqual(slot.Path, entry.Path)))
            return "active_slot";

        var gate = _service.WorkspaceUseGate;
        await using var admission = gate is null ? null : await gate.TryAcquireSlotQuarantineRemovalAsync(entry.Path, ct);
        if (gate is not null && admission is null)
            return "workspace_in_use_or_unknown";

        if (pushedReason is null && !RemovalAuthorized(entry))
            return "auto_release_disabled";
        if (_fence.Held())
            return "qualification_fence";
        if (!OperatingSystem.IsLinux())
            return "protected_removal_unsupported";
        if (Interlocked.CompareExchange(ref _quarantineRemoval, 1, 0) != 0)
            return "removal_in_progress";
        try
        {
            // A started removal whose folder is still present continues with the same proofs as a new
            // removal. Absence, or a receipt that the folder was already removed, keeps the CARD-2908 path.
            if (entry.AutoRemovalStarted)
            {
                if (entry.AutoRemovalRegistration is not { } proof)
                    return "worktree_removal_unconfirmed";
                if (proof.WorktreeRemoved == true || RunnerWorkspaceNoFollowDelete.IsLinuxEntryAbsent(entry.Path))
                    return await FinishInterruptedQuarantineAsync(entry, pushedReason, ct);
            }

            if (await RestoreLeaseGenerationAsync(entry) is not { } known)
                return "identity";
            entry = known;
            var settled = entry.SettledLeaseGeneration is not null;
            var lease = QuarantineLease(entry);
            if (ProveOwnership(lease, requireLease: settled).Owned is not { } owned)
                return "identity";
            // A direct store also proves the quarantine's recorded directory identity before removal.
            if (_ledger.IsDirect)
            {
                try { RequireQuarantineOwner(entry); }
                catch (PhoneHomeAdmissionException) { return "identity"; }
            }
            var scan = ScanHolders(entry.Path, ct);
            if (!scan.Complete || scan.Holders.Count > 0)
                return scan.Complete ? "holders" : "holder_scan_incomplete";

            // Finish an interrupted trim before considering a whole-tree disposal. A manual
            // hold can grant trim without ever authorizing an automatic Pushed disposition.
            var trimOnly = !release || trim is not null && entry.OutputTrim is not null;
            var narrow = pushedReason is null && !entry.AutoRemovalStarted && HasSettledOwner(entry);
            var (refresh, live) = trimOnly ? default : await RefreshOriginAsync(narrow ? entry.Branch : null, ct);
            var unavailable = refresh is not null && live is null;
            if (unavailable && trim is null) return "origin_unavailable";
            if (entry.Head is null || settled && string.IsNullOrEmpty(entry.Branch))
                return "unpushed_or_history_unknown";
            // Acquire before restoring a partially deleted tree. The same descriptor covers
            // the removal intent, worktree unlink and journalled registration removal.
            using var checkpoint = HoldCheckpointLock(owned.AdminDir);
            if (trimOnly || unavailable)
            {
                await TrimQuarantineAsync(entry, owned, checkpoint, trim!, ct);
                return unavailable ? "origin_unavailable" : entry.Reason;
            }
            // A started removal has already deleted tracked files. Restore only paths that are
            // absent: -f would overwrite a file a person wrote back. The exit code is not a
            // decision. core.hooksPath keeps a repository hook from running; checkout-index has
            // no switch that skips a smudge filter named by the index.
            if (entry.AutoRemovalStarted)
                _ = await SlotGitAsync(owned.Path, ct, "-c", "core.hooksPath=/dev/null", "checkout-index", "--all");
            var output = new HashSet<string>(StringComparer.Ordinal);
            if (await PublicationRefusalAsync(owned, QuarantineBranch(entry), entry.Head, ct,
                    ignoredBuildOutput: output, live: live) is { } refusal)
            {
                // A history hold precedes status. For a dirty tree, reuse that same status
                // and never retry a failed or incomplete read as authority to trim.
                if (trim is not null) await TrimQuarantineAsync(entry, owned, checkpoint, trim, ct,
                    refusal == "dirty_or_status_unknown" ? output : null);
                return refusal;
            }

            try
            {
                if (entry.TaskId is { } task)
                    RetainEvidence(lease, task);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (trim is not null) await TrimQuarantineAsync(entry, owned, checkpoint, trim, ct, output);
                return "evidence_retention_failed";
            }

            if (await DisposeScheduledWorktreeAsync(lease, ct, entry, output.Contains, checkpoint, owned) is { } held)
            {
                // A pipe or nested checkout outside the output can stop the whole-tree
                // inventory before disposal starts. Reuse its exact Git ignore proof.
                if (trim is not null && (held == "unproven_content" || WorkspaceSlotNestedRepositories.Reason(held) is not null))
                    await TrimQuarantineAsync(entry, owned, checkpoint, trim, ct, output);
                return held;
            }

            await CloseQuarantineAsync(entry, "Pushed", pushedReason ?? AutomaticQuarantineReason, automatic: pushedReason is null);
            return null;
        }
        catch (RunnerWorkspaceNoFollowDelete.Refusal ex) { return ex.Reason; }
        finally
        {
            Volatile.Write(ref _quarantineRemoval, 0);
        }
    }

    private async Task<string?> FinishInterruptedQuarantineAsync(QuarantinedDirectoryRecord entry, string? pushedReason,
        CancellationToken ct)
    {
        // An intent alone cannot identify a registration. With proof, a no-follow absence under
        // the repository lock can complete a legacy or interrupted worktree unlink receipt.
        if (entry.AutoRemovalRegistration is not { } proof)
            return "worktree_removal_unconfirmed";
        var worktree = entry.Path;
        var name = Path.GetFileName(worktree);
        if (!IsSlotLeaf(name) || name != entry.SlotId && !name.StartsWith(entry.SlotId + "-d", StringComparison.Ordinal)
            || Path.GetDirectoryName(worktree) != _service.WorktreeRoot)
            return "identity";

        var registration = proof.Path;
        if (Path.GetDirectoryName(registration) != _service.PrimaryRepository + "/.git/worktrees"
            || Path.GetFullPath(registration) != registration || !RegistrationNamesWorktree(proof.GitDirPointer, registration, worktree))
            return "registration_changed";
        if (entry.Head is null || entry.SettledLeaseGeneration is not null && string.IsNullOrEmpty(entry.Branch))
            return "unpushed_or_history_unknown";
        if (await RefreshOriginAsync(ct) is not null)
            return "origin_unavailable";

        await _repository.WaitAsync(ct);
        using var activity = _activity?.EnterLease();
        try
        {
            if (!RunnerWorkspaceNoFollowDelete.IsLinuxEntryAbsent(worktree))
                return proof.WorktreeRemoved == true ? "worktree_reappeared" : "worktree_removal_unconfirmed";

            var absent = RunnerWorkspaceNoFollowDelete.IsLinuxEntryAbsent(registration);
            if (absent && !proof.RegistrationRemovalStarted)
                return "registration_changed";
            if (!absent)
            {
                // A remount may renumber the device and mount. Use the current mount and full
                // stamps for the guarded delete, even when resuming a pre-CARD-2803 receipt.
                var current = RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(registration);
                if (!SameInode(current.ParentIdentity, proof.Leaf.ParentIdentity) || !SameInode(current.Identity, proof.Leaf.Identity)
                    || current.Kind != proof.Leaf.Kind)
                    return "registration_changed";
                var entries = await RunnerWorkspaceNoFollowDelete.InventoryAsync(registration, current.Identity, ct,
                    metadataOnly: true, protectRepositoriesUnder: registration, registration: true);
                if (!SameRegistration(entry, proof, entries))
                    return "registration_changed";
                // Once registration removal has started, HEAD may already be unlinked.
                // A symbolic HEAD on the recorded branch still belongs to the publication check,
                // so a moved tip reports that its commit is not on origin. Another branch is
                // accepted only when it resolves to the recorded head.
                if (!proof.RegistrationRemovalStarted
                    && await RegistrationHeadAsync(registration, ct) != entry.Head
                    && !HeadsRecordedBranch(registration, entry))
                    return "registration_changed";
                proof = proof with { Leaf = current, Entries = entries };
            }

            // A partially removed registration may already have lost the lock with the other entries.
            using var checkpoint = absent ? null : HoldCheckpointLock(registration);
            if (!absent && ProtectedRegistration(proof.Entries, checkpoint))
                return "registration_busy_or_protected";

            // Include the recorded branch and its reflog even when HEAD is detached or already unlinked.
            if (await PreservationRefusalAsync(new Owned(_service.PrimaryRepository, registration), entry.Branch, ct,
                    requiredHead: entry.Head, recovery: proof) is { } history)
                return history.Detail;
            var scan = ScanHolders(worktree, ct);
            if (!scan.Complete || scan.Holders.Count > 0)
                return scan.Complete ? "holders" : "holder_scan_incomplete";
            if (!absent)
                await RemoveProvedRegistrationAsync(entry, proof, ct, automatic: pushedReason is null);

            var listed = await SlotGitAsync(_service.PrimaryRepository, ct, "worktree", "list", "--porcelain", "-z");
            if (listed.ExitCode != 0 || listed.Stdout.Split('\0').Any(field => field.StartsWith("worktree ", StringComparison.Ordinal)
                    && RunnerWorkspaceService.PathsEqual(field["worktree ".Length..], worktree)))
                return "registration_changed";

            await CloseQuarantineAsync(entry, "Pushed", pushedReason ?? AutomaticQuarantineReason, automatic: pushedReason is null);
            return null;
        }
        catch (RunnerWorkspaceNoFollowDelete.Refusal ex)
        {
            return ex.Reason;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
        {
            return "filesystem_unreadable_or_changed";
        }
        finally { _repository.Release(); }
    }

    // Linux identities are device:inode. The no-follow walk checks every current device and mount.
    private static bool SameInode(string? current, string? recorded) =>
        current?.Split(':') is [_, var inode] && recorded?.Split(':') is [_, var previous] && inode == previous;

    // The commit HEAD resolves to, including a symbolic ref to another branch. Compared with the recorded head.
    private async Task<string?> RegistrationHeadAsync(string registration, CancellationToken ct)
    {
        var head = await SlotGitAsync(_service.PrimaryRepository, ct, "--git-dir=" + registration, "rev-parse", "--verify", "HEAD");
        var sha = head.Stdout.Trim();
        return head.ExitCode == 0 && IsFullSha(sha) ? sha : null;
    }

    private static bool HeadsRecordedBranch(string registration, QuarantinedDirectoryRecord entry)
    {
        var head = RunnerWorkspaceNoFollowDelete.ReadLinuxGitDirPointer(Path.Combine(registration, "HEAD")).Trim();
        return head == entry.Head || entry.Branch is not null && head == "ref: refs/heads/" + entry.Branch;
    }

    // chown changes ctime alone. Retain the full nanosecond mtime and all other inventory facts.
    // Git can replace logs/HEAD and touch logs. PreservationRefusalAsync checks the live history.
    // Only our own admitted delete can leave a subset.
    private bool SameRegistration(QuarantinedDirectoryRecord row, QuarantineRegistrationProof proof,
        RunnerWorkspaceNoFollowDelete.Entry[] entries)
    {
        if (!proof.RegistrationRemovalStarted && entries.Length != proof.Entries.Length)
            return false;
        var expected = proof.Entries.ToDictionary(file => file.Path, StringComparer.Ordinal);
        foreach (var file in entries)
        {
            if (!expected.TryGetValue(file.Path, out var original) || original.Directory != file.Directory)
                return false;
            if (file.Path == "logs/HEAD" && !file.Directory)
                continue;
            if (!SameInode(file.Identity, original.Identity))
                return false;
            if (file.Directory && (file.Path == "logs" || proof.RegistrationRemovalStarted))
                continue;
            if (original.WriteStamp?.Split(':') is not [var seconds, var nanos, _, _]
                || file.WriteStamp?.Split(':') is not [var sec, var ns, _, _] || seconds != sec || nanos != ns
                || file with { Identity = original.Identity, WriteStamp = original.WriteStamp } != original)
                return false;

            // The old receipt already binds the pointer and the primary repository.
            // A symbolic HEAD is resolved to its commit and compared with the recorded head.
            if (file.Path == "gitdir" && ReadPointer(file.Path) != proof.GitDirPointer)
                return false;
            if (file.Path == "commondir" && Path.GetFullPath(ReadPointer(file.Path).Trim(), proof.Path) != _service.PrimaryRepository + "/.git")
                return false;
            if (file.Path == "HEAD")
            {
                var head = ReadPointer(file.Path).Trim();
                if (head != row.Head && !head.StartsWith("ref: ", StringComparison.Ordinal))
                    return false;
            }
        }
        return expected.ContainsKey("gitdir") && expected.ContainsKey("commondir") && expected.ContainsKey("HEAD");

        string ReadPointer(string path) => RunnerWorkspaceNoFollowDelete.ReadLinuxGitDirPointer(Path.Combine(proof.Path, path));
    }

    private Task RecordRemovalAsync(QuarantinedDirectoryRecord quarantine, QuarantineRegistrationProof proof) =>
        MutateAsync(state => state.QuarantinedDirectories.Single(row => row.DirId == quarantine.DirId).AutoRemovalRegistration = proof);

    private async Task RemoveProvedRegistrationAsync(QuarantinedDirectoryRecord quarantine, QuarantineRegistrationProof proof,
        CancellationToken ct, bool automatic = true)
    {
        await RunnerWorkspaceNoFollowDelete.DeleteOwnedAsync(proof.Path, proof.Leaf.Identity, proof.Entries,
            null, null, ct, metadataOnly: true, expectedLeaf: proof.Leaf, protectRepositoriesUnder: proof.Path,
            registration: true, beforeDisposition: async _ =>
            {
                if ((automatic && !RemovalAuthorized(quarantine)) || _fence.Held())
                    throw new RunnerWorkspaceNoFollowDelete.Refusal("scheduled_execution_not_authorized", quarantine.Path);
                if (!proof.RegistrationRemovalStarted)
                    await RecordRemovalAsync(quarantine, proof with { WorktreeRemoved = true, RegistrationRemovalStarted = true });
                PhaseCut?.Invoke("during-quarantine-registration-removal");
            });
        PhaseCut?.Invoke("after-quarantine-registration-removal");
    }

    private static bool RegistrationNamesWorktree(string pointer, string registration, string worktree) =>
        !string.IsNullOrWhiteSpace(pointer) && Path.GetFullPath(pointer.Trim(), registration) == Path.Combine(worktree, ".git");

    private static RunnerWorkspaceNoFollowDelete.LinuxLock? HoldCheckpointLock(string registration)
    {
        try { return RunnerWorkspaceNoFollowDelete.HoldLinuxEmptyLock(Path.Combine(registration, CheckpointOutputLock)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException
            or EntryPointNotFoundException or DllNotFoundException)
        {
            throw new RunnerWorkspaceNoFollowDelete.Refusal("registration_busy_or_protected", registration);
        }
    }

    // The only exception is the root checkpoint file whose inode we hold exclusively.
    // Holder tokens are independent evidence of a build, even without the main lock.
    private static bool ProtectedRegistration(RunnerWorkspaceNoFollowDelete.Entry[] entries,
        RunnerWorkspaceNoFollowDelete.LinuxLock? checkpoint) =>
        entries.Any(file => file.Path == "modules" || file.Path.EndsWith(".holder", StringComparison.Ordinal)
            || file.Path.EndsWith(".lock", StringComparison.Ordinal)
                && (file.Path != CheckpointOutputLock || checkpoint is null || file.Identity != checkpoint.Identity));

    // Only a proven slot and its exact registration may be removed. The registration
    // is removed after the descriptor-based disposal has proved the worktree is gone.
    private async Task<string?> DisposeScheduledWorktreeAsync(WorkspaceSlotRecord slot, CancellationToken ct,
        QuarantinedDirectoryRecord? quarantine = null, Func<string, bool>? ignoredBuildOutput = null,
        RunnerWorkspaceNoFollowDelete.LinuxLock? checkpoint = null, Owned? admitted = null)
    {
        await _repository.WaitAsync(ct);
        using var activity = _activity?.EnterLease();
        try
        {
            // An unsettled quarantine has no lease stamp to prove.
            var requireLease = quarantine?.SettledLeaseGeneration is not null;
            if ((admitted ?? ProveOwnership(slot, requireLease).Owned) is not { } owned)
                return "identity";
            var treeLeaf = RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(owned.Path);
            var entries = await RunnerWorkspaceNoFollowDelete.InventoryAsync(owned.Path, treeLeaf.Identity, ct,
                allowLinks: true, metadataOnly: true, protectRepositoriesUnder: owned.Path, ignoredBuildOutput: ignoredBuildOutput);

            // Quarantine admission already proved the index, tree and history. Idle
            // retirement has its own admission. Outside writes are unsupported.
            if (admitted is null)
            {
                if (await DirtAsync(owned.Path, ct, verifyTrackedIndex: true) is not null)
                    return "dirty_or_status_unknown";
                if (await PreservationRefusalAsync(owned, null, ct) is not null)
                    return "unpushed_or_history_unknown";
            }
            // CARD-2505: nested repositories inside the worktree (never its own root .git) need their own custody.
            if (await WorkspaceSlotNestedRepositories.CustodyAsync(_service.InspectionGitAsync, owned.Path,
                    WorkspaceSlotNestedRepositories.Signatures(entries, skipRoot: true)
                        .Select(signature => signature with { Directory = Path.Combine(owned.Path, signature.Directory) }),
                    ct) is { } nested)
                return WorkspaceSlotNestedRepositories.Reason(nested);

            var adminLeaf = RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(owned.AdminDir);
            var adminEntries = await RunnerWorkspaceNoFollowDelete.InventoryAsync(owned.AdminDir, adminLeaf.Identity, ct,
                metadataOnly: true, protectRepositoriesUnder: owned.AdminDir, registration: true);
            QuarantineRegistrationProof? proof = null;
            if (quarantine is not null)
            {
                if (adminEntries.Length > 256)
                    return "registration_inventory_limit";
                if (ProtectedRegistration(adminEntries, checkpoint))
                    return "registration_busy_or_protected";
                var pointer = RunnerWorkspaceNoFollowDelete.ReadLinuxGitDirPointer(owned.AdminDir + "/gitdir");
                if (!RegistrationNamesWorktree(pointer, owned.AdminDir, owned.Path))
                    return "registration_changed";
                proof = new(owned.AdminDir, adminLeaf, pointer, adminEntries, WorktreeRemoved: false);
            }
            PhaseCut?.Invoke(quarantine is null ? "after-idle-retirement-inventory" : "before-quarantine-removal");
            // CARD-2688: the other names of an inode this delete removed may show the new ctime and link count.
            await RunnerWorkspaceNoFollowDelete.DeleteOwnedAsync(owned.Path, treeLeaf.Identity, entries, null, null, ct,
                allowLinks: true, metadataOnly: true, expectedLeaf: treeLeaf, protectRepositoriesUnder: owned.Path,
                links: new RunnerWorkspaceNoFollowDelete.LinkRemovals(), ignoredBuildOutput: ignoredBuildOutput,
                beforeDisposition: async token =>
                {
                    if (ProveOwnership(slot, requireLease).Owned != owned
                        || RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(owned.AdminDir) != adminLeaf)
                        throw new RunnerWorkspaceNoFollowDelete.Refusal("identity", owned.Path);
                    await RunnerWorkspaceNoFollowDelete.ValidateRemainingAsync(owned.AdminDir, adminEntries, token,
                        metadataOnly: true, protectRepositoriesUnder: owned.AdminDir, registration: true);
                    var finalScan = ScanHolders(owned.Path, token);
                    if (!finalScan.Complete || finalScan.Holders.Count > 0)
                        throw new RunnerWorkspaceNoFollowDelete.Refusal(
                            finalScan.Complete ? "holders" : "holder_scan_incomplete", owned.Path);
                    if (!RemovalAuthorized(quarantine) || _fence.Held())
                        throw new RunnerWorkspaceNoFollowDelete.Refusal("scheduled_execution_not_authorized", owned.Path);
                    var continuing = quarantine?.AutoRemovalStarted == true;
                    if (quarantine is not null && !await MutateAsync(state =>
                        {
                            var row = state.QuarantinedDirectories.First(item => item.DirId == quarantine.DirId);
                            if (!row.IsOpen || row.AutoRemovalStarted != continuing)
                                return false;
                            if (!continuing)
                            {
                                row.AutoRemovalStarted = true;
                                row.AutoRemovalRegistration = proof;
                            }
                            return true;
                        }))
                        throw new RunnerWorkspaceNoFollowDelete.Refusal("quarantine_closed", owned.Path);
                    if (quarantine is not null)
                        PhaseCut?.Invoke("after-quarantine-intent");
                });
            if (quarantine is not null)
            {
                PhaseCut?.Invoke("before-quarantine-unlink-receipt");
                proof = proof! with { WorktreeRemoved = true };
                await RecordRemovalAsync(quarantine, proof);
                PhaseCut?.Invoke("after-quarantine-worktree-unlink");
                await RemoveProvedRegistrationAsync(quarantine, proof, ct);
                return null;
            }
            await RunnerWorkspaceNoFollowDelete.DeleteOwnedAsync(owned.AdminDir, adminLeaf.Identity, adminEntries, null,
                null, ct, metadataOnly: true, expectedLeaf: adminLeaf, protectRepositoriesUnder: owned.AdminDir, registration: true,
                beforeDisposition: _ =>
                {
                    if (!RunnerWorkspaceNoFollowDelete.IsLinuxEntryAbsent(owned.Path))
                        throw new RunnerWorkspaceNoFollowDelete.Refusal("worktree_reappeared", owned.Path);
                    return Task.CompletedTask;
                });
            return null;
        }
        catch (RunnerWorkspaceNoFollowDelete.Refusal ex)
        {
            return ex.Reason;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
        {
            return "filesystem_unreadable_or_changed";
        }
        finally { _repository.Release(); }
    }

    private async Task<(string Diff, string Untracked, string Commits, string Autostash)> LossAsync(QuarantinedDirectoryRecord entry, CancellationToken ct)
    {
        var diff = await SlotGitAsync(entry.Path, ct, "diff", "HEAD", "--binary");
        var untracked = await SlotGitAsync(entry.Path, ct, "ls-files", "--others", "--exclude-standard");
        var commits = await SlotGitAsync(entry.Path, ct, "log", "-p", "--binary", "HEAD", "--not", "--remotes=origin");
        if (diff.ExitCode != 0 || untracked.ExitCode != 0 || commits.ExitCode != 0)
            throw Refuse("The quarantined directory's diff could not be read; nothing was removed.");
        // CARD-2690: a stopped rebase or merge autostash, shown against the HEAD it was taken from.
        // Only a missing entry is skipped: one that cannot be read or shown refuses like the diff.
        var autostash = "";
        var gitDir = await SlotGitAsync(entry.Path, ct, "rev-parse", "--absolute-git-dir");
        foreach (var name in AutostashFiles)
        {
            var file = gitDir.Stdout.Trim() + "/" + name;
            if (gitDir.ExitCode == 0 && MissingEntry(file))
                continue;
            if (gitDir.ExitCode != 0 || !ReadHistoryFile(file, false, [], out var sha)
                || await SlotGitAsync(entry.Path, ct, "show", "--binary", "--diff-merges=first-parent", sha!) is not { ExitCode: 0 } show)
                throw Refuse("The quarantined directory's autostash " + name + " could not be read; nothing was removed.");
            autostash += show.Stdout;
        }
        return (diff.Stdout, untracked.Stdout, commits.Stdout, autostash);
    }

    private void RetainLoss(QuarantinedDirectoryRecord entry, (string Diff, string Untracked, string Commits, string Autostash) loss)
    {
        var root = RetainedRoot + "/quarantine/" + entry.DirId;
        _fileSystem.CreateDirectory(root);
        File.WriteAllText(root + "/diff.patch", loss.Diff);
        File.WriteAllText(root + "/untracked.txt", loss.Untracked);
        File.WriteAllText(root + "/commits.patch", loss.Commits);
        File.WriteAllText(root + "/autostash.patch", loss.Autostash);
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
        // An older server can still ask for more. Refuse it before anything is recorded.
        if (request.All || request.Slots is not { Count: 1 } targets || string.IsNullOrWhiteSpace(targets[0]))
            throw Refuse(WorkspaceSlotCodes.ColdResetNeedsOneSlot + ": a cold reset names exactly one slot.");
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
        // An older server names every slot when it is asked for all of them.
        if (request.All || request.Targets is { Count: > 1 } || request.Slots is { Count: > 1 })
            throw Refuse(WorkspaceSlotCodes.ColdResetNeedsOneSlot + ": a cold reset names exactly one slot.");
        if (request.RequestId == Guid.Empty || request.Targets is not { Count: > 0 } targets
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
        WorkspaceSlotRecord slot, CancellationToken ct, bool direct, ResetMode? mode = null, WorktreeMounts? mounts = null)
    {
        if (direct && _fence.Held())
            return (null, true);
        var failure = await PreflightFreeAsync(slot, mounts ?? CaptureMounts(), ct);
        if (failure is not null)
            return (failure, false);

        var owned = ProveOwnership(slot);
        if (direct && _fence.Held())
            return (null, true);
        // CARD-2126: the no-follow clean keeps any entry it cannot prove (unreadable file, Git store).
        var clean = owned.Owned is { } proven
            ? await CleanSlotAsync(proven.Path, mode ?? new(true), ct)
            : "clean: " + owned.Failure!.Detail;
        failure = clean is null
            ? await CheckFreeAsync(slot, ct)
            : WorkspaceSlotNestedRepositories.Reason(clean) is { } custody
                ? new Failure("custody", custody, clean)
                : new Failure("filesystem", "cold-reset", clean);
        return (failure, false);
    }


    // ---------------------------------------------------------------- maintenance and recovery

    // Once a cleanup lends the dispatcher gate a sibling can settle or even reuse the next slot.
    private IEnumerable<WorkspaceSlotRecord> PendingSlots(RunSlotCleanup? outside, Func<WorkspaceSlotRecord, bool> pending)
    {
        var refresh = false;
        foreach (var saved in _ledger.Read().Slots.Where(pending))
        {
            if (!refresh) yield return saved;
            else if (_ledger.Read().Slot(saved.Id) is { } slot && slot.LeaseGeneration == saved.LeaseGeneration && pending(slot))
                yield return slot;
            refresh = outside is not null;
        }
    }

    /// <summary>Pool maintenance on slot operations: deferred releases, quarantine rechecks, idle retirement.</summary>
    public Task MaintainAsync(CancellationToken ct) => MaintainAsync(false, null, ct);

    internal async Task MaintainAsync(bool startup, RunSlotCleanup? outside, CancellationToken ct)
    {
        if (startup) await RecoverAsync(null, outside, ct);
        if (_ledger.IsDirect)
            foreach (var slot in _ledger.Read().Slots.Where(IsDirectResetInProgress))
                await FinishDirectColdResetAsync(slot, ct);
        var now = _clock.GetUtcNow();
        var retried = false;
        foreach (var slot in PendingSlots(outside, slot => slot.State == WorkspaceSlotStates.Leased
                     && slot.ReleaseRequested && slot.NextLingerAt <= now))
        {
            retried = true;
            await SettleAsync(slot.Id, allowDefer: true, ct, outside);
        }
        // A quarantine check or terminal inventory can also discover the repository outage.
        if (!retried && _ledger.Read().LastOriginFailure is not null)
            await RefreshOriginAsync(ct);
        var mounts = CaptureMounts();
        await RecheckSettledQuarantinesAsync(mounts, ct);
        if (OperatingSystem.IsLinux() && !_fence.Held())
        {
            if (Settings.ScheduledExecute) await RetireIdleAsync(mounts, ct);
            if (!_ledger.IsDirect) await TrimFreeAsync(mounts, ct);
        }
    }

    private static bool MayTrim(WorkspaceSlotRecord slot) =>
        slot.State == WorkspaceSlotStates.Free && slot.TaskId is null && slot.PreparationId is null
        && slot.Recipient is null && slot.BoundAttempt is null && slot.Branch is null && slot.Sha is null
        && !slot.Cold && !slot.ReleaseRequested && !slot.SettledRelease && !slot.TerminalReleaseVerified
        && slot.Creation is null && slot.ColdResetPending is null && slot.LastResetKind is null or "warm" or "rehome";

    // The executor serializes maintenance. Size before reserving, then compare the exact Free
    // generation under the pool lock so a lease that won during the walk always takes priority.
    private async Task TrimFreeAsync(WorktreeMounts mounts, CancellationToken ct)
    {
        var state = _ledger.Read();
        if (!state.Slots.Any(MayTrim) || !DistinctRoots(state)) return;
        var budget = new WorkspaceSlotWalk(_clock, TimeSpan.FromSeconds(60), ct);
        var open = state.QuarantinedDirectories.Where(q => q.IsOpen).Select(q => q.Path);
        if (MeasureRoots(open, budget) is not long quarantine) return;
        var allowance = Allowance(state, quarantine);
        long largest = 0;
        WorkspaceSlotRecord? winner = null;
        IReadOnlySet<string>? output = null;
        foreach (var slot in state.Slots.Where(MayTrim))
        {
            var size = MeasureForTrim(slot, allowance, budget);
            if (size.Bytes is not long bytes) return;
            if (bytes <= allowance || size.Output is not { Count: > 0 }) continue;
            if (winner is not null && (bytes < largest || bytes == largest && slot.Number >= winner.Number)) continue;
            largest = bytes;
            winner = slot;
            output = size.Output;
        }
        if (winner is null) return;

        PhaseCut?.Invoke("trim-selected");
        var reserved = await MutateAsync(current =>
        {
            var slot = current.Slot(winner.Id);
            if (slot is null || !MayTrim(slot) || slot.Path != winner.Path
                || slot.LeaseGeneration != winner.LeaseGeneration || slot.DirectoryGeneration != winner.DirectoryGeneration)
                return false;
            slot.State = WorkspaceSlotStates.ColdResetting;
            return true;
        }, ct);
        if (!reserved) return;

        async Task RestoreFreeAsync(bool trimmed)
        {
            await MutateAsync(current =>
            {
                var slot = current.Slot(winner.Id)!;
                slot.State = WorkspaceSlotStates.Free;
                if (trimmed) slot.LastResetKind = "trim";
            });
            SignalFreed();
        }

        var started = false;
        try
        {
            PhaseCut?.Invoke("trim-reserved");
            var gate = _service.WorkspaceUseGate;
            await using var admission = gate is null ? null : await gate.TryAcquireSlotQuarantineRemovalAsync(winner.Path, ct);
            ct.ThrowIfCancellationRequested();
            if (gate is not null && admission is null) return;

            // From here an interruption leaves ColdResetting for recovery on reconnect or restart.
            started = true;
            PhaseCut?.Invoke("before-trim-clean");
            var (failure, _) = await CleanColdSlotAsync(winner, ct, direct: false, new(false, output), mounts);
            if (failure is not null)
                await QuarantineAndRehomeAsync(winner, failure.Class, failure.Reason, failure.Detail, ct);
            else
                await RestoreFreeAsync(trimmed: true);
        }
        finally
        {
            if (!started) await RestoreFreeAsync(trimmed: false);
        }
    }

    private async Task RetireIdleAsync(WorktreeMounts mounts, CancellationToken ct)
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

            var gate = _service.WorkspaceUseGate;
            await using var admission = gate is null ? null : await gate.TryAcquireSlotQuarantineRemovalAsync(candidate.Path, ct);
            if (gate is not null && admission is null)
            {
                await MutateAsync(state => state.Slot(candidate.Id)!.State = WorkspaceSlotStates.Free);
                return;
            }

            var failure = await PreflightFreeAsync(candidate, mounts, ct);
            if (failure is null && await DisposeScheduledWorktreeAsync(candidate, ct) is { } refusal)
                failure = new Failure("custody", "retire", refusal);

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

    // A live release may have lent the gate to this request. Only its writer can finish the transition.
    // A release can resume its own settlement, never an interrupted lease.
    internal async Task<PhoneHomeWorkspaceSlotReleaseResponse?> RecoverReleaseAsync(
        PhoneHomeWorkspaceSlotReleaseRequest request, CancellationToken ct, RunSlotCleanup? outside = null)
    {
        var slot = ReadReleaseOwner(_ledger.Read(), request);
        while (_cleaning.TryGetValue(slot.Id, out var writer))
        {
            if (outside is null) return Deferred(slot, "release in progress");
            await outside(() => writer.Finished.Task.WaitAsync(ct));
            // A mirror can acquire the next generation before the duplicate returns to the gate.
            slot = ReadReleaseOwner(_ledger.Read(), request);
        }
        return slot.State is WorkspaceSlotStates.Releasing or WorkspaceSlotStates.Rehoming
            ? await RecoverTransitionAsync(slot, isolateFailure: false, ct, outside) : null;
    }

    internal async Task RecoverForMirrorAsync(Guid taskId, CancellationToken ct, RunSlotCleanup? outside = null)
    {
        // The interrupted lease may never have returned coordinates. Try each row once, even
        // after a sibling failed, but never issue another lease for an unresolved task.
        var blocked = false;
        foreach (var slot in PendingSlots(outside, IsTransition))
        {
            if (await RecoverTransitionAsync(slot, isolateFailure: true, ct, outside) is null)
                blocked |= slot.TaskId == taskId;
        }
        if (blocked)
            throw Refuse("Workspace slot recovery is incomplete for task " + taskId);
    }

    private async Task<PhoneHomeWorkspaceSlotReleaseResponse?> RecoverTransitionAsync(
        WorkspaceSlotRecord slot, bool isolateFailure, CancellationToken ct, RunSlotCleanup? outside = null)
    {
        ct.ThrowIfCancellationRequested();
        if (_cleaning.ContainsKey(slot.Id)) return null;
        try
        {
            // Only an unissued first lease has creation intent for its own directory.
            // Finish that add before the ordinary settlement, including all custody checks.
            if (slot.State == WorkspaceSlotStates.Leasing && slot.Creation is { Generation: 1 } initial
                && slot.DirectoryGeneration == 1 && await UncreatedAsync(slot.Path, ct)
                && await AddDirectoryAsync(slot.Id, slot.Path, initial, ct) is { } error)
                throw new IOException("Interrupted slot creation failed: " + error);
            if (slot.State != WorkspaceSlotStates.Rehoming)
                return await SettleAsync(slot.Id, allowDefer: false, ct, outside);

            await RehomeAsync(slot.Id, ct);
            return new("quarantined", slot.Id, slot.LeaseGeneration);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex,
                "Workspace slot recovery failed on runner {Runner} slot {Slot} generation {Generation} task {Task} state {State}",
                RunnerId, slot.Id, slot.LeaseGeneration, slot.TaskId, slot.State);
            ct.ThrowIfCancellationRequested();
            if (!isolateFailure)
                throw;
            return null;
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
    public Task RecoverAsync(IReadOnlyCollection<(string SlotId, int Generation)>? confirmed, CancellationToken ct) =>
        RecoverAsync(confirmed, null, ct);

    private async Task RecoverAsync(IReadOnlyCollection<(string SlotId, int Generation)>? confirmed, RunSlotCleanup? outside, CancellationToken ct)
    {
        foreach (var slot in PendingSlots(outside, s => IsTransition(s) || s.State is WorkspaceSlotStates.ColdResetting
                     or WorkspaceSlotStates.Retiring || confirmed is not null && s.State == WorkspaceSlotStates.Leased))
        {
            switch (slot.State)
            {
                case WorkspaceSlotStates.ColdResetting when _ledger.IsDirect && IsDirectResetInProgress(slot):
                    await FinishDirectColdResetAsync(slot, ct);
                    break;
                case WorkspaceSlotStates.Leasing or WorkspaceSlotStates.Releasing or WorkspaceSlotStates.Rehoming:
                    await RecoverTransitionAsync(slot, isolateFailure: confirmed is null && !_ledger.IsDirect, ct, outside);
                    break;
                case WorkspaceSlotStates.ColdResetting:
                case WorkspaceSlotStates.Leased when confirmed is not null && !confirmed.Contains((slot.Id, slot.LeaseGeneration)):
                    await SettleAsync(slot.Id, allowDefer: false, ct, outside);
                    break;
                case WorkspaceSlotStates.Retiring:
                    await MutateAsync(state => state.Slot(slot.Id)!.State = WorkspaceSlotStates.Free);
                    break;
            }
        }
    }

    public Task StartAsync(CancellationToken ct) => MaintainAsync(true, null, ct);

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
                throw Refuse("Mirror fetch failed: " + RunnerGitProcess.FetchDiagnostic(fetch.Stderr));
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
        var fetch = await RepositoryGitAsync(ct, "fetch", "origin", "+refs/heads/" + branch + ":refs/remotes/origin/" + branch);
        if (fetch.ExitCode != 0)
            throw Refuse("published fetch failed");
        var tip = await SlotGitAsync(_service.PrimaryRepository, ct, "rev-parse", "refs/remotes/origin/" + branch);
        if (tip.ExitCode != 0 || !IsFullSha(tip.Stdout.Trim()))
            throw Refuse("published tip read failed");
        return tip.Stdout.Trim();
    }

    /// <summary>
    /// CARD-0824 S3. Every slot git call opts into long paths. Legacy <c>task-&lt;id&gt;</c> mirrors call
    /// <see cref="RunnerWorkspaceService.GitAsync"/> directly and stay byte-identical.
    /// </summary>
    private async Task<(int ExitCode, string Stdout, string Stderr)> SlotGitAsync(
        string workingDirectory, CancellationToken ct, params string[] args)
    {
        try
        {
            return await _service.GitAsync(workingDirectory, ct, OperatingSystem.IsLinux() && args.Contains("-z"),
                ["-c", "core.longpaths=true", ..args]);
        }
        catch (System.Text.DecoderFallbackException)
        {
            return (1, "", "Git returned a path which is not valid UTF-8");
        }
    }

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
            WriteLedger(state);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<T> MutateAsync<T>(Func<WorkspaceSlotLedgerState, T> change, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var state = _ledger.Read();
            var result = change(state);
            WriteLedger(state);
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
            WriteLedger(state);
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
