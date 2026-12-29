using Antiphon.GitApi;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0604 D-15. The desktop half of the mirror-worktree design for remote ordinary tasks.
///
/// Checkout tasks retain their registered desktop checkout. Recorded RefOnly tasks own a durable
/// repository/ref binding and an identity-only WorktreePath; no desktop checkout is created.
/// Both strategies exchange exact commits through origin and use the same publication, ancestry,
/// reservation and repository-lease engine. Checkout advances by clean FF; RefOnly advances by
/// expected-old CAS. Neither strategy resets or overwrites divergent work. CARD-1729 Phase 9: the mirror-binding and
/// slot-decision rows go through the caller's <see cref="IRemoteWorkspaceStore"/> and <see cref="IUnitOfWork"/>.
/// </summary>
public sealed class RemoteWorkspaceService : IRemoteSettlementSync
{
    private readonly ISessionRunnerDirectory _runners;
    private readonly ILandingGit _git;
    private readonly ILogger<RemoteWorkspaceService> _logger;
    private readonly ITaskProgressGit? _progressGit;
    private readonly IRepositoryMutationLease? _leases;
    private readonly IWorkspaceReservationJournal? _reservations;
    private readonly IRunnerMirrorPublisher _mirrorPublisher;
    private readonly RepositoryLeaseWaiters? _leaseWaiters;
    private readonly int _remotePrepPushBudgetMinutes;
    private readonly bool _workspaceSlots;
    private readonly DelegationSettings _delegationSnapshot;
    private readonly IOptionsMonitor<DelegationSettings>? _delegationMonitor;
    private readonly WorkspaceSlotRoleGate _roleGate;
    private readonly RefOnlyDesktopWorkspaceService? _refWorkspaces;
    private readonly IDirectWorkspaceSlotClient? _directSlots;
    internal Action? BeforeRemoveMirrorCommand { get; set; }
    internal Func<string, CancellationToken, Task>? SyncBoundaryAsync { get; set; }

    public RemoteWorkspaceService(
        ISessionRunnerDirectory runners,
        ILandingGit git,
        ILogger<RemoteWorkspaceService> logger,
        ITaskProgressGit? progressGit = null,
        IRepositoryMutationLease? leases = null,
        IWorkspaceReservationJournal? reservations = null,
        IOptions<DelegationSettings>? settings = null,
        IRunnerMirrorPublisher? mirrorPublisher = null,
        RepositoryLeaseWaiters? leaseWaiters = null,
        IOptionsMonitor<DelegationSettings>? monitor = null,
        WorkspaceSlotRoleGate? roleGate = null,
        TaskWorkspaceContextResolver? workspaceContexts = null,
        IDirectWorkspaceSlotClient? directSlots = null)
    {
        _directSlots = directSlots;
        _runners = runners;
        _git = git;
        _logger = logger;
        _progressGit = progressGit;
        _leases = leases;
        _reservations = reservations;
        _mirrorPublisher = mirrorPublisher ?? new PhoneHomeRunnerMirrorPublisher(runners);
        _leaseWaiters = leaseWaiters;
        var configured = settings?.Value ?? new DelegationSettings();
        SyncBudget = TimeSpan.FromSeconds(configured.RunnerSyncBudgetSeconds);
        _remotePrepPushBudgetMinutes = configured.RemotePrepPushBudgetMinutes;
        _workspaceSlots = configured.WorkspaceSlotsEnabled;
        _delegationSnapshot = configured;
        _delegationMonitor = monitor;
        // CARD-0824 S1c S-3: the flag stays restart-only (IOptions). The role lists are read live, from the monitor.
        _roleGate = roleGate ?? new WorkspaceSlotRoleGate(monitor, NullLogger<WorkspaceSlotRoleGate>.Instance);
        if (workspaceContexts is not null && progressGit is not null && leases is not null)
            _refWorkspaces = new(workspaceContexts, git, progressGit, leases);
    }

    /// <summary>
    /// CARD-0657 D-3. The whole settlement sync attempt's deadline:
    /// <c>Delegation:RunnerSyncBudgetSeconds</c> (default 120). A busy repository lease is waited
    /// for inside it, not refused at once.
    /// </summary>
    public TimeSpan SyncBudget { get; init; }

    /// <summary>The clock <see cref="SyncBudget"/> is measured on.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>How long a sync waits before asking again for a busy repository lease.</summary>
    public TimeSpan LeaseRetryInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The default for <see cref="LeaseWaitSlice"/>.</summary>
    public static readonly TimeSpan DefaultLeaseWaitSlice = TimeSpan.FromSeconds(10);

    /// <summary>
    /// CARD-0657 R4. The longest ONE sync attempt waits for a busy repository lease. The attempt
    /// runs inside a dispatcher sweep, so a lease that stays busy must not hold that sweep for the
    /// whole <see cref="SyncBudget"/>.
    /// </summary>
    public TimeSpan LeaseWaitSlice { get; init; } = DefaultLeaseWaitSlice;

    /// <summary>Where a task's lease wait is carried from one sweep's attempt to the next.</summary>
    public RunnerSyncLeaseWaits LeaseWaits { get; init; } = RunnerSyncLeaseWaits.Process;

    /// <summary>Test seam: called each time the sync finds the repository lease busy.</summary>
    public Action? LeaseBusyObserved { get; init; }

    /// <summary>The mirror directory name for a task: the dispatcher's own short form.</summary>
    public static string MirrorName(Guid taskId) => "task-" + taskId.ToString("N")[..8];

    /// <summary>
    /// Pushes the task branch to origin so the runner has something to fetch. A push failure is
    /// NOT a fallback to a local launch: a remote task whose branch never reached origin has no
    /// source to run against, so the caller keeps it Queued with a warning.
    /// </summary>
    public async Task<RemotePushResult> PushBranchAsync(AgentTask task, CancellationToken ct)
    {
        if (!Enum.IsDefined(task.DesktopWorkspaceKind)) return new(false, null, "desktop_workspace_kind_invalid");
        if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.Checkout && task.TaskRefWorkspaceBindingId is not null)
            return new(false, null, "desktop_workspace_binding_contradictory");
        if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
            return await PushRefOnlyBranchAsync(task, ct);
        if (WindowsSlotCheckout.IsPending(task.WorktreePath))
            return await PushPendingWindowsSlotAsync(task, ct);
        if (string.IsNullOrWhiteSpace(task.WorktreePath) || string.IsNullOrWhiteSpace(task.WorktreeBranch))
            return new RemotePushResult(false, null, "the task has no desktop worktree or branch");

        var head = await _git.RunAsync(task.WorktreePath, ["rev-parse", "HEAD"], ct);
        if (head.ExitCode != 0)
            return new RemotePushResult(false, null, "could not read the desktop worktree HEAD: " + Tail(head.Diagnostic));
        var sha = head.Output.Trim();

        var origin = await _git.RunAsync(task.WorktreePath, ["remote", "get-url", "origin"], ct);
        if (origin.ExitCode != 0 || !RepositoryCloneSource.TryNormalize(origin.Output, out var repository))
            return new RemotePushResult(false, sha, "the desktop worktree origin could not be read");

