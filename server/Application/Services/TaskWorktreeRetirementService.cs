using Antiphon.SessionRunner.Contracts;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>Caller-reviewed workspace release, revoke, inventory and typed settled-task retirement.</summary>
public sealed class TaskWorktreeRetirementService
{
    private static readonly AgentTaskStatus[] Terminal =
        [AgentTaskStatus.Succeeded, AgentTaskStatus.Failed, AgentTaskStatus.Canceled];
    private static readonly AgentTaskStatus[] Live =
        [AgentTaskStatus.Queued, AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ITaskWorktreeRetirementStore _store;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IRowLocks _rowLocks;
    private readonly ITaskWorkspaceContextReader _workspaceContexts;
    private readonly TimeProvider _clock;
    private readonly WorktreeResidueSettings _settings;
    private readonly GitSettings _git;
    private readonly ILandingGit? _gitIo;
    private readonly IAgentReportStore? _reports;
    private readonly IWorkspaceReservationJournal? _reservations;
    private readonly IRetirementCommandJournal? _commands;
    private readonly IWorktreeManager? _worktrees;
    private readonly IRepositoryMutationLease? _leases;
    private readonly RepositoryLeaseWaiters? _leaseWaiters;
    private const string Yielded = "retirement_yielded_to_waiter";
    private readonly WorkspaceUseAdmission? _admission;
    private readonly ILogger<TaskWorktreeRetirementService> _logger;
    private readonly RemoteWorkspaceService? _remoteWorkspace;
    private readonly IOptionsMonitor<RunnerWorktreeRetentionSettings>? _retention;
    private readonly IOptionsMonitor<WorktreeLegacyReleaseSettings>? _legacyRelease;

    /// <summary>CARD-0824 S4a S-3: the caller identity of a release the desktop legacy policy filed.</summary>
    public const string SystemCallerIdentity = DesktopWorkspaceRepresentation.SystemCallerIdentity;
    internal Func<string, Guid, CancellationToken, Task>? DesktopBoundaryAsync { get; set; }

    /// <summary>CARD-1717 D-1. <c>WorktreeLegacyRelease:Enabled</c> is off, or the settings cannot be read.</summary>
    public const string LegacyReleaseDisabled = "legacy_release_disabled";

    /// <summary>The execution switch for this desktop release is off.</summary>
    public const string LegacyReleaseExecuteOff = "legacy_release_execute_off";

    /// <summary>CARD-1717 D-1. The system release's legacy retry cursor is still in the future.</summary>
    public const string LegacyReleasePaced = "legacy_release_paced";

    public TaskWorktreeRetirementService(
        ITaskWorktreeRetirementStore store,
        IUnitOfWork unitOfWork,
        IRowLocks rowLocks,
        ITaskWorkspaceContextReader workspaceContexts,
        TimeProvider clock,
        IOptions<WorktreeResidueSettings> settings,
        IOptions<GitSettings> git,
        ILogger<TaskWorktreeRetirementService> logger,
        ILandingGit? gitIo = null,
        IAgentReportStore? reports = null,
        IWorkspaceReservationJournal? reservations = null,
        IRetirementCommandJournal? commands = null,
        IWorktreeManager? worktrees = null,
        IRepositoryMutationLease? leases = null,
        WorkspaceUseAdmission? admission = null,
        // CARD-0604 D-15: absent, a remote mirror is simply left for the runner-side sweep.
        RemoteWorkspaceService? remoteWorkspace = null,
        // CARD-0824 S4a T-D-6: the runners whose mirrors CARD-1677 retention owns.
        IOptionsMonitor<RunnerWorktreeRetentionSettings>? retention = null,
        // CARD-1717 D-1: absent, a system release fails closed rather than deleting.
        IOptionsMonitor<WorktreeLegacyReleaseSettings>? legacyRelease = null,
        RepositoryLeaseWaiters? leaseWaiters = null)
    {
        _remoteWorkspace = remoteWorkspace;
        _retention = retention;
        _legacyRelease = legacyRelease;
        _store = store;
        _unitOfWork = unitOfWork;
        _rowLocks = rowLocks;
        _workspaceContexts = workspaceContexts;
        _clock = clock;
        _settings = settings.Value;
        _git = git.Value;
        _logger = logger;
        _gitIo = gitIo;
        _reports = reports;
        _reservations = reservations;
        _commands = commands;
        _worktrees = worktrees;
        _leases = leases;
        _leaseWaiters = leaseWaiters;
        _admission = admission;
    }

    public async Task<WorktreeRetirementDto> ReleaseAsync(
        Guid taskId,
        ReleaseWorktreeRetirementRequest body,
        AgentTaskService.Caller caller,
        CancellationToken ct)
    {
        if (!body.NoFurtherWorkspaceUse)
            throw new ValidationException(nameof(body.NoFurtherWorkspaceUse), "NoFurtherWorkspaceUse is required.");
        if (string.IsNullOrWhiteSpace(body.Reason))
            throw new ValidationException(nameof(body.Reason), "A disposition reason is required.");
        if (!GitObjectId.TryNormalize(body.SourceSha, out var sourceSha))
            throw new ValidationException(nameof(body.SourceSha), "SourceSha must be a full lowercase hex object id.");

        AuthorizeCaller(caller, taskId);
        if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("before:operator-release", taskId, ct);
        await RefuseDesktopReleaseAsync(taskId, ct);
        if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("unsafe:operator-release", taskId, ct);
        return await ReleaseCoreAsync(taskId, body, sourceSha,
            caller.Task is null ? "operator" : caller.Task.Id.ToString("D"), caller.SessionId, caller.Task?.Id,
            destinationFullRef: null, ct);
    }

    /// <summary>
    /// CARD-0824 S4a S-3. A release the desktop legacy policy files for itself, never reachable from the HTTP
    /// route. Pin the policy's publication proof. Removal observes the saved destination under the lease.
    /// </summary>
    public async Task<WorktreeRetirementDto> ReleaseSystemAsync(Guid taskId, SystemReleaseRequest body, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Reason))
            throw new ValidationException(nameof(body.Reason), "A disposition reason is required.");
        if (!GitObjectId.TryNormalize(body.SourceSha, out var sourceSha))
            throw new ValidationException(nameof(body.SourceSha), "SourceSha must be a full lowercase hex object id.");
        // CARD-1717 D-1: filing is itself a step toward deletion. Read the switch here, before any row is inserted.
        var blocked = await LegacyReleaseAdmissionAsync(taskId, body.Reason.Trim() == DesktopLegacyReleasePolicyService.ReportedRelease, pace: false, ct);
        if (blocked is not null)
            throw new ConflictException("Desktop legacy release is not executing.", blocked);
        var request = new ReleaseWorktreeRetirementRequest(body.ExpectedTaskRevision, sourceSha, null, true, body.Reason,
            body.HandoffDispositions, MissingReportReviewed: false);
        if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("before:system-release", taskId, ct);
        await RefuseDesktopReleaseAsync(taskId, ct);
        if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("unsafe:system-release", taskId, ct);
        return await ReleaseCoreAsync(taskId, request, sourceSha, SystemCallerIdentity, null, null,
            body.DestinationFullRef, ct);
    }

    private async Task<WorktreeRetirementDto> ReleaseCoreAsync(Guid taskId, ReleaseWorktreeRetirementRequest body,
        string sourceSha, string callerIdentity, Guid? callerSessionId, Guid? callerTaskId, string? destinationFullRef,
        CancellationToken ct)
    {
        await using var tx = await _unitOfWork.BeginAsync(ct, joinExisting: false);
        await _rowLocks.LockAsync<AgentTask>(taskId, ct);
        var task = await _store.FindTaskAsync(taskId, ct)
            ?? throw new NotFoundException(nameof(AgentTask), taskId.ToString());

        if (DesktopWorkspaceCleanup.Reason(task) is { } desktopReason)
            throw new ConflictException("This task has no releasable desktop checkout.", desktopReason);
        if (task.ConcurrencyToken != body.ExpectedTaskRevision)
            throw new ConflictException("The reviewed task revision is stale.", "stale_approval_snapshot");
        if (!Terminal.Contains(task.Status))
            throw new ConflictException("Only a terminal task can release its workspace.", "terminal_required");
        if (task.CompletedAt is null
            || UtcNow() - task.CompletedAt.Value < TimeSpan.FromMinutes(_settings.MinSettledMinutes))
            throw new ConflictException("Completion has not met the settling floor.", "settling_floor");
        if (task.Workspace != WorkspaceMode.Worktree)
            throw new ConflictException("Only an ordinary Worktree task can be retired.", "outside_scope");
        if (task.Role == AgentTaskRole.Mutation)
            throw new ConflictException("Mutation workspaces are excluded.", "mutation_excluded");
        if (task.SourceLandingOperationId is not null)
            throw new ConflictException("SourceLanding bindings cannot borrow ordinary retirement.", "source_landing_excluded");
        if (task.RepairSourceTaskId is not null)
            throw new ConflictException("Repair-source tasks cannot retire an owner's workspace.", "repair_source_excluded");

        var system = callerIdentity == SystemCallerIdentity;
        var keepBranch = system && body.Reason.Trim() == DesktopLegacyReleasePolicyService.ReportedRelease;
        if (keepBranch && string.IsNullOrWhiteSpace(task.Result))
            throw new ConflictException("A reported task must have a stored report.", "report_missing");
        var identity = await RequireUniqueOrdinaryOwnerAsync(task,
            system ? destinationFullRef ?? FullRef(task.WorktreeBranch) : null, ct);
        var automaticAbsence = system && CanReleaseWithoutReport(task);
        var reportDigest = automaticAbsence ? null : Digest(task.Result);
        if (!string.IsNullOrWhiteSpace(body.ReportDigest)
            && !string.Equals(body.ReportDigest, reportDigest, StringComparison.OrdinalIgnoreCase))
            throw new ConflictException("The reviewed report digest does not match current Result.", "stale_approval_snapshot");
        if (string.IsNullOrWhiteSpace(task.Result) && !automaticAbsence && !body.MissingReportReviewed)
            throw new ConflictException("A missing report needs an explicit reviewed disposition.", "handoff_pending");
        if (!await ArtifactsRetrievableAsync(task, ct))
            throw new ConflictException("Referenced reports or deliverables are not retrievable outside the tree.", "artifact_unpreserved");

        var currentSha = await ResolveSourceShaAsync(task, identity.SourceFullRef, ct);
        if (!string.Equals(currentSha, sourceSha, StringComparison.Ordinal))
            throw new ConflictException("The reviewed source SHA does not match current source identity.", "stale_approval_snapshot");

        var dispositions = body.HandoffDispositions ?? [];
        if (automaticAbsence ? dispositions.Count != 0 : !HandoffResolved(task, dispositions))
            throw new ConflictException("Outstanding handoffs require an explicit disposition.", "handoff_pending");
        if (await _store.HasRecoveryDebtAsync(task.Id, ct))
            throw new ConflictException("Open commit, merge or landing recovery blocks retirement.", "recovery_debt");

        var existing = await _store.FindActiveForUpdateAsync(task.Id, task.Attempt, ct);
        if (existing is not null)
        {
            if (existing.State is WorktreeRetirementState.Claimed or WorktreeRetirementState.CommandStarted
                or WorktreeRetirementState.Partial or WorktreeRetirementState.Complete)
            {
                await tx.CommitAsync(ct);
                return ToDto(existing);
            }

            if (SnapshotsEqual(existing, task, identity, currentSha, reportDigest, dispositions))
            {
                await tx.CommitAsync(ct);
                return ToDto(existing);
            }

            throw new ConflictException("A conflicting release already exists for this attempt.", "release_conflict");
        }

        // CARD-1717 D-1: the checks above are awaits. A system filing re-reads the switch under this
        // lock, before the insert. An existing row returned above is not an insert and stays ungated.
        if (system)
        {
            var filing = await LegacyReleaseAdmissionAsync(taskId, keepBranch, pace: false, ct);
            if (filing is not null)
                throw new ConflictException("Desktop legacy release is not executing.", filing);
        }

        var now = UtcNow();
        var row = new TaskWorktreeRetirement
        {
            Id = Guid.NewGuid(),
            TaskId = task.Id,
            TaskAttempt = task.Attempt,
            TerminalStatus = task.Status,
            TaskCompletedAt = task.CompletedAt.Value,
            ReportDigest = string.IsNullOrWhiteSpace(task.Result) ? null : reportDigest,
            MissingReportReviewed = body.MissingReportReviewed && string.IsNullOrWhiteSpace(task.Result),
            ReleasedTaskRevision = task.ConcurrencyToken,
            CallerSessionId = callerSessionId,
            CallerTaskId = callerTaskId,
            CallerIdentity = callerIdentity,
            ReleaseReason = automaticAbsence
                ? $"CARD-2672 report missing, published on origin at {identity.DestinationFullRef}"
                : body.Reason.Trim(),
            ReleasedAt = now,
            HandoffDispositionJson = JsonSerializer.Serialize(dispositions, JsonOptions),
            RepositoryPath = identity.RepositoryPath,
            CommonDirectory = identity.CommonDirectory,
            WorktreePath = identity.WorktreePath,
            GitDirectory = identity.GitDirectory,
            SourceFullRef = identity.SourceFullRef,
            SourceSha = sourceSha,
            TargetFullRef = identity.TargetFullRef,
            RemoteName = identity.RemoteName,
            DestinationFullRef = identity.DestinationFullRef,
            RemoteFingerprint = identity.RemoteFingerprint,
            ResultPreservationPath = task.ResultFilePath,
            DeliverablePreservationPath = task.DeliverablePath ?? task.DeliverableBundleDir,
            State = WorktreeRetirementState.Released,
            Active = true,
            UpdatedAt = now,
        };
        _store.AddRelease(row);
        await _unitOfWork.SaveAsync(ct);
        // CARD-1717 D-1: release-before flips inside SavingChanges, after the pre-insert read.
        // Refuse before commit and drop the tracked row so the open transaction rolls the insert back.
        if (system)
        {
            var filing = await LegacyReleaseAdmissionAsync(taskId, keepBranch, pace: false, ct);
            if (filing is not null)
            {
                _store.DetachRelease(row);
                throw new ConflictException("Desktop legacy release is not executing.", filing);
            }
        }
        await tx.CommitAsync(ct);
        return ToDto(row);
    }

    public async Task RevokeAsync(Guid taskId, Guid retirementId, AgentTaskService.Caller caller, CancellationToken ct)
    {
        AuthorizeCaller(caller, taskId);
        await using var tx = await _unitOfWork.BeginAsync(ct, joinExisting: false);
        var row = await _store.FindReleaseAsync(taskId, retirementId, ct)
            ?? throw new NotFoundException(nameof(TaskWorktreeRetirement), retirementId.ToString());
        if (row.CommandIntentId is not null
            || row.State is WorktreeRetirementState.CommandStarted or WorktreeRetirementState.Partial
                or WorktreeRetirementState.Complete)
            throw new ConflictException("A retirement with deletion intent cannot be revoked.", "revoke_after_intent");
        if (row.State == WorktreeRetirementState.Claimed)
            throw new ConflictException("An active retirement claim cannot be revoked.", "revoke_after_claim");
        if (row.State == WorktreeRetirementState.Revoked)
        {
            await tx.CommitAsync(ct);
            return;
        }

        row.Active = false;
        row.State = WorktreeRetirementState.Revoked;
        row.UpdatedAt = UtcNow();
        row.ConcurrencyToken = Guid.NewGuid();
        await _unitOfWork.SaveAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<WorktreeResidueRunDto> GetRunAsync(Guid runId, int page, AgentTaskService.Caller caller, CancellationToken ct)
    {
        if (caller.Task is not null)
            throw new ForbiddenException("A child task token cannot read residue runs.", "caller_scope");
        var run = await _store.FindRunAsync(runId, ct)
            ?? throw new NotFoundException(nameof(WorktreeResidueRun), runId.ToString());
        var limit = Math.Max(1, _settings.RunResultPageSize);
        var skip = Math.Max(0, page) * limit;
        var total = await _store.CountCandidatesAsync(runId, ct);
        var rows = await _store.ReadCandidatesAsync(runId, skip, limit, ct);
        return new WorktreeResidueRunDto(
            run.Id, run.StartedAt, run.FinishedAt, run.Execute, run.Preview, run.ActionBudget, run.ActionsAccepted,
            run.Candidates, run.Held, run.Deferred, run.Queued, run.Refused, run.Partial, run.Removed,
            rows.Select(c => new WorktreeResidueCandidateDto(
                c.Id, c.Lane, c.Outcome, c.ReasonCode, c.TaskId, c.RetirementId, c.LandingOperationId, c.LandRequestId,
                c.Path, c.Branch, c.DirectoryRemoved, c.RegistrationRemoved, c.BranchRemoved)).ToList(),
            page, limit, total);
    }

    public async Task<TaskWorktreeRetirement?> ReadActiveAsync(Guid taskId, int attempt, CancellationToken ct) =>
        await _store.ReadActiveAsync(taskId, attempt, ct);

    internal static string RescueRef(Guid taskId) => $"refs/heads/rescue/{taskId:D}";

    // Absence is a SYSTEM-only snapshot. It never supplies manual or card-done review evidence.
    internal static bool CanReleaseWithoutReport(AgentTask task) =>
        string.IsNullOrWhiteSpace(task.Result) && task.NextStage is null
        && string.IsNullOrWhiteSpace(task.ResultFilePath) && string.IsNullOrWhiteSpace(task.DeliverablePath)
        && string.IsNullOrWhiteSpace(task.DeliverableBundleDir) && string.IsNullOrWhiteSpace(task.DeliverablePdfPath)
        && string.IsNullOrWhiteSpace(task.DeliverableRef) && task.DeliverableFileCount == 0;

    internal static bool MatchesReportAbsence(TaskWorktreeRetirement release, AgentTask task) =>
        release.ReleasedTaskRevision == task.ConcurrencyToken && CanReleaseWithoutReport(task);

    public bool SnapshotStillValid(TaskWorktreeRetirement release, AgentTask task) =>
        release.TaskAttempt == task.Attempt
        && release.TerminalStatus == task.Status
        && (release.ReportDigest is null
            ? release.CallerIdentity == SystemCallerIdentity && MatchesReportAbsence(release, task)
            : string.Equals(release.ReportDigest, Digest(task.Result), StringComparison.OrdinalIgnoreCase))
        && string.Equals(FullRef(task.WorktreeBranch), release.SourceFullRef, StringComparison.Ordinal)
        && PathsEqual(task.WorktreePath, release.WorktreePath)
        && PathsEqual(task.RepoPath, release.RepositoryPath);

    public async Task<(bool Authorized, string? Reason)> EvaluateEligibilityAsync(AgentTask task, TaskWorktreeRetirement? release, CancellationToken ct)
    {
        if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("before:eligibility", task.Id, ct);
        if (DesktopWorkspaceCleanup.Reason(task) is { } desktopReason) return (false, desktopReason);
        if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("unsafe:eligibility", task.Id, ct);
        if (!Terminal.Contains(task.Status)) return (false, "live_owner");
        if (task.CompletedAt is null
            || UtcNow() - task.CompletedAt.Value < TimeSpan.FromMinutes(_settings.MinSettledMinutes))
            return (false, "settling");
        if (task.Workspace != WorkspaceMode.Worktree) return (false, "outside_scope");
        if (task.Role == AgentTaskRole.Mutation) return (false, "mutation_excluded");
        if (task.SourceLandingOperationId is not null) return (false, "source_landing_excluded");
        if (task.RepairSourceTaskId is not null) return (false, "repair_source_excluded");
        if (release is null || !release.Active || release.State == WorktreeRetirementState.Revoked)
            return (false, "release_required");
        if (!SnapshotStillValid(release, task)) return (false, "release_stale");
        if (release.ReportDigest is not null && !HandoffResolved(task, ParseDispositions(release.HandoffDispositionJson)))
            return (false, "handoff_pending");
        if (!await ArtifactsRetrievableAsync(task, ct)) return (false, "artifact_unpreserved");
        if (await _store.HasRecoveryDebtAsync(task.Id, ct)) return (false, "recovery_debt");
        if (_admission is not null)
        {
            var path = task.WorktreePath ?? task.WorkingDirectory ?? "";
            if (await _admission.HasLiveTaskConsumerAsync(path, task.WorktreeBranch ?? "", task.Id, ct))
                return (false, "live_owner");
            if (await _admission.HasLiveSessionOwnerAsync(path, ct))
                return (false, "live_owner");
        }
        try { await RequireUniqueOrdinaryOwnerAsync(task, null, ct); }
        catch (ConflictException ex) { return (false, ex.Code ?? "identity_unknown"); }
        return (true, null);
    }

    public Task<WorktreeRemoval> TryRetireAsync(TaskWorktreeRetirement retirement, Guid? runId, CancellationToken ct) =>
        TryRetireCoreAsync(retirement, runId, null, ct);

    internal Task<WorktreeRemoval> TryRetireCardDoneAsync(TaskWorktreeRetirement retirement, Guid endpointId, Guid? runId, CancellationToken ct) =>
        TryRetireCoreAsync(retirement, runId, endpointId, ct);

    private async Task<WorktreeRemoval> TryRetireCoreAsync(TaskWorktreeRetirement retirement, Guid? runId, Guid? endpointId, CancellationToken ct)
    {
        if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("before:retire-action", retirement.TaskId, ct);
        var owner = await _store.ReadTaskAsync(retirement.TaskId, ct);
        if (owner is null) return new(false, false, false, "task_absent");
        if (await DesktopWorkspaceCleanup.DecideAsync(_workspaceContexts, owner, ct) is { } desktop)
        {
            // No desktop claim, journal or removal is created. A separately owned per-task mirror can still retire.
            // CARD-0824 S4a integration: a system release reads the S4a switch here too (it has not reached the
            // lease-time admission below) and again immediately before the remove request is sent.
            var systemRelease = string.Equals(retirement.CallerIdentity, SystemCallerIdentity, StringComparison.Ordinal);
            if (desktop.DesktopCleanupDisposition == DesktopCleanupDisposition.NotRequired && endpointId is null && !KeepsBranch(retirement)
                && Terminal.Contains(owner.Status) && owner.Attempt == retirement.TaskAttempt
                && SnapshotStillValid(retirement, owner)
                && (owner.RemoteWorkspaceSlotId is null || owner.RemoteWorkspaceSlotReleasedAt is not null)
                && !await MirrorOwnedByRetentionAsync(owner.Id, ct)
                && await StopLegacyContinuationAsync(retirement, ct) is null)
            {
                await RemoveRemoteMirrorAsync(owner.Id,
                    systemRelease ? token => new ValueTask<string?>(StopLegacyContinuationAsync(retirement, token)) : null,
                    ct);
                await _unitOfWork.SaveAsync(ct);
            }
            return desktop;
        }
        if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("unsafe:retire-action", retirement.TaskId, ct);
        if (_leases is null)
            return new(false, false, false, "retirement_executor_unavailable");
        if (retirement.State == WorktreeRetirementState.Complete)
            return CompletedRemoval(retirement);

        var purpose = retirement.CallerIdentity == SystemCallerIdentity
            ? RepositoryLeasePurposes.DesktopLegacyRelease : RepositoryLeasePurposes.WorktreeRetirement;
        await using var scope = new RetirementLeaseScope(_leases, retirement.RepositoryPath,
            new RepositoryLeaseOwnerTag(retirement.TaskId, purpose),
            purpose == RepositoryLeasePurposes.DesktopLegacyRelease ? _leaseWaiters : null, _clock, ct);
        var lease = await scope.AcquireAsync(ct);
        if (lease is null) return new(false, false, false, "repository_lease_required");

        try
        {
            return await ClaimAndRetireAsync(retirement, owner, runId, endpointId, lease, scope, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && scope.Token.IsCancellationRequested)
        {
            // Admission yielded before the remover ran. There is no filesystem outcome to record.
            return new(false, false, false, "repository_lease_required");
        }
    }

    private static bool KeepsBranch(TaskWorktreeRetirement retirement) =>
        retirement.CallerIdentity == SystemCallerIdentity && retirement.ReleaseReason == DesktopLegacyReleasePolicyService.ReportedRelease;

    private static WorktreeRemoval CompletedRemoval(TaskWorktreeRetirement retirement) =>
        new(true, true, !KeepsBranch(retirement), null);

    private async Task<WorktreeRemoval> ClaimAndRetireAsync(TaskWorktreeRetirement retirement, AgentTask owner,
        Guid? runId, Guid? endpointId, RepositoryLease lease, RetirementLeaseScope scope, CancellationToken caller)
    {
        if (_worktrees is null || _commands is null)
            return new(false, false, false, "retirement_executor_unavailable");
        var ct = scope.Token;
        // The sweep passes an untracked snapshot. Re-read under the lease before deciding
        // whether to issue a removal or finalize an already recorded one.
        retirement = await _store.RefreshReleaseAsync(retirement, ct);
        if (retirement.State == WorktreeRetirementState.Complete)
            return CompletedRemoval(retirement);

        var system = string.Equals(retirement.CallerIdentity, SystemCallerIdentity, StringComparison.Ordinal);
        scope.KeepBranch = KeepsBranch(retirement);
        // A report or obligation can arrive between filing and this attempt, including on resume.
        if (system && (retirement.ReportDigest is null || string.IsNullOrWhiteSpace(owner.Result))
            && !SnapshotStillValid(retirement, owner))
            return new(false, false, false, "release_stale");
        if (retirement.Active && retirement.CommandIntentId is Guid durableIntent
            && retirement.ClaimAttemptId is Guid durableAttempt
            && await _store.HasCompletedRemovalAsync(retirement.Id, durableIntent, durableAttempt, !scope.KeepBranch, ct))
        {
            if (system) await scope.ReleaseAsync();
            return await PersistRemovalOutcomeAsync(retirement, CompletedRemoval(retirement), endpointId, system, caller);
        }

        if (system)
        {
            // CARD-1717 D-1: Enabled, Execute, and the retry cursor are read under the lease, after the slow
            // pre-checks and after a command that already started, before a new attempt or any delete.
            var blocked = await LegacyReleaseAdmissionAsync(retirement.TaskId, scope.KeepBranch, pace: true, ct);
            if (blocked is not null)
                return new(false, false, false, blocked);
            if (scope.KeepBranch)
            {
                if (owner.NextStage == PipelineHandoffKind.Land || retirement.DestinationFullRef != retirement.TargetFullRef)
                    return new(false, false, false, "land_pending");
                if (!SnapshotStillValid(retirement, owner) || owner.CompletedAt != retirement.TaskCompletedAt)
                    return new(false, false, false, "release_stale");
                if (owner.RemoteWorkspaceSlotId is not null && owner.RemoteWorkspaceSlotReleasedAt is null)
                    return new(false, false, false, "slot_leased");
                // A continuation can be queued after filing without a path or an active reservation.
                if (await _store.HasFollowUpAsync(owner.Id, Live, ct))
                    return new(false, false, false, "dependent_open");
            }
        }

        var attempt = await GetOrCreateAttemptAsync(retirement, runId, ct);
        // During an unlocked scan the tree is intact and the command is still running.
        // Only recover another sweep's intent after it ends or its tick budget has elapsed.
        if (system && attempt.CommandIntentId is not null && attempt.SweepRunId is Guid sweep && sweep != runId
            && await _store.FindRunAsync(sweep, ct) is { FinishedAt: null } running
            && DesktopLegacyReleasePolicyService.ReadSettings(_legacyRelease!, _logger).Settings is { } settings
            && UtcNow() - (attempt.CommandIntentAt is DateTime start && start > running.StartedAt ? start : running.StartedAt)
                < TimeSpan.FromMinutes(settings.MaxTickMinutes))
            return new(false, false, false, "repository_lease_required");

        if (endpointId is null && attempt.CommandIntentId is not null && attempt.DirectoryRemoved is not true)
        {
            var retry = system ? await ClassifyRetryAsync(retirement, attempt, ct) : Retry.Refuse;
            if (retry == Retry.Refuse)
                return new(false, attempt.RegistrationRemoved == true, attempt.BranchRemoved == true, "cleanup_command_slot_spent");
            if (retry == Retry.Reopen)
                attempt = await ReopenAttemptAsync(retirement, attempt, runId, ct);
            else
            {
                // Resume the claimed command, even across repeated interruptions. Transfer
                // the active sweep window and fence the old holder during its unlocked reads.
                attempt.SweepRunId = runId;
                attempt.FinishedAt = null;
                attempt.Residue = null;
                retirement.ConcurrencyToken = Guid.NewGuid();
                await _unitOfWork.SaveAsync(ct);
            }
        }

        var claim = await ClaimAsync(retirement, attempt, ct);
        if (!claim) return new(false, false, false, "retirement_claim_refused");

        if (_admission is not null && await _admission.HasLiveUseAsync(retirement.WorktreePath, retirement.SourceFullRef,
                retirement.RepositoryPath, retirement.TaskId, ct))
        {
            await ReleaseClaimBeforeIntentAsync(retirement, ct);
            return new(false, false, false, "live_owner");
        }

        // Captured after the lease reload. The delegate re-reads at each later destructive step.
        var systemTaskId = retirement.TaskId;
        if (attempt.CommandIntentId is null)
        {
            // CARD-1717 D-1: claim and the live-consumer reads are awaits. Re-read before command start.
            var beforeCommand = await StopLegacyContinuationAsync(retirement, ct);
            if (beforeCommand is not null)
                return new(false, false, false, beforeCommand);
            var commandId = Guid.NewGuid();
            if (!await _commands.TryCommitIntentAsync(attempt.Id, commandId, ct))
                return new(false, false, false, "cleanup_command_slot_spent");
            retirement.CommandIntentId = commandId;
            retirement.CommandStartedAt = UtcNow();
            retirement.State = WorktreeRetirementState.CommandStarted;
            retirement.UpdatedAt = UtcNow();
            await _unitOfWork.SaveAsync(ct);
        }

        // CARD-1717 D-1: intent-after flips inside the intent commit, before TryCommitIntentAsync
        // returns. CommandStarted is already saved, so a later tick can reopen a pass that removed nothing.
        var afterCommand = await StopLegacyContinuationAsync(retirement, ct);
        if (afterCommand is not null)
            return new(false, false, false, afterCommand);

        if (system && retirement.CommandIntentId is Guid intent)
            scope.Command = new(attempt.Id, intent, retirement.ReleasedTaskRevision);
        scope.ReleaseToken = retirement.ConcurrencyToken;
        var request = new WorktreeRemovalRequest(
            WorktreeRemovalPurpose.SettledTask,
            new LandSourceCoordinates(retirement.TaskId, retirement.RepositoryPath, retirement.WorktreePath,
                retirement.SourceFullRef, retirement.TargetFullRef),
            retirement.CommonDirectory, retirement.GitDirectory, retirement.SourceSha,
            retirement.ObservedTargetSha ?? new string('0', 40),
            null, lease, ManagedRoot: ResolveManagedRoot(), RetirementId: retirement.Id,
            HasDeletionIntent: true, CardDoneEndpointId: endpointId,
            LiveAuthorization: system
                ? token => new ValueTask<string?>(StopLegacyContinuationAsync(retirement, token))
                : null,
            // CARD-1708: only the automatic release salvages reflog-only commits before it removes the tree.
            SalvageScope: system ? systemTaskId.ToString("D") : null)
        {
            Retirement = system ? scope : null,
        };
        WorktreeRemoval removed;
        try
        {
            ct.ThrowIfCancellationRequested();
            removed = await _worktrees.TryRemoveAsync(request, ct);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested && ct.IsCancellationRequested)
        {
            removed = new(false, false, false, "repository_lease_required");
        }
        // The journal must survive a contention cancellation. It no longer needs the Git lease.
        if (system) await scope.ReleaseAsync();
        if (system && removed.Residue == "repository_lease_required")
        {
            // Leave the claim and any set-aside receipt intact for the next tick.
            await _commands.RecordComponentAsync(attempt.Id, null, null, null, Yielded, caller);
            return removed;
        }
        if (scope.KeepBranch)
        {
            // Persist the negative branch result together with the unregister. A null result is an unfinished journal.
            await _commands.RecordComponentAsync(attempt.Id, removed.DirectoryGone, removed.Unregistered, removed.BranchDeleted, removed.Residue, caller);
        }
        else
        {
            await _commands.RecordComponentAsync(attempt.Id, removed.DirectoryGone, null, null, removed.Residue, caller);
            await _commands.RecordComponentAsync(attempt.Id, null, removed.Unregistered, null, removed.Residue, caller);
            await _commands.RecordComponentAsync(attempt.Id, null, null, removed.BranchDeleted, removed.Residue, caller);
        }
        return await PersistRemovalOutcomeAsync(retirement, removed, endpointId, system, caller);
    }

    private async Task<WorktreeRemoval> PersistRemovalOutcomeAsync(
        TaskWorktreeRetirement retirement, WorktreeRemoval removed, Guid? endpointId, bool system, CancellationToken ct)
    {
        // Admission can defer finalization. The component journal is already durable, and
        // the tracked row must still reflect the persisted state if the lock is busy.
        // After a claim this request is refused, because the claim's own reservation is still active. That reservation is never
        // released and keeps blocking the path and the branch, so the refusal is expected and not looked at.
        if (removed.IsClean && _admission is not null)
            await _admission.FenceCompletedAsync(retirement, ct);

        retirement.DirectoryRemovedAt = removed.DirectoryGone ? UtcNow() : retirement.DirectoryRemovedAt;
        retirement.RegistrationRemovedAt = removed.Unregistered ? UtcNow() : retirement.RegistrationRemovedAt;
        retirement.BranchRemovedAt = removed.BranchDeleted ? UtcNow() : retirement.BranchRemovedAt;
        retirement.LastReason = removed.Residue;
        if (removed.IsClean)
        {
            retirement.State = WorktreeRetirementState.Complete;
            retirement.RetirementCompletedAt = UtcNow();
        }
        else if (removed.DirectoryGone || removed.Unregistered || removed.BranchDeleted)
            retirement.State = WorktreeRetirementState.Partial;
        else
        {
            retirement.State = WorktreeRetirementState.Refused;
            await ReleaseClaimBeforeIntentAsync(retirement, ct, keepIntent: true);
        }

        // CARD-0604 D-15: the runner-side MIRROR goes with the canonical desktop worktree. Best
        // effort and strictly after it: the mirror holds no work the branch does not, so failing
        // to reach the runner records residue for the operator's sweep and never blocks or
        // reverses the retirement of the thing that actually matters.
        // CARD-0824 S4a T-D-6: a runner CARD-1677 retention owns keeps its mirror (the runner decides).
        // CARD-1717 D-1: the retention read is an await. A system switch that closed skips the mirror delete.
        var systemTaskId = retirement.TaskId;
        if (endpointId is null && !KeepsBranch(retirement) && !await MirrorOwnedByRetentionAsync(systemTaskId, ct)
            && await StopLegacyContinuationAsync(retirement, ct) is null)
            await RemoveRemoteMirrorAsync(systemTaskId,
                // CARD-1717 B-B-1: the task read and the runner description are awaits; the switch is read
                // again after the last of them, immediately before the remove request is sent.
                system ? token => new ValueTask<string?>(StopLegacyContinuationAsync(retirement, token)) : null,
                ct);

        retirement.UpdatedAt = UtcNow();
        retirement.ConcurrencyToken = Guid.NewGuid();
        await _unitOfWork.SaveAsync(ct);
        return removed;
    }

    /// <summary>
    /// CARD-1717 D-1. Admission for <see cref="SystemCallerIdentity"/> only. <paramref name="pace"/> is the
    /// destructive continuation (a retry); filing does not consult the backoff cursor. A missing monitor, an
    /// invalid hot reload, or <c>Enabled=false</c> is <see cref="LegacyReleaseDisabled"/>. The switch is decided
    /// before the cursor, so a disabled policy reports the switch rather than the pace. The switch is read
    /// again after the cursor await, so a flip during that wait still stops the continuation.
    /// </summary>
    private async Task<string?> LegacyReleaseAdmissionAsync(Guid taskId, bool keepBranch, bool pace, CancellationToken ct)
    {
        var blocked = ReadLegacySwitch(keepBranch);
        if (blocked is not null)
            return blocked;
        if (!pace)
            return null;

        var key = DesktopLegacyReleasePolicyService.RetryCursorKey(taskId);
        var cursor = await _store.ReadCursorAsync(key, ct);
        if (cursor?.NotBefore is { } notBefore
            && notBefore > UtcNow()
            && cursor.LastOutcomeKey is { } outcome
            && outcome.StartsWith("retry|", StringComparison.Ordinal))
            return LegacyReleasePaced;
        return ReadLegacySwitch(keepBranch);
    }

    /// <summary>CARD-1717 D-1. The switch as of this instant. Null means the continuation may proceed.</summary>
    private string? ReadLegacySwitch(bool keepBranch)
    {
        if (_legacyRelease is null)
            return LegacyReleaseDisabled;
        var read = DesktopLegacyReleasePolicyService.ReadSettings(_legacyRelease, _logger);
        if (!read.Enabled || read.Settings is null)
            return LegacyReleaseDisabled;
        if (!read.Settings.Execute || (keepBranch && !read.Settings.ExecuteNonCodeRetention))
            return LegacyReleaseExecuteOff;
        return null;
    }

    /// <summary>CARD-1717 D-1. Null for a caller-filed release, or when the system switch still allows the step.</summary>
    private Task<string?> StopLegacyContinuationAsync(TaskWorktreeRetirement retirement, CancellationToken ct) =>
        retirement.CallerIdentity == SystemCallerIdentity
            ? LegacyReleaseAdmissionAsync(retirement.TaskId, KeepsBranch(retirement), pace: true, ct)
            : Task.FromResult<string?>(null);

    /// <summary>
    /// CARD-0824 S4a T-D-6. True when the task's runner is listed in the effective
    /// <c>RunnerWorktreeRetention:Runners</c>, whatever <c>Enabled</c> says: leaving a mirror is the safe direction.
    /// An unreadable setting counts as listed.
    /// </summary>
    public static bool MirrorOwnedByRetention(string? runnerId, IOptionsMonitor<RunnerWorktreeRetentionSettings>? retention)
    {
        if (string.IsNullOrWhiteSpace(runnerId) || retention is null) return false;
        try { return retention.CurrentValue.Runners.Contains(runnerId, StringComparer.Ordinal); }
        catch (OptionsValidationException) { return true; }
    }

    private async Task<bool> MirrorOwnedByRetentionAsync(Guid taskId, CancellationToken ct)
    {
        if (_retention is null) return false;
        var runnerId = await _store.ReadRunnerIdAsync(taskId, ct);
        return MirrorOwnedByRetention(runnerId, _retention);
    }

    private enum Retry { Refuse, Resume, Reopen }

    // Only a matching receipt can continue a moved tree. An intact checkout still
    // requires the CARD-0824 T-D-4 proof before issuing a fresh command.
    private async Task<Retry> ClassifyRetryAsync(TaskWorktreeRetirement retirement, TaskWorktreeRetirementAttempt attempt,
        CancellationToken ct)
    {
        if (attempt.RegistrationRemoved == true || attempt.BranchRemoved == true
            || retirement.DirectoryRemovedAt is not null || retirement.RegistrationRemovedAt is not null
            || retirement.BranchRemovedAt is not null)
            return Retry.Refuse;
        try
        {
            var tree = RepositoryDirectoryShape.Attributes(retirement.WorktreePath);
            var aside = Infrastructure.Git.WorktreeSetAside.SetAsidePath(retirement.WorktreePath);
            var moved = RepositoryDirectoryShape.Attributes(aside) is not null;
            if (tree is null)
            {
                if (retirement.ClaimAttemptId != attempt.Id
                    || retirement.CommandIntentId is not Guid intent || intent != attempt.CommandIntentId
                    || retirement.ReleasedTaskRevision != attempt.ReleasedTaskRevision)
                    return Retry.Refuse;
                if (moved)
                    return Infrastructure.Git.WorktreeSetAside.BelongsTo(retirement.CommonDirectory, retirement.WorktreePath,
                        new(attempt.Id, intent, attempt.ReleasedTaskRevision)) ? Retry.Resume : Retry.Refuse;
            }
            else if (moved) return Retry.Refuse;
            if (attempt.Residue == Yielded) return Retry.Reopen;
            if (tree is { } attributes && (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint)))
                return Retry.Refuse;
            if (_gitIo is null
                || Infrastructure.Git.WorktreeSetAside.Read(retirement.CommonDirectory, retirement.WorktreePath) is not null)
                return Retry.Refuse;
            var registrations = await _gitIo.RegistrationsAsync(retirement.RepositoryPath, ct);
            var registered = registrations.Any(r => PathsEqual(r.Path, retirement.WorktreePath));
            // Deletion clears the receipt before the guarded branch step journals its outcome.
            // One failed origin read can finish that attempt without recording the absent tree.
            if (tree is null)
                return !registered ? Retry.Resume : Retry.Refuse;
            if (!registered) return Retry.Refuse;
            var head = await _gitIo.Open(retirement.WorktreePath).ResolveCommitAsync("HEAD", ct);
            return head is not null && string.Equals(head, retirement.SourceSha, StringComparison.Ordinal)
                ? Retry.Reopen : Retry.Refuse;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Retry.Refuse;
        }
    }

    private async Task<TaskWorktreeRetirementAttempt> ReopenAttemptAsync(TaskWorktreeRetirement retirement,
        TaskWorktreeRetirementAttempt spent, Guid? runId, CancellationToken ct)
    {
        var now = UtcNow();
        spent.FinishedAt = now;
        retirement.ConcurrencyToken = Guid.NewGuid();
        var attempt = new TaskWorktreeRetirementAttempt
        {
            Id = Guid.NewGuid(),
            RetirementId = retirement.Id,
            SweepRunId = runId,
            AttemptNumber = spent.AttemptNumber + 1,
            CreatedAt = now,
            StartedAt = now,
            NotBefore = now,
            ReleasedTaskRevision = retirement.ReleasedTaskRevision,
        };
        _store.AddAttempt(attempt);
        if (retirement.ClaimedAt is not null)
        {
            // The workspace claim survived the refusal (keepIntent); the new attempt inherits it.
            retirement.ClaimAttemptId = attempt.Id;
            retirement.State = WorktreeRetirementState.Claimed;
        }
        else
            retirement.State = WorktreeRetirementState.Released;
        retirement.UpdatedAt = now;
        await _unitOfWork.SaveAsync(ct);
        return attempt;
    }

    private async Task RefuseDesktopReleaseAsync(Guid taskId, CancellationToken ct)
    {
        var task = await _store.ReadTaskAsync(taskId, ct)
            ?? throw new NotFoundException(nameof(AgentTask), taskId.ToString());
        if (DesktopWorkspaceCleanup.Reason(task) is { } reason)
            throw new ConflictException("This task has no releasable desktop checkout.", reason);
    }

    private async Task RemoveRemoteMirrorAsync(Guid taskId, Func<CancellationToken, ValueTask<string?>>? liveAuthorization,
        CancellationToken ct)
    {
        if (_remoteWorkspace is null)
            return;
        var task = await _store.RefreshTaskAsync(taskId, ct);
        if (task is null || string.IsNullOrWhiteSpace(task.RemoteWorktreePath)
            || task.RemoteWorkspaceSlotId is not null && task.RemoteWorkspaceSlotReleasedAt is null)
            return;
        try
        {
            var residue = await _remoteWorkspace.RemoveMirrorAsync(task, ct, liveAuthorization: liveAuthorization);
            task.RemoteWorktreeResidue = residue;
            if (residue is null)
                task.RemoteWorktreePath = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Remote mirror removal failed for task {Task}", taskId);
            task.RemoteWorktreeResidue = task.RemoteWorktreePath;
        }
    }

    private async Task<bool> ClaimAsync(TaskWorktreeRetirement retirement, TaskWorktreeRetirementAttempt attempt, CancellationToken ct)
    {
        if (retirement.State is WorktreeRetirementState.Claimed or WorktreeRetirementState.CommandStarted
            or WorktreeRetirementState.Partial)
            return retirement.ClaimAttemptId == attempt.Id || retirement.ClaimAttemptId is null;

        if (_reservations is not null)
        {
            var claimed = await _reservations.TryClaimRetirementAsync(new(
                WorkspaceReservationKey.For(retirement.WorktreePath, retirement.SourceFullRef, retirement.RepositoryPath),
                WorkspaceReservationKind.Retirement, retirement.TaskId, null, retirement.Id), ct);
            if (!claimed.Accepted) return false;
        }

        retirement.ClaimedAt = UtcNow();
        retirement.ClaimAttemptId = attempt.Id;
        retirement.State = WorktreeRetirementState.Claimed;
        retirement.UpdatedAt = UtcNow();
        await _unitOfWork.SaveAsync(ct);
        return true;
    }

    private async Task ReleaseClaimBeforeIntentAsync(TaskWorktreeRetirement retirement, CancellationToken ct, bool keepIntent = false)
    {
        if (keepIntent || retirement.CommandIntentId is not null) return;
        retirement.ClaimedAt = null;
        retirement.ClaimAttemptId = null;
        retirement.State = WorktreeRetirementState.Released;
        retirement.UpdatedAt = UtcNow();
        await _unitOfWork.SaveAsync(ct);
    }

    private async Task<TaskWorktreeRetirementAttempt> GetOrCreateAttemptAsync(
        TaskWorktreeRetirement retirement, Guid? runId, CancellationToken ct)
    {
        var latest = await _store.FindLatestAttemptAsync(retirement.Id, ct);
        if (latest is not null && latest.FinishedAt is null) return latest;
        if (latest is not null && latest.CommandIntentId is not null)
            return latest;
        var now = UtcNow();
        var attempt = new TaskWorktreeRetirementAttempt
        {
            Id = Guid.NewGuid(),
            RetirementId = retirement.Id,
            SweepRunId = runId,
            AttemptNumber = (latest?.AttemptNumber ?? 0) + 1,
            CreatedAt = now,
            StartedAt = now,
            NotBefore = now,
            ReleasedTaskRevision = retirement.ReleasedTaskRevision,
        };
        _store.AddAttempt(attempt);
        await _unitOfWork.SaveAsync(ct);
        return attempt;
    }

    private void AuthorizeCaller(AgentTaskService.Caller caller, Guid taskId)
    {
        if (caller.Task is null) return;
        if (caller.Task.Id != taskId && caller.Task.RootTaskId != taskId)
            throw new ForbiddenException("A child task token cannot release arbitrary other tasks.", "caller_scope");
        if (caller.Task.Id != taskId && caller.Task.ParentTaskId != taskId)
            throw new ForbiddenException("A child task token cannot release a sibling workspace.", "caller_scope");
    }

    private async Task<RetirementIdentity> RequireUniqueOrdinaryOwnerAsync(AgentTask task, string? destinationFullRef,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(task.WorktreePath) || string.IsNullOrWhiteSpace(task.WorktreeBranch)
            || string.IsNullOrWhiteSpace(task.RepoPath))
            throw new ConflictException("Retirement needs exact recorded worktree coordinates.", "identity_unknown");
        var shortId = DelegationReportFormatter.Short(task.Id);
        var leaf = "card-task-" + shortId;
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(task.WorktreePath));
        if (!name.Equals(leaf, StringComparison.OrdinalIgnoreCase)
            || !DelegateBranchName.IsOwned(task.WorktreeBranch, task.Id))
            throw new ConflictException("Retirement is limited to ordinary card-task leaf worktrees.", "outside_scope");
        var root = ResolveManagedRoot();
        if (!string.IsNullOrWhiteSpace(root) && !DelegationWorkspaceResolver.IsWithinRoot(task.WorktreePath, root))
            throw new ConflictException("Worktree is outside the managed root.", "outside_scope");

        var pathHits = await _store.ListWorkspaceOwnersAsync(ct);
        var owners = pathHits.Where(t =>
                PathsEqual(t.WorktreePath, task.WorktreePath)
                || string.Equals(BranchName(t.WorktreeBranch), BranchName(task.WorktreeBranch), StringComparison.OrdinalIgnoreCase))
            .Select(t => t.Id).Distinct().ToList();
        if (owners.Count != 1 || owners[0] != task.Id)
            throw new ConflictException("Authority requires exactly one full task owner.", "identity_ambiguous");

        var source = FullRef(task.WorktreeBranch);
        var target = FullRef(ChooseTarget(task));
        var destinationRef = destinationFullRef ?? target;
        if (destinationRef != source && destinationRef != target && destinationRef != RescueRef(task.Id))
            throw new ConflictException("The publication ref does not belong to this task.", "remote_unverified");

        var repo = task.RepoPath!;
        string common = task.RepoPath!, gitDir = Path.Combine(task.RepoPath!, ".git");
        if (_gitIo is not null)
        {
            common = await _gitIo.CommonDirectoryAsync(repo, ct);
            var inspect = await _gitIo.InspectAsync(new(task.Id, repo, task.WorktreePath!, source, target), ct);
            if (inspect.Snapshot is not null) gitDir = inspect.Snapshot.GitDirectory;
        }

        var destination = _gitIo is null
            ? new LandingDestination("origin", destinationRef, "")
            : await _gitIo.DestinationAsync(repo, destinationRef, ct);
        return new RetirementIdentity(repo, common, task.WorktreePath!, gitDir, source,
            target, destination.RemoteName, destination.FullRef, destination.Fingerprint);
    }

    private string ChooseTarget(AgentTask task)
    {
        if (!string.IsNullOrWhiteSpace(task.MergeTargetRef)) return task.MergeTargetRef;
        return WorktreeBaseResolver.ChooseConfiguredDefault(null, _git.DefaultBranch);
    }

    private async Task<string> ResolveSourceShaAsync(AgentTask task, string sourceFullRef, CancellationToken ct)
    {
        if (_gitIo is not null)
        {
            try
            {
                if (await _gitIo.Open(task.RepoPath!).ResolveCommitAsync(sourceFullRef, ct) is { } sha) return sha;
            }
            catch (Antiphon.GitApi.GitCommandException) { }
        }

        if (GitObjectId.IsFull(task.WorktreeBaseSha)) return task.WorktreeBaseSha!;
        throw new ConflictException("Source SHA could not be resolved.", "identity_unknown");
    }

    private async Task<bool> ArtifactsRetrievableAsync(AgentTask task, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(task.Result))
        {
            if (!string.IsNullOrWhiteSpace(task.ResultFilePath)
                && InsideTree(task.ResultFilePath, task.WorktreePath)
                && (_reports is null || !await _reports.IsUsableAsync(task.ResultFilePath, task.Result, ct)))
                return false;
        }

        foreach (var path in new[] { task.DeliverablePath, task.DeliverableBundleDir, task.DeliverablePdfPath })
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            if (InsideTree(path, task.WorktreePath) && !File.Exists(path) && !Directory.Exists(path))
                return false;
        }

        return true;
    }

    private static bool HandoffResolved(AgentTask task, IReadOnlyList<WorktreeHandoffDispositionDto> dispositions)
    {
        if (task.NextStage is null && !string.IsNullOrWhiteSpace(task.Result))
            return true;
        if (task.NextStage is null && string.IsNullOrWhiteSpace(task.Result))
            return dispositions.Any(d => d.Kind == WorktreeHandoffDispositionKind.MissingReviewed);
        return dispositions.Any(d => d.NextStage == task.NextStage
            && d.Kind is WorktreeHandoffDispositionKind.Consumed
                or WorktreeHandoffDispositionKind.Superseded
                or WorktreeHandoffDispositionKind.Canceled
            && !string.IsNullOrWhiteSpace(d.Reason));
    }

    private static bool SnapshotsEqual(
        TaskWorktreeRetirement existing, AgentTask task, RetirementIdentity identity, string sourceSha,
        string? reportDigest, IReadOnlyList<WorktreeHandoffDispositionDto> dispositions) =>
        existing.TaskAttempt == task.Attempt
        && existing.ReleasedTaskRevision == task.ConcurrencyToken
        && string.Equals(existing.SourceSha, sourceSha, StringComparison.OrdinalIgnoreCase)
        && existing.DestinationFullRef == identity.DestinationFullRef
        && string.Equals(existing.ReportDigest, reportDigest, StringComparison.OrdinalIgnoreCase)
        && string.Equals(existing.HandoffDispositionJson, JsonSerializer.Serialize(dispositions, JsonOptions), StringComparison.Ordinal)
        && PathsEqual(existing.WorktreePath, identity.WorktreePath);

    private static IReadOnlyList<WorktreeHandoffDispositionDto> ParseDispositions(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<WorktreeHandoffDispositionDto>>(json, JsonOptions)
                ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static WorktreeRetirementDto ToDto(TaskWorktreeRetirement row) => new(
        row.Id, row.TaskId, row.TaskAttempt, row.State, row.ReleasedTaskRevision, row.SourceSha, row.SourceFullRef,
        row.WorktreePath, row.ReleasedAt, row.ClaimedAt, row.CommandStartedAt,
        row.DirectoryRemovedAt is not null, row.RegistrationRemovedAt is not null, row.BranchRemovedAt is not null,
        row.LastReason);

    private static string Digest(string? result) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(result ?? "")));

    private static string FullRef(string? value) => value is null ? "refs/heads/master"
        : value.StartsWith("refs/", StringComparison.Ordinal) ? value : "refs/heads/" + value;

    private static string BranchName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        return value.StartsWith("refs/heads/", StringComparison.Ordinal) ? value["refs/heads/".Length..] : value;
    }

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        return string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static bool InsideTree(string path, string? tree)
    {
        if (string.IsNullOrWhiteSpace(tree)) return false;
        try { return DelegationWorkspaceResolver.IsWithinRoot(path, tree); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { return false; }
    }

    internal string ResolveManagedRoot() => WorktreeRoots.ResolveOrEmpty(_git);

    private DateTime UtcNow() => _clock.GetUtcNow().UtcDateTime;

    private sealed record RetirementIdentity(
        string RepositoryPath, string CommonDirectory, string WorktreePath, string GitDirectory,
        string SourceFullRef, string TargetFullRef, string RemoteName, string DestinationFullRef, string RemoteFingerprint);

    private sealed class NullWorktrees : IWorktreeManager
    {
        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<WorktreeInfo>>([]);
        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) => Task.CompletedTask;
        public Task TouchAsync(string worktreePath, CancellationToken ct) => Task.CompletedTask;
        public Task<int> PruneStaleAsync(CancellationToken ct) => Task.FromResult(0);
    }
}