        var push = await _git.RunAsync(
            task.WorktreePath,
            ["push", "origin", task.WorktreeBranch],
            new LandingGitRunOptions(
                TimeSpan.FromMinutes(_remotePrepPushBudgetMinutes),
                new RepositoryChildTag(task.Id, RepositoryChildPurposes.RemotePrepPush)),
            ct);
        if (push.ExitCode != 0)
            return new RemotePushResult(false, sha, "git push failed: " + Tail(push.Diagnostic));
        return new RemotePushResult(true, sha, null, repository);
    }

    /// <summary>
    /// CARD-0824 S3 D-4. The desktop checkout is the sentinel, so the branch is pushed from the
    /// repository rather than from a directory that was never created.
    /// </summary>
    private async Task<RemotePushResult> PushPendingWindowsSlotAsync(AgentTask task, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(task.RepoPath) || string.IsNullOrWhiteSpace(task.WorktreeBranch))
            return new(false, null, "the windows slot task has no repository or branch");
        var repo = task.RepoPath;
        var full = "refs/heads/" + task.WorktreeBranch;
        var head = await _git.RunAsync(repo, ["rev-parse", full], ct);
        if (head.ExitCode != 0)
            return new(false, null, "could not read the windows slot branch: " + Tail(head.Diagnostic));
        var sha = head.Output.Trim();
        var origin = await _git.RunAsync(repo, ["remote", "get-url", "origin"], ct);
        if (origin.ExitCode != 0 || !RepositoryCloneSource.TryNormalize(origin.Output, out var repository))
            return new(false, sha, "the repository origin could not be read");
        var push = await _git.RunAsync(
            repo,
            ["push", "origin", full + ":" + full],
            new LandingGitRunOptions(
                TimeSpan.FromMinutes(_remotePrepPushBudgetMinutes),
                new RepositoryChildTag(task.Id, RepositoryChildPurposes.RemotePrepPush)),
            ct);
        if (push.ExitCode != 0)
            return new(false, sha, "git push failed: " + Tail(push.Diagnostic));
        return new(true, sha, null, repository);
    }

    private async Task<RemotePushResult> PushRefOnlyBranchAsync(AgentTask task, CancellationToken ct)
    {
        var baseline = TaskProgressJson.TryReadBaseline(task.ProgressBaselineJson);
        if (_refWorkspaces is null || _leases is null || baseline?.SchemaVersion != 2
            || string.IsNullOrWhiteSpace(task.RepoPath) || string.IsNullOrWhiteSpace(task.RunnerId)
            || RunnerRequestIntent.IsDesktopAlias(task.RunnerId))
            return new(false, null, "ref_only_preparation_unavailable");
        await using var lease = await _leases.TryAcquireAsync(task.RepoPath,
            new RepositoryLeaseOwnerTag(task.Id, RepositoryChildPurposes.RemotePrepPush), ct);
        if (lease is null) return new(false, null, RemoteSettlementSyncReasons.LeaseBusy);
        try
        {
            var observed = await _refWorkspaces.InspectAsync(task, baseline.Primary, null, ct);
            if (!_leases.Owns(lease, observed.Context.CommonDirectory!))
                return new(false, null, "ref_only_repository_lease_required");
            var repo = observed.Context.GitWorkingDirectory;
            var origin = await _git.RunAsync(repo, ["remote", "get-url", "--push", "--all", "origin"], ct);
            var urls = origin.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (!origin.Succeeded || urls.Length != 1 || !RepositoryCloneSource.TryNormalize(urls[0], out var repository))
                return new(false, observed.Sha, RemoteSettlementSyncReasons.EndpointAmbiguous);
            // Freeze the owned source under the repository lease. A moving ref or canonical
            // HEAD cannot select later content, and a non-FF remote refuses the ordinary push.
            var push = await _git.RunAsync(repo,
                ["push", "--no-follow-tags", "origin", observed.Sha + ":" + observed.Context.FullRef],
                new LandingGitRunOptions(TimeSpan.FromMinutes(_remotePrepPushBudgetMinutes),
                    new RepositoryChildTag(task.Id, RepositoryChildPurposes.RemotePrepPush)), ct);
            return push.Succeeded ? new(true, observed.Sha, null, repository)
                : new(false, observed.Sha, "ref_only_push_failed");
        }
        catch (ConflictException ex) { return new(false, null, ex.Code); }
    }

    /// <summary>
    /// CARD-1032. Commits the preparation identity before the mirror request is sent. A live store
    /// id is required; without one the caller sends the legacy path-only request. An existing row
    /// for this task, attempt, runner, and store is reused so a restarted process repeats the same
    /// request. A row recorded for another store is left as debt: it is not completed, deleted, or
    /// retargeted, and the live store receives its own preparation.
    /// </summary>
    public async Task<MirrorBindingExpectation?> BeginMirrorPreparationAsync(
        IRemoteWorkspaceStore persistence, IUnitOfWork work, AgentTask task, string sha, string repository, CancellationToken ct)
    {
        // CARD-2140 S2: a direct slot preparation is keyed to runner "desktop" and the direct runner's store.
        var direct = WindowsSlotCheckout.IsDirectPending(task);
        if (task.Attempt < 1 || !direct && string.IsNullOrWhiteSpace(task.RunnerId) || string.IsNullOrWhiteSpace(task.WorktreeBranch))
            return null;
        var runnerId = direct ? RunnerPlatformWire.DesktopId : task.RunnerId!;
        var store = direct ? await DirectStoreAsync(ct) : _runners.GetLiveStoreId(task.RunnerId);
        if (store is null)
            return null;
        var storeId = store.Value.ToString("D");

        var existing = await persistence.FindPreparationAsync(task.Id, task.Attempt, runnerId, storeId, ct);
        if (existing is not null)
            return ExpectationFrom(existing);

        var row = new TaskWorktreeMirrorBinding
        {
            Id = Guid.NewGuid(),
            TaskId = task.Id,
            Attempt = task.Attempt,
            PreparationId = Guid.NewGuid(),
            RunnerId = runnerId,
            RunnerStoreId = storeId,
            BindingId = Guid.Empty,
            RepositoryIdentity = repository,
            CommonDirectory = "",
            GitDirectory = "",
            WorktreePath = "",
            SourceFullRef = "refs/heads/" + task.WorktreeBranch,
            CreationBaselineSha = sha,
            CreatedAt = DateTime.UtcNow,
        };
        persistence.AddMirrorBinding(row);
        await work.SaveAsync(ct);
        return ExpectationFrom(row);
    }

    /// <summary>
    /// CARD-0824 S1c S-3. The lease decision for a task now: the server flag, the role allow-list and SourceLanding. The
    /// runner's <c>workspaceSlotV1</c> and the committed preparation are checked by <see cref="ResolveSlotDecisionAsync"/>.
    /// </summary>
    public WorkspaceSlotDecision DecideSlot(AgentTask task, RunnerDescriptor? runner = null)
    {
        if (!_workspaceSlots)
            return new WorkspaceSlotDecision(false, "flag_off");
        // A Windows runner never inherits the server2 global role string. Other platforms ignore the Windows keys.
        if (!IsWindowsRunner(runner))
        {
            var verdict = _roleGate.Evaluate(task.Role, task.SourceLandingOperationId);
            return new WorkspaceSlotDecision(verdict.Lease, verdict.Reason);
        }

        return DecideWindowsSlot(task);
    }

    private WorkspaceSlotDecision DecideWindowsSlot(AgentTask task)
    {
        if (!TryReadDelegation(out var settings))
            return new WorkspaceSlotDecision(false, WorkspaceSlotRoleVerdict.WindowsRolesInvalid);
        return WindowsSlotCheckout.DecideListed(settings, task);
    }

    private bool TryReadDelegation(out DelegationSettings settings)
    {
        if (_delegationMonitor is null)
        {
            settings = _delegationSnapshot;
            return true;
        }

        try
        {
            settings = _delegationMonitor.CurrentValue;
            return true;
        }
        catch (OptionsValidationException)
        {
            settings = _delegationSnapshot;
            return false;
        }
    }

    private static bool IsWindowsRunner(RunnerDescriptor? runner) => WindowsSlotCheckout.IsWindows(runner);

    /// <summary>The detail prefix of every <see cref="AgentTaskEventType.WorkspaceSlotDecision"/> event.</summary>
    public const string SlotDecisionPrefix = "workspace_slot_decision: ";

    /// <summary>
    /// CARD-0824 S1c S-4 (T-D-4/T-D-5). The lease decision for this preparation. Only with the flag on, a committed
    /// preparation and a runner that advertises <c>workspaceSlotV1</c> is anything decided or recorded; otherwise the
    /// request is the legacy shape and no event is written (flag-off handling stays byte-identical). The first decision
    /// for a preparation is saved as a <see cref="AgentTaskEventType.WorkspaceSlotDecision"/> event BEFORE its first send
    /// and reused for every resend of that preparation, so a role flip between a lost reply and its resend can never
    /// strand a slot or put a task-&lt;id8&gt; beside one. Only a definitive runner refusal clears it
    /// (<see cref="RecordSlotDecisionCleared"/>); the next send then decides again.
    /// </summary>
    public async Task<WorkspaceSlotDecision> ResolveSlotDecisionAsync(
        IRemoteWorkspaceStore persistence, IUnitOfWork work, AgentTask task, MirrorBindingExpectation? expectation, DateTime at, CancellationToken ct)
    {
        // CARD-2140 S2 (D-3): the direct transport offers slot leases only, so its decision is always a slot.
        var direct = WindowsSlotCheckout.IsDirectPending(task);
        var runner = direct ? null : await _runners.DescribeAsync(task.RunnerId, ct);
        if (expectation is null || !direct && (!_workspaceSlots || !AdvertisesSlots(runner)))
            return new WorkspaceSlotDecision(false, "ineligible");

        var preparation = "preparation=" + expectation.PreparationId.ToString("D");
        var events = await persistence.ListSlotDecisionEventsAsync(task.Id, preparation, ct);
        var decided = events.Where(e => !e.Detail.StartsWith(SlotDecisionPrefix + "cleared ", StringComparison.Ordinal)).ToList();
        // A cleared event follows each decision it clears, so a decision is in force while decisions outnumber clears.
        if (decided.Count > events.Count - decided.Count)
        {
            var last = decided[^1];
            var slot = last.Detail.StartsWith(SlotDecisionPrefix + "slot ", StringComparison.Ordinal);
            var reasonAt = last.Detail.LastIndexOf(" reason=", StringComparison.Ordinal);
            var reason = reasonAt < 0 ? "" : last.Detail[(reasonAt + " reason=".Length)..];
            return new WorkspaceSlotDecision(slot, reason, true, last.At);
        }

        var decision = (direct ? new WorkspaceSlotDecision(true, "direct") : DecideSlot(task, runner)) with { Recorded = true, At = at };
        persistence.AddEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.WorkspaceSlotDecision,
            Detail = $"{SlotDecisionPrefix}{(decision.Slot ? "slot" : "legacy")} {preparation} reason={decision.Reason}",
            At = at,
        });
        await work.SaveAsync(ct);
        return decision;
    }

    /// <summary>
    /// CARD-0824 S1c (T-D-4). After a definitive runner refusal (an Error frame, which never leaves a Leased record),
    /// clears the preparation's recorded decision so its next send decides again. A transport failure, a timeout or a
    /// malformed reply keeps it: the runner may have leased. Not saved here; the caller saves with its failure event.
    /// </summary>
    public static void RecordSlotDecisionCleared(
        IRemoteWorkspaceStore store, Guid taskId, MirrorBindingExpectation expectation, WorkspaceSlotDecision decision, string refusal, DateTime now)
    {
        // Ordered after the decision it clears even on a clock that has not moved since.
        var at = decision.At is { } decided && now <= decided ? decided.AddTicks(10) : now;
        store.AddEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = taskId,
            Type = AgentTaskEventType.WorkspaceSlotDecision,
            Detail = $"{SlotDecisionPrefix}cleared preparation={expectation.PreparationId:D} refusal={refusal}",
            At = at,
        });
    }

    private static bool AdvertisesSlots(RunnerDescriptor? runner) => AdvertisesSlots(runner?.Capabilities);

    private static bool AdvertisesSlots(RunnerCapabilitiesDto? capabilities) =>
        capabilities?.Features?.Contains(RunnerCapabilityFeatures.WorkspaceSlotV1, StringComparer.Ordinal) == true;

    /// <summary>
    /// Asks the runner for a mirror of the pushed branch. When <paramref name="expectation"/> is
    /// set, the request carries that stored preparation and the caller keeps the returned binding.
    /// <paramref name="decision"/> is the preparation's slot decision from <see cref="ResolveSlotDecisionAsync"/>.
    /// </summary>
    public async Task<RemoteWorkspaceMirrorResult> MirrorAsync(
        AgentTask task, string sha, string repository, MirrorBindingExpectation? expectation,
        WorkspaceSlotDecision decision, CancellationToken ct)
    {
        var branch = task.WorktreeBranch!;
        var sentSha = sha;
        var sentRepository = repository;
        PhoneHomeWorkspaceMirrorBinding? binding = null;
        if (expectation is not null)
        {
            sentSha = expectation.CreationBaselineSha;
            sentRepository = expectation.RepositoryIdentity;
            if (expectation.SourceFullRef.StartsWith("refs/heads/", StringComparison.Ordinal))
                branch = expectation.SourceFullRef["refs/heads/".Length..];
            binding = new PhoneHomeWorkspaceMirrorBinding(
                expectation.TaskId,
                expectation.Attempt,
                expectation.PreparationId,
                expectation.RunnerId,
                expectation.RunnerStoreId,
                expectation.SourceFullRef);
        }

        if (!DelegateBranchName.TryParse(branch, out var selected) || selected.ShortId != task.Id.ToString("N")[..8])
            throw new ConflictException("delegate_branch_identity_mismatch");
        if (WindowsSlotCheckout.IsDirectPending(task))
            return await LeaseDirectSlotAsync(task, new(branch, sentSha, MirrorName(task.Id), sentRepository, binding), expectation, ct);
        var client = Remote(task.RunnerId);
        if (selected.CardNumber is not null)
        {
            var recipient = await client.GetCapabilitiesAsync(ct);
            if (recipient?.Features?.Contains(RunnerCapabilityFeatures.WorkspaceCardBranchV1, StringComparer.Ordinal) != true)
                throw new ConflictException("runner_card_branch_unsupported");
        }
        var request = new PhoneHomeWorkspaceMirrorRequest(branch, sentSha, MirrorName(task.Id), sentRepository, binding);
        // CARD-0824 S1/S1c: a slot lease needs both halves on (this server's flag and the runner's
        // workspaceSlotV1), a committed preparation and an admitted role, all folded into the preparation's
        // decision; otherwise the request stays the exact legacy shape (no slot, no cold).
        if (decision.Slot && binding is not null)
            request = request with { Slot = true, Cold = task.WorkspaceColdReset };
        var response = await client.MirrorWorkspaceAsync(request, ct);
        return new RemoteWorkspaceMirrorResult(response.Path, response.Binding, expectation, response.SlotId, response.Generation);
    }

    /// <summary>
    /// CARD-2140 S2. Leases a desktop slot from the direct runner for a committed preparation. The direct engine
    /// parses both branch forms, so no card-branch capability is asked. A slot inside the task's repository or
    /// working directory (the production checkout) is refused before it can be recorded or launched in.
    /// </summary>
    private async Task<RemoteWorkspaceMirrorResult> LeaseDirectSlotAsync(AgentTask task, PhoneHomeWorkspaceMirrorRequest request,
        MirrorBindingExpectation? expectation, CancellationToken ct)
    {
        if (_directSlots is null || expectation is null || request.Binding is null)
            throw new ConflictException("The direct runner has no slot store for this preparation.", "direct_slot_store_unavailable");
        var response = await _directSlots.LeaseWorkspaceSlotAsync(request with { Slot = true, Cold = task.WorkspaceColdReset }, ct);
        if (WorkspacePath.IsWithinRoot(response.Path, task.RepoPath ?? "")
            || WorkspacePath.IsWithinRoot(response.Path, task.WorkingDirectory ?? ""))
            throw new ConflictException("The direct runner returned a slot inside the task's checkout.", "direct_slot_path_in_checkout");
        return new RemoteWorkspaceMirrorResult(response.Path, response.Binding, expectation, response.SlotId, response.Generation);
    }

    /// <summary>
    /// CARD-2140 S3a. A direct slot is released only to the store its binding recorded; a changed direct store is sent
    /// nothing. The runner's CARD-2689 preservation check decides whether the slot is reset, deferred or quarantined.
    /// S3b-1 (b): the canonical task branch is moved to the pushed origin tip first, and nothing is sent unless it names
    /// that tip. (d): <paramref name="claim"/>, when given, then records the release request; a refused claim sends nothing.
    /// </summary>
    private async Task<PhoneHomeWorkspaceSlotReleaseResponse> ReleaseDirectSlotAsync(
        AgentTask task, string? expectedRunnerStoreId, bool taskSettled, Func<CancellationToken, Task<bool>>? claim,
        CancellationToken ct)
    {
        if (!Guid.TryParse(expectedRunnerStoreId, out var store) || store == Guid.Empty || await DirectStoreAsync(ct) != store)
            throw new ConflictException("The workspace slot's runner store changed.", "workspace_slot_release_store_changed");
        if (await AdvanceDirectSlotBranchAsync(task, ct) is { } refused)
            throw new ConflictException($"The canonical branch of task {task.Id} was not moved to its pushed tip ({refused}).",
                BranchNotAdvancedCode, new Dictionary<string, object?> { ["reason"] = refused });
        if (claim is not null && !await claim(ct))
            throw new ConflictException("The task changed before its slot release was claimed.", "workspace_slot_release_changed");
        return await _directSlots!.ReleaseWorkspaceSlotAsync(new(store, new(task.RemoteWorkspaceSlotId!,
            task.RemoteWorkspaceSlotGeneration ?? 0, task.Id, taskSettled)), ct);
    }

    /// <summary>
    /// CARD-2140 S3b-1 (b). A direct slot is a separate clone, so its pushed work reaches the canonical repository only
    /// through origin. Under the repository lease, fetch the task branch's origin tip into the task's settlement pin and
    /// compare-and-swap the canonical branch to it when the branch is its ancestor. Null when the branch names the tip;
    /// otherwise the reason nothing moved (the branch is never rewound or forced).
    /// </summary>
    internal const string BranchNotAdvancedCode = "direct_slot_branch_not_advanced";

    internal async Task<string?> AdvanceDirectSlotBranchAsync(AgentTask task, CancellationToken ct)
    {
        if (_leases is null || string.IsNullOrWhiteSpace(task.RepoPath) || OwnedBranch(task) is not { } branch)
            return "dependency_or_branch_unavailable";
        var repo = task.RepoPath;
        var full = "refs/heads/" + branch;
        var pin = SettlementPin(task.Id);
        await using var lease = await _leases.TryAcquireAsync(repo,
            new RepositoryLeaseOwnerTag(task.Id, RepositoryLeasePurposes.WorktreeSettlement), ct);
        if (lease is null)
            return RemoteSettlementSyncReasons.LeaseBusy;
        var fetch = await _git.RunAsync(repo, ["fetch", "--no-tags", "--no-write-fetch-head", "origin", "+" + full + ":" + pin], ct);
        // Review 84f428f4 D-1: a deleted origin branch (ls-remote exit 2) is told apart from an unreachable origin.
        if (!fetch.Succeeded)
            return (await _git.RunAsync(repo, ["ls-remote", "--exit-code", "--heads", "origin", full], ct)).ExitCode == 2
                ? RemoteSettlementSyncReasons.BranchNotPushed : RemoteSettlementSyncReasons.FetchUnavailable;
        var tip = (await _git.RunAsync(repo, ["rev-parse", "--verify", pin + "^{commit}"], ct)).Output.Trim();
        var local = (await _git.RunAsync(repo, ["rev-parse", "--verify", full + "^{commit}"], ct)).Output.Trim();
        if (!GitObjectId.IsFull(tip) || !GitObjectId.IsFull(local))
            return RemoteSettlementSyncReasons.InspectionUnavailable;
        if (string.Equals(tip, local, StringComparison.Ordinal))
            return null;
        var descends = await _git.RunAsync(repo, ["merge-base", "--is-ancestor", local, tip], ct);
        if (descends.ExitCode != 0)
            return descends.ExitCode == 1 ? RemoteSettlementSyncReasons.Diverged : RemoteSettlementSyncReasons.InspectionUnavailable;
        var swapped = await _git.RunAsync(repo, ["update-ref", full, tip, local], ct);
        return swapped.Succeeded ? null : RemoteSettlementSyncReasons.ChangedDuringValidation;
    }

    private async Task<Guid?> DirectStoreAsync(CancellationToken ct)
    {
        var capabilities = _directSlots is null ? null : await _directSlots.GetCapabilitiesAsync(ct);
        return capabilities?.WorkspaceStoreId is { } store && store != Guid.Empty && AdvertisesSlots(capabilities) ? store : null;
    }

    /// <summary>Capture the client before checking the store so reconnect cannot redirect this command to a new store.</summary>
    public Task<PhoneHomeWorkspaceSlotReleaseResponse> ReleaseSlotAsync(
        AgentTask task, string? expectedRunnerStoreId, CancellationToken ct, bool taskSettled = false,
        Func<CancellationToken, Task<bool>>? claim = null)
    {
        if (WindowsSlotCheckout.IsDirectSlot(task))
            return ReleaseDirectSlotAsync(task, expectedRunnerStoreId, taskSettled, claim, ct);
        var client = Remote(task.RunnerId);
        if (expectedRunnerStoreId is not null && (!Guid.TryParse(expectedRunnerStoreId, out var store)
            || store == Guid.Empty || _runners.GetLiveStoreId(task.RunnerId) != store))
            throw new ConflictException("The workspace slot's runner store changed.", "workspace_slot_release_store_changed");
        return client.ReleaseWorkspaceSlotAsync(new(task.RemoteWorkspaceSlotId!, task.RemoteWorkspaceSlotGeneration ?? 0,
            task.Id, taskSettled), ct);
    }


    /// <summary>
    /// The returned binding matches the committed preparation. This does not look at the desktop filesystem.
    /// </summary>
    public static bool ReturnedBindingMatches(
        MirrorBindingExpectation expectation, string path, CompletedCardWorkspaceBinding returned)
    {
        if (returned.TaskId == Guid.Empty || returned.PreparationId == Guid.Empty || returned.BindingId == Guid.Empty)
            return false;
        if (returned.Attempt < 1)
            return false;
        if (string.IsNullOrWhiteSpace(returned.RunnerId)
            || string.IsNullOrWhiteSpace(returned.RunnerStoreId)
            || string.IsNullOrWhiteSpace(returned.RepositoryIdentity)
            || string.IsNullOrWhiteSpace(returned.SourceFullRef)
            || string.IsNullOrWhiteSpace(returned.CreationBaselineSha)
            || string.IsNullOrWhiteSpace(returned.WorktreePath)
            || string.IsNullOrWhiteSpace(returned.CommonDirectory)
            || string.IsNullOrWhiteSpace(returned.GitDirectory))
            return false;
        if (!string.Equals(returned.WorktreePath, path, StringComparison.Ordinal))
            return false;
        return returned.TaskId == expectation.TaskId
            && returned.Attempt == expectation.Attempt
            && returned.PreparationId == expectation.PreparationId
            && string.Equals(returned.RunnerId, expectation.RunnerId, StringComparison.Ordinal)
            && string.Equals(returned.RunnerStoreId, expectation.RunnerStoreId, StringComparison.Ordinal)
            && string.Equals(returned.RepositoryIdentity, expectation.RepositoryIdentity, StringComparison.Ordinal)
            && string.Equals(returned.SourceFullRef, expectation.SourceFullRef, StringComparison.Ordinal)
            && string.Equals(returned.CreationBaselineSha, expectation.CreationBaselineSha, StringComparison.Ordinal);
    }

    /// <summary>
    /// Saves the returned binding, then projects the path only when the task is still on that
    /// runner and attempt. A historical binding is kept when the projection matches nothing.
    /// A repeated preparation with a different binding id or path is left unchanged.
    /// An existing row whose store is not the returned store is left unchanged.
    /// </summary>
    public static async Task<bool> CaptureMirrorBindingAsync(
        IRemoteWorkspaceStore store, IUnitOfWork work, RemoteWorkspaceReadiness readiness,
        CompletedCardWorkspaceBinding binding, CancellationToken ct,
        string? slotId = null, int? slotGeneration = null)
    {
        // Owns a transaction only when the caller has none, and joins the caller's otherwise, as before.
        await using var owned = await work.BeginAsync(ct);
        await store.LockTaskAsync(binding.TaskId, ct);
        var row = await store.FindBindingByPreparationAsync(binding.PreparationId, ct);
        if (row is null)
        {
            row = new TaskWorktreeMirrorBinding
            {
                Id = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
            };
            store.AddMirrorBinding(row);
        }
        else if (!string.Equals(row.RunnerStoreId, binding.RunnerStoreId, StringComparison.Ordinal))
        {
            return false;
        }
        else if (row.BindingId != Guid.Empty)
        {
            if (row.BindingId != binding.BindingId)
                return false;
            if (!string.Equals(row.WorktreePath, binding.WorktreePath, StringComparison.Ordinal))
                return false;
            if (row.TaskId != binding.TaskId
                || row.Attempt != binding.Attempt
                || !string.Equals(row.RunnerId, binding.RunnerId, StringComparison.Ordinal)
                || !string.Equals(row.RunnerStoreId, binding.RunnerStoreId, StringComparison.Ordinal)
                || !string.Equals(row.RepositoryIdentity, binding.RepositoryIdentity, StringComparison.Ordinal)
                || !string.Equals(row.CommonDirectory, binding.CommonDirectory, StringComparison.Ordinal)
                || !string.Equals(row.GitDirectory, binding.GitDirectory, StringComparison.Ordinal)
                || !string.Equals(row.SourceFullRef, binding.SourceFullRef, StringComparison.Ordinal)
                || !string.Equals(row.CreationBaselineSha, binding.CreationBaselineSha, StringComparison.Ordinal))
                return false;
        }

        ApplyBinding(row, binding);
        await work.SaveAsync(ct);
        await readiness.RecordPathAsync(binding.TaskId, binding.Attempt,
            binding.RunnerId, binding.WorktreePath, ct, slotId, slotGeneration, binding.PreparationId);
        if (owned.Owned) await owned.CommitAsync(ct);
        return true;
    }

    private static MirrorBindingExpectation ExpectationFrom(TaskWorktreeMirrorBinding row) => new(
        row.TaskId,
        row.Attempt,
        row.PreparationId,
        row.RunnerId,
        row.RunnerStoreId,
        row.RepositoryIdentity,
        row.SourceFullRef,
        row.CreationBaselineSha);

    private static void ApplyBinding(TaskWorktreeMirrorBinding row, CompletedCardWorkspaceBinding binding)
    {
        row.TaskId = binding.TaskId;
        row.Attempt = binding.Attempt;
        row.PreparationId = binding.PreparationId;
        row.RunnerId = binding.RunnerId;
        row.RunnerStoreId = binding.RunnerStoreId;
        row.BindingId = binding.BindingId;
        row.RepositoryIdentity = binding.RepositoryIdentity;
        row.CommonDirectory = binding.CommonDirectory;
        row.GitDirectory = binding.GitDirectory;
        row.WorktreePath = binding.WorktreePath;
        row.SourceFullRef = binding.SourceFullRef;
        row.CreationBaselineSha = binding.CreationBaselineSha;
    }

    public async Task<bool> SupportsRepositoryMirrorsAsync(string? runnerId, CancellationToken ct)
    {
        var descriptor = await _runners.DescribeAsync(runnerId, ct);
        return descriptor?.Capabilities?.Features?.Contains(RunnerCapabilityFeatures.WorkspaceRepositoryV1) == true;
    }

    /// <summary>
    /// CARD-0657 D-2. An ordinary runner-bound Worktree task. RunnerId and the task coordinates
    /// decide this, never whether a mirror path happens to be recorded.
    /// </summary>
    public static bool IsEligible(AgentTask task) =>
        task.Workspace == WorkspaceMode.Worktree
        && !string.IsNullOrWhiteSpace(task.RunnerId)
        && task.Role != AgentTaskRole.Mutation
        && task.SourceLandingOperationId is null;

    internal static bool BindsCheckpointWorktree(AgentTask task) =>
        IsEligible(task) && task.Kind == AgentTaskKind.Worker && task.RepairSourceTaskId is null
        && task.Role is AgentTaskRole.Review or AgentTaskRole.Code or AgentTaskRole.Debug or AgentTaskRole.Test or AgentTaskRole.Custom
        && !RunnerRequestIntent.IsDesktopAlias(task.RunnerId!)
        && task.RequiredPlatform != RequiredPlatform.Windows && task.ObservedPlatform != RunnerPlatformWire.Windows
        && task.RemoteWorktreePath?.StartsWith('/') == true;

    public static string OwnedBranch(Guid taskId) => DelegateBranchName.Legacy(taskId);

    public static string? OwnedBranch(AgentTask task) =>
        DelegateBranchName.TryParse(task.WorktreeBranch, out var parsed)
        && parsed.ShortId == task.Id.ToString("N")[..8] ? parsed.Branch : null;

    /// <summary>
    /// CARD-0657 D-1..D-3. Settlement sync: confirm the canonical desktop worktree at the commit the
    /// session pushed to the task's OWN branch. The exact ref is observed and pinned once, the
    /// checkout's identity is revalidated under the repository lease, and the only mutation is a
    /// fast-forward to that full object id. A refusal leaves the checkout exactly as found; an
    /// unreadable answer is Unavailable, never a guessed success.
    /// </summary>
    public Task<RemoteSettlementSyncResult> SyncAsync(
        AgentTask task, CancellationToken ct, IReadOnlyCollection<string>? reportedTips = null) =>
        SyncCoreAsync(task, reportedTips, reviewEvidenceRepair: false, ct);

    /// <summary>
    /// Recover already-published park debt. Never publish the mirror or follow a new remote
    /// tip. A busy lease returns immediately; the durable park worker owns retry pacing.
    /// The desktop endpoint is its dispatch baseline, not the runner's push fingerprint.
    /// </summary>
    public Task<RemoteSettlementSyncResult> SyncParkedAsync(AgentTask task, AgentTaskPark park, CancellationToken ct)
    {
        var baseline = TaskProgressJson.TryReadBaseline(task.ProgressBaselineJson)?.Primary;
        if (park.TaskId != task.Id || park.Attempt != task.Attempt
            || park.Workspace != WorkspaceMode.Worktree || !IsEligible(task)
            || park.WorktreePath != task.WorktreePath || park.RemoteWorktreePath != task.RemoteWorktreePath
            || park.RunnerId != task.RunnerId || park.PublicationReceiptId is null
            || !GitObjectId.IsFull(park.SyncSourceSha) || park.SyncSourceSha != park.SourceSha
            || park.SyncSourceSha != park.VerifiedRemoteSha || baseline is null
            || park.BaselineSha != baseline.LocalSha || park.FullRef != baseline.FullRef)
            return Task.FromResult(Outcome(RemoteSettlementSyncState.Refused, "park_sync_source_changed"));
        return SyncCoreAsync(task, [park.SyncSourceSha!], reviewEvidenceRepair: false, ct, singleAttempt: true);
    }

    /// <summary>
    /// CARD-1082 D-5. Advance the settled checkout/ref only to the debt's recorded source.
    /// A mismatched episode refuses <c>settlement_sync_source_changed</c> and touches no Git.
    /// </summary>
    public Task<RemoteSettlementSyncResult> SyncSettledAsync(
        AgentTask task, AgentTaskSyncDebt debt, CancellationToken ct,
        Func<CancellationToken, Task<bool>>? beginAttempt = null)
    {
        if (!SettlementSyncWorkspaceSnapshot.MatchesSource(task, debt))
            return Task.FromResult(Outcome(RemoteSettlementSyncState.Refused,
                RemoteSettlementSyncReasons.SettlementSyncSourceChanged));
        return SyncCoreAsync(task, [debt.SourceSha!], reviewEvidenceRepair: false, ct, singleAttempt: true, beginAttempt);
    }

    public Task<RemoteSettlementSyncResult> SyncForReviewEvidenceAsync(
        AgentTask task, IReadOnlyCollection<string>? reportedTips, CancellationToken ct) =>
        SyncCoreAsync(task, reportedTips, reviewEvidenceRepair: true, ct);

    /// <summary>
    /// CARD-1479. The fairness waiter <see cref="WhileLeaseBusyAsync"/> registers outlives this
    /// attempt only while the attempt is still waiting for the lease
    /// (<c>runner_sync_lease_waiting</c>). Every other exit drops it: the early eligibility
    /// refusals above the lease, success, refusal, the spent budget, a timeout, an exception and
    /// the caller's own cancellation, so no land ever yields to a sync that is not coming back.
    /// The durable <paramref name="singleAttempt"/> recovery never registers and is left alone.
    /// </summary>
    private async Task<RemoteSettlementSyncResult> SyncCoreAsync(
        AgentTask task, IReadOnlyCollection<string>? reportedTips, bool reviewEvidenceRepair, CancellationToken ct,
        bool singleAttempt = false, Func<CancellationToken, Task<bool>>? beginAttempt = null)
    {
        if (singleAttempt || _leaseWaiters is null)
            return WithWorkspace(task, await SyncEligibleAsync(task, reportedTips, reviewEvidenceRepair, ct, singleAttempt, beginAttempt));
        var waiting = false;
        try
        {
            var result = await SyncEligibleAsync(task, reportedTips, reviewEvidenceRepair, ct, singleAttempt);
            waiting = result.Reason == RemoteSettlementSyncReasons.LeaseWaiting;
            return WithWorkspace(task, result);
        }
        finally
        {
            if (!waiting)
                _leaseWaiters.Clear(task.Id);
        }
    }

    private async Task<RemoteSettlementSyncResult> SyncEligibleAsync(
        AgentTask task, IReadOnlyCollection<string>? reportedTips, bool reviewEvidenceRepair, CancellationToken ct,
        bool singleAttempt, Func<CancellationToken, Task<bool>>? beginAttempt = null)
    {
        if (!IsEligible(task))
            return RemoteSettlementSyncResult.NotApplicable;

        var branch = OwnedBranch(task);
        var fullRef = "refs/heads/" + branch;
        if (branch is null)
            return Outcome(RemoteSettlementSyncState.Refused, RemoteSettlementSyncReasons.BranchMismatch, fullRef);
        if (_progressGit is null || _leases is null)
            return Outcome(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.DependencyUnavailable, fullRef);

        var snapshot = TaskProgressJson.TryReadBaseline(task.ProgressBaselineJson);
        var baseline = snapshot?.Primary;
        if (baseline is null || !GitObjectId.IsFull(baseline.LocalSha)
            || baseline.Remote.EndpointFingerprint is not { Length: > 0 })
            return Outcome(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.BaselineUnavailable, fullRef);
        if (!string.Equals(baseline.FullRef, fullRef, StringComparison.Ordinal))
            return Outcome(RemoteSettlementSyncState.Refused, RemoteSettlementSyncReasons.BranchMismatch, fullRef);
        if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
        {
            if (snapshot!.SchemaVersion != 2 || baseline.DesktopWorkspaceKind != DesktopWorkspaceKind.RefOnly
                || baseline.TaskRefWorkspaceBindingId is null
                || baseline.TaskRefWorkspaceBindingId != task.TaskRefWorkspaceBindingId)
                return Outcome(RemoteSettlementSyncState.Refused, "ref_only_baseline_invalid", fullRef);
            if (_refWorkspaces is null)
                return Outcome(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.DependencyUnavailable, fullRef);
        }
        else if (task.DesktopWorkspaceKind != DesktopWorkspaceKind.Checkout || task.TaskRefWorkspaceBindingId is not null)
            return Outcome(RemoteSettlementSyncState.Refused, "desktop_workspace_binding_contradictory", fullRef);
        else if ((baseline.OwnerTaskId is Guid owner && owner != task.Id)
            || string.IsNullOrWhiteSpace(task.WorktreePath)
            || string.IsNullOrWhiteSpace(baseline.RegisteredCheckout)
            || !PathsEqual(task.WorktreePath, baseline.RegisteredCheckout))
            return Outcome(RemoteSettlementSyncState.Refused, RemoteSettlementSyncReasons.IdentityMismatch, fullRef);

        ct.ThrowIfCancellationRequested();
        var now = Clock.GetUtcNow();
        DateTimeOffset? waitStartedAt = singleAttempt ? null : LeaseWaits.Start(task.Id, task.Attempt, now);
        using var budget = new CancellationTokenSource(SyncBudget, Clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        RemoteSettlementSyncResult result;
        try
        {
            result = await SyncAdmittedAsync(task, baseline, fullRef, reportedTips, reviewEvidenceRepair, waitStartedAt,
                deadline.Token, ct, beginAttempt);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            result = Outcome(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.Timeout, fullRef, baseline.LocalSha);
        }
        catch (TimeoutException)
        {
            result = Outcome(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.Timeout, fullRef, baseline.LocalSha);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Settlement sync for task {Task} could not inspect its checkout ({Type})",
                task.Id, ex.GetType().Name);
            result = Outcome(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.InspectionUnavailable,
                fullRef, baseline.LocalSha);
        }

        // A pre-sync admission deferral keeps the lease window started by an earlier sweep.
        // The caller's own cancellation also leaves the wait running for a later sweep.
        if (!singleAttempt && !SettlementSyncDebtPolicy.IsWaiting(result))
            LeaseWaits.End(task.Id, task.Attempt);
        return result;
    }

    /// <summary>
    /// CARD-0657 D-3 step 1. The whole sync runs as an admitted workspace consumer, so retirement
    /// cannot claim the checkout between the checks and the fast-forward. The consumer is released
    /// however the sync ends, including on timeout or cancellation. <paramref name="ct"/> is the
    /// budget-linked token; <paramref name="caller"/> is the caller's own.
    /// </summary>
    private async Task<RemoteSettlementSyncResult> SyncAdmittedAsync(
        AgentTask task, ProgressSourceBaseline baseline, string fullRef, IReadOnlyCollection<string>? reportedTips,
        bool reviewEvidenceRepair, DateTimeOffset? waitStartedAt, CancellationToken ct, CancellationToken caller,
        Func<CancellationToken, Task<bool>>? beginAttempt)
    {
        async Task<RemoteSettlementSyncResult> SyncAsync()
        {
            if (beginAttempt is not null && !await beginAttempt(ct))
                return Outcome(RemoteSettlementSyncState.Refused,
                    RemoteSettlementSyncReasons.SettlementSyncEpisodeChanged, fullRef, baseline.LocalSha);
            return await SyncOwnedCheckoutAsync(task, baseline, fullRef, reportedTips, reviewEvidenceRepair,
                waitStartedAt ?? Clock.GetUtcNow(), ct, caller, singleAttempt: waitStartedAt is null);
        }

        if (_reservations is null)
            return await SyncAsync();

        // Durable sync debt owns its own retry policy. Ordinary settlement keeps one deadline
        // across sweeps and spends only its remaining time waiting to enter the workspace.
        TimeSpan Remaining() => waitStartedAt is { } start ? SyncBudget - (Clock.GetUtcNow() - start) : SyncBudget;
        var remaining = Remaining();
        // A sweep can begin after the deadline. Check the lock without waiting so a free
        // workspace still reaches Git and a held lock produces the typed refusal immediately.
        var admissionWait = remaining <= TimeSpan.Zero
            ? WorkspaceAdmissionWaitPolicy.Immediate : WorkspaceAdmissionWaitPolicy.Background;
        using var admissionBudget = waitStartedAt is not null && remaining > TimeSpan.Zero
            ? new CancellationTokenSource(remaining, Clock) : null;
        using var admissionDeadline = admissionBudget is null ? null
            : CancellationTokenSource.CreateLinkedTokenSource(ct, admissionBudget.Token);
        var admissionToken = admissionDeadline?.Token ?? ct;
        WorkspaceReservationCommitResult admitted;
        try
        {
            admitted = await _reservations.TryAdmitConsumerAsync(new WorkspaceReservationCommand(
                WorkspaceReservationKey.ForTask(task.WorktreePath, task.WorkingDirectory, task.WorktreeBranch, task.RepoPath),
                WorkspaceReservationKind.Launch, task.Id), admissionToken, admissionWait);
        }
        catch (Exception ex) when (ex is WorkspaceAdmissionBusyException or TimeoutException or NpgsqlException { InnerException: TimeoutException }
            or PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled }
            || ex is OperationCanceledException && admissionToken.IsCancellationRequested)
        {
            caller.ThrowIfCancellationRequested();
            if (Remaining() > TimeSpan.Zero)
                return AdmissionBusy(false);

            // Only an ordinary correlated report can use the owned ref alone. Review repair
            // needs the mirror inspection performed inside admission.
            var expired = AdmissionBusy(true);
            var result = reportedTips is not null || reviewEvidenceRepair
                ? expired
                : await ObserveAfterAdmissionExpiryAsync(task, baseline, fullRef, expired, caller);
            return result with { AdmissionExpired = true };
        }
        if (!admitted.Accepted)
            return Outcome(RemoteSettlementSyncState.Refused, RemoteSettlementSyncReasons.RetirementReserved,
                fullRef, baseline.LocalSha);
        try
        {
            return await SyncAsync();
        }
        finally
        {
            if (admitted.Snapshot is { } consumer)
            {
                try
                {
                    await _reservations.ReleaseConsumerAsync(consumer.Id, consumer.Generation, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Settlement sync for task {Task} could not release its workspace consumer ({Type})",
                        task.Id, ex.GetType().Name);
                }
            }
        }

        RemoteSettlementSyncResult AdmissionBusy(bool expired) =>
            Outcome(expired ? RemoteSettlementSyncState.Refused : RemoteSettlementSyncState.Unavailable,
                WorkspaceAdmissionBusyException.ProblemCode, fullRef, baseline.LocalSha);
    }

    /// <summary>
    /// CARD-1082 D-3 ancestry read, shared by the pre-lease check and the admission-expiry
    /// observation. Null when <paramref name="s"/> descends from <paramref name="b"/>; otherwise the
    /// refusal (Rewound or Diverged), or Unavailable InspectionUnavailable when a read failed.
    /// </summary>
    private async Task<(RemoteSettlementSyncState State, string Reason)?> NonDescendingTipAsync(
        string repo, string b, string s, CancellationToken ct)
    {
        var descends = await _progressGit!.IsAncestorAsync(repo, b, s, ct);
        if (descends == true)
            return null;
        if (descends is null)
            return (RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.InspectionUnavailable);
        var rewound = await _progressGit.IsAncestorAsync(repo, s, b, ct);
        if (rewound is null)
            return (RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.InspectionUnavailable);
        return (RemoteSettlementSyncState.Refused,
            rewound == true ? RemoteSettlementSyncReasons.Rewound : RemoteSettlementSyncReasons.Diverged);
    }

    /// <summary>Upper bound for the single owned-ref read after workspace admission expired (CARD-2397 D-4).</summary>
    internal static readonly TimeSpan AdmissionExpiryObservationBound = TimeSpan.FromSeconds(30);

    /// <summary>
    /// CARD-2397 Fix 1. Workspace admission stayed busy past the sync budget. One read of the owned
    /// ref on origin (and, when its objects are absent, the observation's own fetch under the
    /// repository lease) tells settlement whether real pushed progress exists. It never reads or
    /// writes the desktop checkout, never publishes the runner mirror and never takes admission.
    /// A full tip other than the baseline that descends (or is not fetched yet) enriches the
    /// expired result so the debt policy can classify it Pending; a non-descending tip refuses
    /// Rewound/Diverged; anything else (missing, at the baseline, unreadable) returns the expired
    /// result unchanged, which still blocks (D-3). The read has its own bound on <see cref="Clock"/>,
    /// linked to the caller, because the budget token is already spent (D-4).
    /// </summary>
    private async Task<RemoteSettlementSyncResult> ObserveAfterAdmissionExpiryAsync(
        AgentTask task, ProgressSourceBaseline baseline, string fullRef, RemoteSettlementSyncResult expired,
        CancellationToken caller)
    {
        var repo = baseline.CanonicalRepository;
        var b = baseline.LocalSha;
        var fingerprint = baseline.Remote.EndpointFingerprint!;
        using var bound = new CancellationTokenSource(
            SyncBudget < AdmissionExpiryObservationBound ? SyncBudget : AdmissionExpiryObservationBound, Clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, bound.Token);
        var token = linked.Token;
        try
        {
            var observed = await _progressGit!.ObserveExactRefAsync(repo, fullRef, fingerprint, task.Id, token);
            var s = observed.Sha;
            if (!GitObjectId.IsFull(s) || string.Equals(s, b, StringComparison.Ordinal))
                return expired;
            var tipFingerprint = observed.EndpointFingerprint ?? fingerprint;
            // CARD-1802 shape: the tip was read but its objects are not fetched; the sweep fetches them.
            if (observed is { State: ProgressRemoteState.Unavailable, Reason: "repository_lease_busy" })
                return expired with { RemoteSha = s, EndpointFingerprint = tipFingerprint, SourceDescends = null };
            if (observed.State != ProgressRemoteState.Present)
                return expired;
            var nonDescending = await NonDescendingTipAsync(repo, b, s!, token);
            if (nonDescending is null)
                return expired with
                {
                    RemoteSha = s, ObservationRef = observed.ObservationRef,
                    EndpointFingerprint = tipFingerprint, SourceDescends = true,
                };
            return nonDescending.Value.State == RemoteSettlementSyncState.Refused
                ? Outcome(RemoteSettlementSyncState.Refused, nonDescending.Value.Reason, fullRef, b, s,
                    observationRef: observed.ObservationRef, fingerprint: tipFingerprint)
                : expired;
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Settlement sync for task {Task} could not observe its owned ref after admission expired ({Type})",
                task.Id, ex.GetType().Name);
            return expired;
        }
    }

    private async Task<RemoteSettlementSyncResult> SyncOwnedCheckoutAsync(
        AgentTask task, ProgressSourceBaseline baseline, string fullRef, IReadOnlyCollection<string>? reportedTips,
        bool reviewEvidenceRepair, DateTimeOffset waitStartedAt, CancellationToken ct, CancellationToken caller, bool singleAttempt)
    {
        var repo = baseline.CanonicalRepository;
        var b = baseline.LocalSha;
        var fingerprint = baseline.Remote.EndpointFingerprint!;

        var before = await ValidateDesktopAsync(task, baseline, fullRef, null, ct);
        if (before.Refusal is { } refused)
            return refused with { FullRef = fullRef, BaselineSha = b };
        var l0 = before.Head!;

        // Observe (and, if absent locally, fetch) the exact ref BEFORE taking the lease: the
        // observation takes its own lease for the fetch, and nested acquisition is not reentrant.
        var (observed, observeSpent) = await WhileLeaseBusyAsync(
            task.Id, baseline.CanonicalCommonDirectory,
            () => _progressGit!.ObserveExactRefAsync(repo, fullRef, fingerprint, task.Id, ct),
            o => o.State == ProgressRemoteState.Unavailable && o.Reason == "repository_lease_busy",
            waitStartedAt, ct, caller, singleAttempt);

        PhoneHomeWorkspacePublishResponse? mirror = null;
        string? mirrorInspection = null;
        // Recovery is pinned to an already reported tip. Ordinary settlement also needs
        // the mirror when the first slice reached origin but a later slice did not.
        if (reportedTips is null
            && (observed.State is ProgressRemoteState.Missing or ProgressRemoteState.Present
                || observeSpent && observed.Reason == "repository_lease_busy" && observed.Sha != b && GitObjectId.IsFull(observed.Sha)))
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                mirror = await _mirrorPublisher.PublishAsync(task, b,
                    observed.State == ProgressRemoteState.Missing ? null : observed.Sha, ct);
                if (mirror is null)
                    mirrorInspection = RemoteSettlementSyncReasons.MirrorUnavailable;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (!observeSpent || caller.IsCancellationRequested) throw;
                // Origin advertised the tip before the fetch hit a busy lease. If the budget
                // expires before or during inspection, keep that tip for the sync sweep.
                mirrorInspection = RemoteSettlementSyncReasons.MirrorUnavailable;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Runner mirror publish for task {Task} was unavailable ({Type})",
                    task.Id, ex.GetType().Name);
                mirrorInspection = RemoteSettlementSyncReasons.MirrorUnavailable;
            }

            // Without a list we know only the ref relation. Keep the original gate where
            // we asked for a first push or a clean Review repair, even during a rollout.
            var requireRelation = observed.State == ProgressRemoteState.Missing || observed.Sha == b || reviewEvidenceRepair;
            var refusal = mirror switch
            {
                { UnpublishedCommits: null } => mirror.Relation switch
                {
                    "diverged" or "behind" when requireRelation => RemoteSettlementSyncReasons.MirrorDiverged,
                    "descends" when requireRelation && !mirror.Pushed => RemoteSettlementSyncReasons.MirrorPublishFailed,
                    _ => null,
                },
                { Refusal: "sequencer_active", UnpublishedCommits.Length: > 0 } when !reviewEvidenceRepair => RemoteSettlementSyncReasons.MirrorSequencer,
                { Refusal: "not_on_branch", UnpublishedCommits.Length: > 0 } when !reviewEvidenceRepair => RemoteSettlementSyncReasons.MirrorNotOnBranch,
                { Relation: "diverged" or "behind", UnpublishedCommits.Length: > 0 } => RemoteSettlementSyncReasons.MirrorDiverged,
                { Refusal: "push_rejected" } => RemoteSettlementSyncReasons.MirrorPublishFailed,
                { UnpublishedCommits.Length: > 0 } => RemoteSettlementSyncReasons.MirrorUnpublished,
                _ => null,
            };
            if (refusal is not null)
                return WithMirror(Outcome(refusal == RemoteSettlementSyncReasons.MirrorPublishFailed
                    ? RemoteSettlementSyncState.Unavailable : RemoteSettlementSyncState.Refused, refusal, fullRef, b, observed.Sha, l0));
            if (mirror?.Pushed == true)
            {
                var (afterPublish, spent) = await WhileLeaseBusyAsync(task.Id, baseline.CanonicalCommonDirectory,
                    () => _progressGit!.ObserveExactRefAsync(repo, fullRef, fingerprint, task.Id, ct),
                    o => o.State == ProgressRemoteState.Unavailable && o.Reason == "repository_lease_busy",
                    waitStartedAt, ct, caller, singleAttempt);
                // CARD-1082 D-3. The re-observation already read the tip. The same SHA continues
                // without a fetch; a different SHA is still a change during validation.
                var observationBusy = afterPublish.State == ProgressRemoteState.Unavailable
                    && afterPublish.Reason == "repository_lease_busy";
                if (observationBusy)
                {
                    if (!string.Equals(afterPublish.Sha, mirror.Tip, StringComparison.Ordinal))
                        return new(RemoteSettlementSyncState.Unavailable,
                            RemoteSettlementSyncReasons.ChangedDuringValidation,
                            fullRef, b, afterPublish.Sha, l0, MirrorSha: mirror.Tip,
                            MirrorRelation: mirror.Relation, MirrorDirty: mirror.Dirty, MirrorPushed: true);
                    observed = afterPublish;
                    observeSpent = spent;
                }
                else if (afterPublish.State != ProgressRemoteState.Present
                    || !string.Equals(afterPublish.Sha, mirror.Tip, StringComparison.Ordinal))
                {
                    return new(RemoteSettlementSyncState.Unavailable,
                        spent ? RemoteSettlementSyncReasons.LeaseBusy : RemoteSettlementSyncReasons.ChangedDuringValidation,
                        fullRef, b, afterPublish.Sha, l0, MirrorSha: mirror.Tip,
                        MirrorRelation: mirror.Relation, MirrorDirty: mirror.Dirty, MirrorPushed: true);
                }
                else
                    observed = afterPublish;
            }
        }

        RemoteSettlementSyncResult WithMirror(RemoteSettlementSyncResult result) => result with
        {
            MirrorSha = mirror?.Tip,
            MirrorRelation = mirror?.Relation,
            MirrorDirty = mirror?.Dirty,
            MirrorPushed = mirror?.Pushed == true,
            MirrorInspection = mirrorInspection ?? mirror?.Refusal,
            UnpublishedCommits = mirror?.UnpublishedCommits,
        };
        switch (observed.State)
        {
            case ProgressRemoteState.Missing:
                return WithMirror(Outcome(RemoteSettlementSyncState.NoPushedProgress, RemoteSettlementSyncReasons.BranchNotPushed,
                    fullRef, b, desktopBefore: l0, fingerprint: fingerprint));
            case ProgressRemoteState.NotConfigured:
                return Outcome(RemoteSettlementSyncState.Refused, RemoteSettlementSyncReasons.EndpointAmbiguous, fullRef, b);
            case ProgressRemoteState.Unavailable:
                return observed.Reason switch
                {
                    "source_remote_endpoint_changed" => Outcome(RemoteSettlementSyncState.Refused,
                        RemoteSettlementSyncReasons.EndpointChanged, fullRef, b),
                    "source_remote_endpoint_ambiguous" => Outcome(RemoteSettlementSyncState.Refused,
                        RemoteSettlementSyncReasons.EndpointAmbiguous, fullRef, b),
                    // CARD-1802 D-3. The debt row this may become needs the desktop baseline and the
                    // endpoint the sweep re-checks; SourceDescends stays null (no server-read ancestry).
                    "repository_lease_busy" => WithMirror(Outcome(RemoteSettlementSyncState.Unavailable,
                        LeaseReason(observeSpent), fullRef, b, observed.Sha, l0,
                        fingerprint: observed.EndpointFingerprint ?? fingerprint) with { SourceDescends = null }),
                    _ => Outcome(RemoteSettlementSyncState.Unavailable,
                        RemoteSettlementSyncReasons.FetchUnavailable, fullRef, b),
                };
        }

        var s = observed.Sha;
        if (!GitObjectId.IsFull(s))
            return Outcome(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.FetchUnavailable, fullRef, b);

        // Bind-refusal recovery correlated no prompt with the report: only a full commit id that
        // report names ties the tip to this task's work. Any other tip is left, untouched, for a
        // fresh completion report.
        if (reportedTips is not null && !reportedTips.Any(named => NamesCommit(named, s!)))
            return Outcome(RemoteSettlementSyncState.Refused, RemoteSettlementSyncReasons.TipNotReported,
                fullRef, b, s, l0, fingerprint: fingerprint);

        // CARD-1082 D-3. merge-base is a read. A rewritten tip refuses here, whatever the lease
        // state. The same check under the lease stays below.
        if (!string.Equals(s, b, StringComparison.Ordinal)
            && await NonDescendingTipAsync(repo, b, s!, ct) is { } nonDescending)
            return WithMirror(Outcome(nonDescending.State, nonDescending.Reason, fullRef, b, s, l0,
                observationRef: observed.ObservationRef, fingerprint: observed.EndpointFingerprint ?? fingerprint));

        if (SyncBoundaryAsync is not null) await SyncBoundaryAsync("before-lease", ct);
        var (acquired, acquireSpent) = await WhileLeaseBusyAsync(
            task.Id, baseline.CanonicalCommonDirectory,
            () => _leases!.TryAcquireAsync(
                repo, new RepositoryLeaseOwnerTag(task.Id, RepositoryLeasePurposes.WorktreeSettlement), ct),
            held => held is null,
            waitStartedAt, ct, caller, singleAttempt);
        await using var lease = acquired;
        if (lease is null)
            return WithMirror(Outcome(RemoteSettlementSyncState.Unavailable, LeaseReason(acquireSpent),
                fullRef, b, s, l0, observationRef: observed.ObservationRef,
                fingerprint: observed.EndpointFingerprint ?? fingerprint) with { SourceDescends = true });

        if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly
            && !_leases!.Owns(lease, baseline.CanonicalCommonDirectory))
            return Outcome(RemoteSettlementSyncState.Refused, "ref_only_repository_lease_required", fullRef, b, s);
        if (SyncBoundaryAsync is not null) await SyncBoundaryAsync("under-lease", ct);
        var under = await ValidateDesktopAsync(task, baseline, fullRef, before.Context, ct);
        if (under.Refusal is { } refusedUnder)
            return refusedUnder with { FullRef = fullRef, BaselineSha = b, RemoteSha = s };
        var l = under.Head!;
        if (!string.Equals(l, l0, StringComparison.Ordinal))
            return Outcome(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.ChangedDuringValidation, fullRef, b, s);

        // The task-owned pin always names S, whether or not the object was already local.
        if (observed.ObservationRef is { } observationRef)
        {
            var pinned = await _progressGit.RevParseCommitAsync(repo, observationRef, ct);
            if (!pinned.Succeeded || !string.Equals(pinned.Sha, s, StringComparison.Ordinal))
                return Outcome(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.ChangedDuringValidation, fullRef, b, s);
        }
        var pin = SettlementPin(task.Id);
        var update = await _git.RunAsync(repo, task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly
            ? ["update-ref", "--no-deref", pin, s] : ["update-ref", pin, s], ct);
        if (!update.Succeeded)
            return Outcome(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.InspectionUnavailable, fullRef, b, s);

        if (!string.Equals(s, b, StringComparison.Ordinal))
        {
            var descends = await _progressGit.IsAncestorAsync(repo, b, s, ct);
            if (descends is null)
                return Outcome(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.InspectionUnavailable, fullRef, b, s);
            if (descends == false)
            {
                var rewound = await _progressGit.IsAncestorAsync(repo, s, b, ct);
                if (rewound is null)
                    return Outcome(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.InspectionUnavailable, fullRef, b, s);
                return Outcome(RemoteSettlementSyncState.Refused,
                    rewound == true ? RemoteSettlementSyncReasons.Rewound : RemoteSettlementSyncReasons.Diverged,
                    fullRef, b, s, l, observationRef: pin, fingerprint: fingerprint);
            }
        }

        if (!string.Equals(l, s, StringComparison.Ordinal))
        {
            var behind = await _progressGit.IsAncestorAsync(repo, l, s, ct);
            if (behind is null)
                return Outcome(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.InspectionUnavailable, fullRef, b, s);
            if (behind == false)
            {
                // `merge --ff-only` alone would accept an already-ahead desktop and report its tip.
                var ahead = await _progressGit.IsAncestorAsync(repo, s, l, ct);
                if (ahead is null)
                    return Outcome(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.InspectionUnavailable, fullRef, b, s);
                return Outcome(RemoteSettlementSyncState.Refused,
                    ahead == true ? RemoteSettlementSyncReasons.LocalAhead : RemoteSettlementSyncReasons.Diverged,
                    fullRef, b, s, l, observationRef: pin, fingerprint: fingerprint);
            }

            if (under.Context is { } context)
            {
                if (!await _refWorkspaces!.AdvanceAsync(context, lease, l, s, ct))
                    return Outcome(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.ChangedDuringValidation, fullRef, b, s, l);
            }
            else
            {
                var merge = await _git.RunAsync(task.WorktreePath!, ["-c", "merge.autoStash=false", "merge", "--ff-only", s], ct);
                if (!merge.Succeeded)
                    return Outcome(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.MergeFailed, fullRef, b, s, l);
            }
        }

        // Postconditions: the same registered checkout, on the same branch, clean, at exactly S.
        ValidatedCheckout after;
        try
        {
            after = await ValidateDesktopAsync(task, baseline, fullRef, before.Context, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not TimeoutException)
        {
            after = new(Outcome(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.PostconditionUnavailable), null);
        }
        if (after.Refusal is not null || !string.Equals(after.Head, s, StringComparison.Ordinal))
            return Outcome(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.PostconditionUnavailable,
                fullRef, b, s, l, observationRef: pin, fingerprint: fingerprint);

        return WithMirror(string.Equals(s, b, StringComparison.Ordinal)
            ? Outcome(RemoteSettlementSyncState.NoPushedProgress, RemoteSettlementSyncReasons.NoPushedProgress,
                fullRef, b, s, l, s, pin, fingerprint)
            : Outcome(RemoteSettlementSyncState.Synchronized, null, fullRef, b, s, l, s, pin, fingerprint));
    }

    /// <summary>
    /// A busy repository lease is somebody else's short mutation, not a verdict: ask again every
    /// <see cref="LeaseRetryInterval"/>. This attempt runs inside a dispatcher sweep, so it waits at
    /// most <see cref="LeaseWaitSlice"/>, cut to what is left of <see cref="SyncBudget"/> since the
    /// task attempt's sync began (<see cref="LeaseWaits"/>, carried across sweeps).
    /// Still busy when the wait ends, the last busy answer is returned with
    /// <c>Spent</c> true only once that cumulative wait has reached the budget; the budget-linked
    /// <paramref name="ct"/> running out also ends the wait. The caller's own cancellation propagates.
    /// <para>CARD-1479: a refused ordinary sync is a real waiter in the CARD-0672 D-2 turnstile
    /// (<see cref="RepositoryLeaseWaiters"/>), keyed by the validated <paramref name="common"/>
    /// directory, so the next land admission on that repository yields to it. Its
    /// <c>Since</c> is the cumulative wait's start time; a repeat registration keeps it. Not
    /// verification-compatible: a sync has no preflight, so a live verification window still
    /// refuses it. The registration ends when this acquire succeeds, or with the attempt
    /// (<see cref="SyncCoreAsync"/>). A <paramref name="singleAttempt"/> never registers: a
    /// backing-off debt is not runnable demand.</para>
    /// </summary>
    private async Task<(T Result, bool Spent)> WhileLeaseBusyAsync<T>(
        Guid taskId, string common, Func<Task<T>> attempt, Func<T, bool> busy, DateTimeOffset since, CancellationToken ct,
        CancellationToken caller, bool singleAttempt = false)
    {
        var result = await attempt();
        if (!busy(result))
            return (result, false);
        if (singleAttempt) return (result, true);

        _leaseWaiters?.Register(common, taskId, RepositoryLeasePurposes.WorktreeSettlement, since);
        bool Spent() => Clock.GetUtcNow() - since >= SyncBudget;
        var left = SyncBudget - (Clock.GetUtcNow() - since);
        var slice = left < LeaseWaitSlice ? left : LeaseWaitSlice;
        if (slice <= TimeSpan.Zero)
        {
            LeaseBusyObserved?.Invoke();
            return (result, true);
        }

        // The slice is armed before anyone hears the lease is busy, so a clock that moves on that
        // news always ends this wait.
        using var sliceEnd = new CancellationTokenSource(slice, Clock);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, sliceEnd.Token);
        while (busy(result))
        {
            LeaseBusyObserved?.Invoke();
            try
            {
                await Task.Delay(LeaseRetryInterval, Clock, wait.Token);
                result = await attempt();
            }
            catch (OperationCanceledException) when (!caller.IsCancellationRequested && wait.IsCancellationRequested)
            {
                // Git's bounded I/O has already awaited its child before this cancellation surfaced.
                return (result, Spent() || (ct.IsCancellationRequested && !caller.IsCancellationRequested));
            }
        }
        // Acquired after waiting: the sync no longer asks a land to stand aside for it.
        _leaseWaiters?.Clear(taskId);
        return (result, false);
    }

    /// <summary>A lease still busy is lease-busy once its cumulative wait is spent, else still waiting.</summary>
    private static string LeaseReason(bool spent) =>
        spent ? RemoteSettlementSyncReasons.LeaseBusy : RemoteSettlementSyncReasons.LeaseWaiting;

    private sealed record ValidatedCheckout(RemoteSettlementSyncResult? Refusal, string? Head,
        TaskWorkspaceContext? Context = null);

    private async Task<ValidatedCheckout> ValidateDesktopAsync(AgentTask task, ProgressSourceBaseline baseline,
        string fullRef, TaskWorkspaceContext? expected, CancellationToken ct)
    {
        if (task.DesktopWorkspaceKind != DesktopWorkspaceKind.RefOnly)
            return await ValidateCheckoutAsync(task, baseline, fullRef, ct);
        try
        {
            var observed = await _refWorkspaces!.InspectAsync(task, baseline, expected, ct);
            return new(null, observed.Sha, observed.Context);
        }
        catch (ConflictException ex)
        {
            return new(Outcome(RemoteSettlementSyncState.Refused, ex.Code), null);
        }
    }

    private static RemoteSettlementSyncResult WithWorkspace(AgentTask task, RemoteSettlementSyncResult result) => result with
    {
        DesktopWorkspaceKind = task.DesktopWorkspaceKind,
        TaskRefWorkspaceBindingId = task.TaskRefWorkspaceBindingId,
    };

    /// <summary>
    /// CARD-0657 D-2/D-3. The recorded endpoint, repository, registration, symbolic HEAD, branch
    /// tip, sequencer and clean status. Read-only: it never switches, stashes or resets anything.
    /// </summary>
    private async Task<ValidatedCheckout> ValidateCheckoutAsync(
        AgentTask task, ProgressSourceBaseline baseline, string fullRef, CancellationToken ct)
    {
        static ValidatedCheckout Refuse(RemoteSettlementSyncState state, string reason) =>
            new(new RemoteSettlementSyncResult(state, reason), null);

        var repo = baseline.CanonicalRepository;
        var fingerprint = await _progressGit!.EndpointFingerprintAsync(repo, ct);
        if (fingerprint is null)
            return Refuse(RemoteSettlementSyncState.Refused, RemoteSettlementSyncReasons.EndpointAmbiguous);
        if (!string.Equals(fingerprint, baseline.Remote.EndpointFingerprint, StringComparison.OrdinalIgnoreCase))
            return Refuse(RemoteSettlementSyncState.Refused, RemoteSettlementSyncReasons.EndpointChanged);

        string worktree;
        try
        {
            worktree = await _git.CanonicalDirectoryAsync(task.WorktreePath!, ct);
            var repoCommon = await _git.CommonDirectoryAsync(repo, ct);
            var worktreeCommon = await _git.CommonDirectoryAsync(worktree, ct);
            if (!PathsEqual(repoCommon, baseline.CanonicalCommonDirectory)
                || !PathsEqual(worktreeCommon, baseline.CanonicalCommonDirectory))
                return Refuse(RemoteSettlementSyncState.Refused, RemoteSettlementSyncReasons.IdentityMismatch);
        }
        catch (IOException)
        {
            return Refuse(RemoteSettlementSyncState.Refused, RemoteSettlementSyncReasons.IdentityMismatch);
        }

        var registrations = (await _git.RegistrationsAsync(repo, ct)).Where(r => PathsEqual(r.Path, worktree)).ToList();
        if (registrations.Count != 1 || registrations[0].Locked || registrations[0].Prunable)
            return Refuse(RemoteSettlementSyncState.Refused, RemoteSettlementSyncReasons.IdentityMismatch);
        var registered = registrations[0];

        var symbolic = await _git.RunAsync(worktree, ["symbolic-ref", "-q", "HEAD"], ct);
        if (symbolic.ExitCode == 1)
            return Refuse(RemoteSettlementSyncState.Refused, RemoteSettlementSyncReasons.BranchMismatch);
        if (!symbolic.Succeeded)
            return Refuse(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.InspectionUnavailable);
        if (!string.Equals(symbolic.Output.Trim(), fullRef, StringComparison.Ordinal)
            || !string.Equals(registered.Branch, fullRef, StringComparison.Ordinal))
            return Refuse(RemoteSettlementSyncState.Refused, RemoteSettlementSyncReasons.BranchMismatch);

        var head = await _progressGit.RevParseCommitAsync(worktree, "HEAD", ct);
        var tip = await _progressGit.RevParseCommitAsync(worktree, fullRef, ct);
        if (!head.Succeeded || !tip.Succeeded || head.Sha is null)
            return Refuse(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.InspectionUnavailable);
        if (!string.Equals(head.Sha, tip.Sha, StringComparison.Ordinal)
            || !string.Equals(head.Sha, registered.Head, StringComparison.Ordinal))
            return Refuse(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.ChangedDuringValidation);

        if (await _git.HasActiveSequencerAsync(worktree, ct))
            return Refuse(RemoteSettlementSyncState.Refused, RemoteSettlementSyncReasons.Sequencer);

        var status = await _git.StatusVerdictAsync(worktree,
            ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=none"], ct);
        if (!status.Succeeded)
            return Refuse(RemoteSettlementSyncState.Unavailable, RemoteSettlementSyncReasons.InspectionUnavailable);
        if (status.Output.Length != 0)
            return Refuse(RemoteSettlementSyncState.Refused, RemoteSettlementSyncReasons.Dirty);

        return new(null, head.Sha);
    }

    /// <summary>
    /// True only when <paramref name="named"/> is the full object id <paramref name="fullSha"/>.
    /// An abbreviation never names a commit: it cannot tell the pushed tip from a lookalike.
    /// </summary>
    public static bool NamesCommit(string? named, string fullSha) =>
        GitObjectId.TryNormalize(named, out var candidate)
        && string.Equals(candidate, fullSha, StringComparison.OrdinalIgnoreCase);

    /// <summary>The task-owned settlement pin: one name per task, rewritten, never accumulated.</summary>
    public static string SettlementPin(Guid taskId) => $"refs/antiphon/progress/{taskId:N}/settlement-sync";

    private static RemoteSettlementSyncResult Outcome(
        RemoteSettlementSyncState state, string? reason, string? fullRef = null, string? baselineSha = null,
        string? remoteSha = null, string? desktopBefore = null, string? desktopAfter = null,
        string? observationRef = null, string? fingerprint = null) =>
        new(state, reason, fullRef, baselineSha, remoteSha, desktopBefore, desktopAfter, observationRef, fingerprint);

    /// <summary>
    /// CARD-1065 S7. A parked continuation launches only from the published checkout.
    /// A missing mirror is recreated from the existing branch when its tip is the parked
    /// SHA. HEAD is never reset, and a worktree is never added from another tip.
    /// </summary>
    internal async Task<string?> RefuseParkResumeAsync(AgentTask task, AgentTaskPark park, CancellationToken ct)
    {
        try
        {
            if (park.WorkspaceSnapshotJson is not null && task.DesktopWorkspaceKind != DesktopWorkspaceKind.RefOnly)
                return "park_workspace_changed";
            if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
            {
                if (string.IsNullOrWhiteSpace(task.RunnerId) || RunnerRequestIntent.IsDesktopAlias(task.RunnerId)
                    || string.IsNullOrWhiteSpace(task.RemoteWorktreePath))
                    return "ref_only_requires_remote_runner";
                var baseline = TaskProgressJson.TryReadBaseline(task.ProgressBaselineJson);
                if (_refWorkspaces is null || baseline?.SchemaVersion != 2
                    || park.PublicationReceiptId is null || !GitObjectId.IsFull(park.SourceSha)
                    || park.FullRef != baseline.Primary.FullRef || park.TaskId != task.Id
                    || park.WorktreePath != task.WorktreePath || park.RunnerId != task.RunnerId
                    || park.RemoteWorktreePath != task.RemoteWorktreePath)
                    return "park_source_missing";
                try
                {
                    if (!await _refWorkspaces.MatchesParkAsync(task, park, task.Attempt == park.Attempt + 1, ct))
                        return "park_workspace_changed";
                    var observed = await _refWorkspaces.InspectAsync(task, baseline.Primary, null, ct);
                    return observed.Sha == park.SourceSha ? null : "park_source_changed";
                }
                catch (ConflictException ex) { return ex.Code; }
            }
            var repo = task.RepoPath;
            var path = park.WorktreePath ?? task.WorktreePath;
            var fullRef = park.FullRef;
            var sha = park.SourceSha;
            if (string.IsNullOrWhiteSpace(repo) || string.IsNullOrWhiteSpace(path)
                || string.IsNullOrWhiteSpace(fullRef) || park.PublicationReceiptId is null
                || !GitObjectId.IsFull(sha))
                return "park_source_missing";

            var present = await _git.RunAsync(repo, ["cat-file", "-e", sha + "^{commit}"], ct);
            if (!present.Succeeded) return "park_source_missing";

            if (!Directory.Exists(path))
            {
                var tip = await ResolveCommitOrNullAsync(_git.Open(repo), fullRef, ct);
                if (!string.Equals(tip, sha, StringComparison.Ordinal))
                    return "park_source_missing";
                const string heads = "refs/heads/";
                if (!fullRef.StartsWith(heads, StringComparison.Ordinal) || fullRef.Length == heads.Length)
                    return "park_source_missing";
                var prune = await _git.RunAsync(repo, ["worktree", "prune"], ct);
                if (!prune.Succeeded) return "park_source_missing";
                var added = await _git.RunAsync(repo, ["worktree", "add", path, fullRef[heads.Length..]], ct);
                if (!added.Succeeded || !Directory.Exists(path)) return "park_source_missing";
            }

            var top = await _git.RunAsync(path, ["rev-parse", "--show-toplevel"], ct);
            if (!top.Succeeded || !PathsEqual(top.Output.Trim(), path)) return "park_source_missing";

            var symbolic = await _git.RunAsync(path, ["symbolic-ref", "-q", "HEAD"], ct);
            if (!symbolic.Succeeded || !string.Equals(symbolic.Output.Trim(), fullRef, StringComparison.Ordinal))
                return "park_ref_changed";

            var gitDir = await _git.RunAsync(path, ["rev-parse", "--path-format=absolute", "--git-dir"], ct);
            if (!gitDir.Succeeded) return "park_source_missing";
            var gitDirectory = gitDir.Output.Trim();
            if (new[] { "MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "rebase-apply", "rebase-merge", "sequencer", "BISECT_LOG" }
                .Any(name => File.Exists(Path.Combine(gitDirectory, name)) || Directory.Exists(Path.Combine(gitDirectory, name))))
                return "park_dirty";

            var status = await _git.StatusVerdictAsync(path,
                ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=none"], ct);
            if (!status.Succeeded) return "park_source_missing";
            if (status.Output.Length != 0) return "park_dirty";

            var head = await ResolveCommitOrNullAsync(_git.Open(path), "HEAD", ct);
            if (!string.Equals(head, sha, StringComparison.Ordinal))
                return "park_source_changed";

            if (!string.IsNullOrEmpty(park.EndpointFingerprint))
            {
                var url = await _git.RunAsync(path, ["remote", "get-url", "--push", "--all", "origin"], ct);
                var lines = url.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                if (!url.Succeeded || lines.Length != 1 || lines[0].StartsWith('-')
                    || !string.Equals(BlockedTaskParkingService.Digest(lines[0]), park.EndpointFingerprint, StringComparison.Ordinal))
                    return "park_endpoint_changed";
            }

            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Parked resume refused for task {TaskId}: source inspection failed", task.Id);
            return "park_source_missing";
        }
    }

    /// <summary>The commit <paramref name="reference"/> names, or null when it names none or git cannot say.</summary>
    private static async Task<string?> ResolveCommitOrNullAsync(IGitRepository repository, string reference,
        CancellationToken ct)
    {
        try { return await repository.ResolveCommitAsync(reference, ct); }
        catch (GitCommandException) { return null; }
    }

    /// <summary>
    /// CARD-1459. True when <paramref name="worktree"/> <c>HEAD</c> is the full
    /// <paramref name="sourceSha"/>. A missing path or a Git failure is not a match.
    /// The log names the exception type only.
    /// </summary>
    internal async Task<bool> CheckoutHeadMatchesAsync(string? worktree, string? sourceSha, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(worktree) || !GitObjectId.TryNormalize(sourceSha, out var expected))
            return false;
        try
        {
            var observed = await ResolveCommitOrNullAsync(_git.Open(worktree), "HEAD", ct);
            return GitObjectId.TryNormalize(observed, out var actual)
                && string.Equals(actual, expected, StringComparison.Ordinal);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Desktop HEAD observation failed ({Type})", ex.GetType().Name);
            return false;
        }
    }

    private static bool PathsEqual(string left, string right) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// Removes the runner-side mirror at retirement. Best effort: a mirror that cannot be removed
    /// is recorded as residue on the task for the operator's sweep, never deleted on a guess and
    /// never allowed to fail retirement of the canonical desktop worktree.
    /// </summary>
    public async Task<string?> RemoveMirrorAsync(AgentTask task, CancellationToken ct,
        string? publishedSha = null, Func<CancellationToken, ValueTask<string?>>? liveAuthorization = null)
    {
        if (string.IsNullOrWhiteSpace(task.RemoteWorktreePath) || string.IsNullOrWhiteSpace(task.RunnerId))
            return null;
        // CARD-0824 S1 §3.6: a slot belongs to the runner's pool; only the release reconciler touches it.
        // A released slot's path was cleared with the release, so a path beside a released slot id is a
        // later per-task mirror (a drain re-arm to a runner without slots, D-3) and is removed as usual.
        if (task.RemoteWorkspaceSlotId is not null && task.RemoteWorkspaceSlotReleasedAt is null)
            return null;
        try
        {
            var descriptor = await _runners.DescribeAsync(task.RunnerId, ct);
            var guarded = descriptor?.Capabilities?.Features?.Contains(RunnerCapabilityFeatures.WorkspacePublishV1) == true;
            publishedSha ??= PublishedShaForRemoval(task);
            // CARD-1717 B-B-1: the description is the last await before the send. A gate that now refuses keeps
            // the mirror and names why; no remove request is sent.
            if (liveAuthorization is not null && await liveAuthorization(ct) is { } stopped)
                return task.RemoteWorktreePath + " (" + stopped + ")";
            BeforeRemoveMirrorCommand?.Invoke();
            var response = await Remote(task.RunnerId).RemoveWorkspaceAsync(
                new PhoneHomeWorkspaceRemoveRequest(task.RemoteWorktreePath,
                    PublishedSha: guarded && GitObjectId.IsFull(publishedSha) ? publishedSha : null), ct,
                // CARD-0824 S4a round 3 Review B-2: a request queued behind the connection's send gate reads it again.
                beforeSend: liveAuthorization);
            return response.Removed ? null : response.Residue ?? task.RemoteWorktreePath;
        }
        catch (PhoneHomeRequestRefusedException refused)
        {
            return task.RemoteWorktreePath + " (" + refused.Reason + ")";
        }
        catch (ConflictException ex) when (ex.Message == WorkspaceSlotCodes.SlotManaged)
        {
            _logger.LogInformation("Remote path {Path} for task {Task} is a runner workspace slot; nothing to remove",
                task.RemoteWorktreePath, task.Id);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex, "Remote mirror {Path} for task {Task} could not be removed", task.RemoteWorktreePath, task.Id);
            return ex is ConflictException { Code: PhoneHomeProblemTypes.UnpublishedWork }
                ? task.RemoteWorktreePath + " (" + ex.Message + ")"
                : task.RemoteWorktreePath;
        }
    }

    /// <summary>
    /// CARD-1082 D-6. Pending evidence with no confirmed SHA publishes the observed origin tip.
    /// </summary>
    private static string? PublishedShaForRemoval(AgentTask task)
    {
        var sync = TaskProgressJson.TryReadEvidence(task.CompletionProgressEvidenceJson)?.RemoteSync;
        return sync?.ConfirmedSha
            ?? (sync is { State: RemoteSettlementSyncState.Pending } ? sync.ObservedSha : null)
            ?? task.WorktreeBaseSha;
    }

    private IPhoneHomeRunnerClient Remote(string? runnerId) =>
        _runners.Resolve(runnerId) as IPhoneHomeRunnerClient
        ?? throw new InvalidOperationException(
            $"Runner '{runnerId}' did not resolve to a phone-home client; a remote workspace has no meaning locally.");

    private static string Tail(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').Where(line => line.Trim().Length > 0).ToList();
        return lines.Count == 0 ? "" : lines[^1];
    }
}

public sealed record RemotePushResult(bool Pushed, string? Sha, string? Warning, string? Repository = null);
