using System.Diagnostics;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Settings;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// The deterministic, explicit continuation from a reviewed Worktree branch to a pushed target.
/// It is deliberately separate from settlement merge-back: orchestration tasks retain their
/// current immediate parent-branch behaviour, while a reviewed root waits for this operation.
/// </summary>
public sealed class AgentTaskLandService
{
    private readonly AgentTaskLandingProtocol? _protocol;
    private readonly IRepositoryMutationLease? _leases;
    private readonly ILandExecutionLease? _executionLeases;
    private readonly ILandingGit? _landingGit;
    private readonly IAgentTaskLandStore _store;
    private readonly IUnitOfWork _unit;
    private readonly IRowLocks _locks;
    private readonly ISetBasedWriter _sets;
    private readonly DelegationWorktreeService _worktrees;
    private readonly AgentTaskService _tasks;
    private readonly AgentTaskLandQueue _queue;
    private readonly SessionMessageQueueService _messages;
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _clock;
    private readonly DelegationSettings _settings;
    private readonly ILogger<AgentTaskLandService> _logger;
    private readonly LandDeliveryBoundary _boundary;
    private readonly GitSettings? _gitSettings;
    private readonly WorkspaceUseAdmission? _workspaceUse;
    private readonly RepositoryLeaseWaiters? _leaseWaiters;
    private LandExecutionIdentity? _execution;

    /// <summary>CARD-0672 D-2: the land stood aside at admission for queued dispatches.</summary>
    public const string LeaseYieldedToDispatchCode = "repository_lease_yielded_to_dispatch";

    public AgentTaskLandService(
        IAgentTaskLandStore store,
        IUnitOfWork unit,
        IRowLocks locks,
        ISetBasedWriter sets,
        DelegationWorktreeService worktrees,
        AgentTaskService tasks,
        AgentTaskLandQueue queue,
        SessionMessageQueueService messages,
        IEventBus eventBus,
        TimeProvider clock,
        IOptions<DelegationSettings> settings,
        ILogger<AgentTaskLandService> logger,
        AgentTaskLandingProtocol? protocol = null, IRepositoryMutationLease? leases = null, ILandingGit? landingGit = null,
        LandDeliveryBoundary? boundary = null, IOptions<GitSettings>? gitSettings = null,
        WorkspaceUseAdmission? workspaceUse = null,
        RepositoryLeaseWaiters? leaseWaiters = null, ILandExecutionLease? executionLeases = null)
    {
        _executionLeases = executionLeases ?? (landingGit is null ? null
            : new Infrastructure.Git.LandExecutionLease(landingGit));
        _leaseWaiters = leaseWaiters;
        _workspaceUse = workspaceUse;
        _protocol = protocol;
        _boundary = boundary ?? new LandDeliveryBoundary();
        _leases = leases;
        _landingGit = landingGit;
        _store = store;
        _unit = unit;
        _locks = locks;
        _sets = sets;
        _worktrees = worktrees;
        _tasks = tasks;
        _queue = queue;
        _messages = messages;
        _eventBus = eventBus;
        _clock = clock;
        _settings = settings.Value;
        _logger = logger;
        _gitSettings = gitSettings?.Value;
    }

    internal const string LandNeedsMergeRoleCode = "land_needs_merge_role";

    /// <summary>
    /// CARD-2630 D-1: the 409 text for a re-POST of a merge-role NeedsResolution request. The re-POST has
    /// already closed that request (LandRefused land_needs_merge_role); the text names the documented route
    /// and the fresh land that follows it.
    /// </summary>
    internal static string MergeRoleRepostRefusal(Guid ownerId, string reviewedSha, string targetFullRef)
    {
        const string heads = "refs/heads/";
        var target = targetFullRef.StartsWith(heads, StringComparison.Ordinal) ? targetFullRef[heads.Length..] : targetFullRef;
        return $"This land stopped {AgentTaskLandingProtocol.MergeRoleReason}; re-POSTing the same request cannot resolve it, " +
            $"so the request is now closed (LandRefused {LandNeedsMergeRoleCode}). " +
            $"If the land's merge helper is still running, let it finish first: two merges must not race on {target}. " +
            $"Otherwise publish {reviewedSha} with a Merge-role task dispatched with --start-ref at the {target} tip that runs " +
            $"`git merge {reviewedSha}` and pushes HEAD:refs/heads/{target} (docs/release-gates.md, Merge role). " +
            "That push does not close anything on this owner by itself. " +
            $"Then land again with a fresh request: scripts/antiphon delegate land {ownerId:D} --expected-source-sha {reviewedSha}, " +
            $"which records AlreadyPresent once {reviewedSha} is on {target}.";
    }

    /// <summary>Persist and queue an explicit land request. The endpoint returns before git runs.</summary>
    public async Task<LandRequestResult> RequestAsync(Guid taskId, LandAgentTaskRequest body, CancellationToken ct,
        WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background)
    {
        await using var transaction = await _unit.BeginAsync(ct, joinExisting: false);
        await LockTaskAsync(taskId, ct);
        var task = await _store.FindTaskAsync(taskId, ct)
            ?? throw new NotFoundException(nameof(AgentTask), taskId.ToString());
        await _store.ReloadAsync(task, ct);
        if (task.RepairSourceTaskId is Guid repairOwner)
            throw new ConflictException(
                LandApproval.RepairSourceOwnerRefusal(repairOwner),
                "repair_source_landing_owner_required");
        if (task.Role == AgentTaskRole.Mutation || task.SourceLandingOperationId is not null)
            throw new ConflictException("Mutation snapshots cannot be landed.", "verification_publication_forbidden");
        if (task.Workspace != WorkspaceMode.Worktree)
            throw new ConflictException("Only a Worktree task can be landed.");
        if (body.RecoverReviewedSource && body.AdoptFromTaskId is not null)
            throw new ConflictException("Choose one reviewed recovery source.", "recovery_source_ambiguous");
        var recoveryMode = body.RecoverReviewedSource ? LandRecoveryMode.OwnerReviewedSource
            : body.AdoptFromTaskId is not null ? LandRecoveryMode.AdoptReviewedSource : LandRecoveryMode.None;
        if (recoveryMode != LandRecoveryMode.None && task.Role != AgentTaskRole.Code)
            throw new ConflictException("Reviewed recovery requires a Code landing owner.", "recovery_owner_invalid");
        if (recoveryMode != LandRecoveryMode.None && !LandApproval.RecoveryStatusEligible(task.Status))
            throw new ConflictException("Reviewed recovery requires a Succeeded, Blocked or Failed landing owner.",
                "recovery_owner_ineligible");
        var resumeConflict = recoveryMode == LandRecoveryMode.None
            && task.Status == AgentTaskStatus.Blocked && task.LandRequestedAt is not null
            && task.CurrentLandRequestId is Guid currentId
            && await _store.ResumeConflictPendingAsync(currentId, ct);
        if (recoveryMode == LandRecoveryMode.None && task.Status != AgentTaskStatus.Succeeded && !resumeConflict)
            throw new ConflictException($"Task {DelegationReportFormatter.Short(task.Id)} must have succeeded before it can land." +
                (task.Role == AgentTaskRole.Code && task.Status is AgentTaskStatus.Failed or AgentTaskStatus.Blocked
                    ? " " + LandApproval.ReviewedOwnerRecoveryGuidance(task.Id) : ""));
        WorkspaceReservationSnapshot? admitted = null;
        var committed = false;
        var retiredHelpers = new List<Guid>();
        if (_workspaceUse is not null && WindowsSlotCheckout.LandSourcePath(task) is { Length: > 0 } sourcePath)
        {
            admitted = await _workspaceUse.RequireConsumerAsync(new WorkspaceReservationCommand(
                WorkspaceReservationKey.ForTask(sourcePath, task.WorkingDirectory, task.WorktreeBranch, task.RepoPath),
                WorkspaceReservationKind.Launch, task.Id), ct, admissionWait);
        }

        try
        {
            var shortId = DelegationReportFormatter.Short(task.Id);
            var existing = task.LandRequestedAt is not null ? await EnsureRequestAsync(task, ct) : await GetRequestAsync(task, ct);
            if (_queue.IsActive(taskId) && (task.LandRequestedAt is null
                || existing?.State == LandRequestState.NeedsResolution))
                _queue.Release(taskId);
            if (_queue.IsActive(taskId))
            {
                var requested = task.LandRequestedAt?.ToString("u") ?? "unknown";
                var state = task.LandStartedAt is null
                    ? ", queued"
                    : $", started {task.LandStartedAt:u}, attempt {task.LandAttempt}";
                throw new ConflictException(
                    $"Task {shortId} land is running in this server: requested {requested}{state}. Wait for its outcome event.",
                    "land_running");
            }

            var now = _clock.GetUtcNow().UtcDateTime;
            var filter = ClipFilter(body.Verify);
            // CARD-1995: the override clears every recorded broken target in this transaction, so this
            // land (and any other until a new failure is recorded) builds instead of target_build_broken.
            int? clearedBrokenTargets = body.IgnoreKnownBrokenTarget
                ? await _sets.UpdateAsync<AgentTaskLanding>(
                    o => o.VerificationFailureStep == "build" && o.VerificationFailingProjects != null,
                    [ColumnValue<AgentTaskLanding>.Of(o => o.VerificationFailingProjects, (string?)null)], ct)
                : null;
            if (clearedBrokenTargets is { } cleared)
                _logger.LogInformation("Land request for task {TaskId} ignores known-broken targets; cleared {Count} record(s)",
                    task.Id, cleared);
            await _store.ReloadAsync(task, ct);
            var request = task.LandRequestedAt is not null ? await EnsureRequestAsync(task, ct) : await GetRequestAsync(task, ct);
            var pending = request is { IsPending: true } && task.LandRequestedAt is not null;
            var supersede = pending && request!.State == LandRequestState.NeedsResolution
                && recoveryMode != LandRecoveryMode.None;
            if (pending && !supersede)
            {
                if (recoveryMode != LandRecoveryMode.None || body.AdoptFromTaskId is not null)
                    throw new ConflictException("A live land request cannot change recovery authority.",
                        "land_request_identity_conflict");
                var suppliedSha = LandApproval.NormalizeExpectedSha(body.ExpectedSourceSha, required: false);
                var suppliedEvidence = body.ReviewEvidenceId;
                if (suppliedSha is not null && request!.ExpectedSourceSha is not null && suppliedSha != request.ExpectedSourceSha
                    || suppliedEvidence is not null && request!.ReviewEvidenceId is not null && suppliedEvidence != request.ReviewEvidenceId
                    || body.Verify is not null && filter != request!.VerifyFilter
                    || suppliedSha is not null && request!.ExpectedSourceSha is null
                    || suppliedEvidence is not null && request!.ReviewEvidenceId is null)
                    throw new ConflictException("A pending land request cannot change expected SHA, evidence or filter.",
                        "land_request_identity_conflict");
                if (request!.State == LandRequestState.NeedsResolution)
                {
                    if (request.RecoveryMode != LandRecoveryMode.None)
                        throw new ConflictException("A reviewed recovery conflict requires a new explicit recovery request.",
                            "recovery_requires_explicit_request");
                    // CARD-2630 D-1: the same request can never replace its own merge-role refusal, so a
                    // requeue would run to a fixed-in-advance LandRefused. Close it now as LandRefused
                    // land_needs_merge_role (owner Succeeded, nothing pending) and answer 409 with the route.
                    // Closing, not keeping it pending, leaves every owner role a next step (Review 88c319d6
                    // B-1): a fresh POST is a new request that replaces the refusal, so it records
                    // AlreadyPresent once the reviewed SHA is on the target. Recovery is Code-only.
                    if (request.LandingOperationId is Guid refusedId
                        && await _store.FindLandingUntrackedAsync(refusedId, ct) is { Phase: LandPhase.Refused } refused
                        && refused.LastReason == AgentTaskLandingProtocol.MergeRoleReason)
                    {
                        var refusal = MergeRoleRepostRefusal(task.Id, request.ExpectedSourceSha ?? refused.OriginalSourceSha,
                            refused.TargetFullRef);
                        if (task.Status == AgentTaskStatus.Blocked)
                        {
                            task.Status = AgentTaskStatus.Succeeded;
                            task.FailureReason = null;
                        }
                        await CompleteTerminalLockedAsync(task, request, AgentTaskEventType.LandRefused,
                            $"land refused: {LandNeedsMergeRoleCode}",
                            [$"Landing not confirmed; no cleanup authorized by this result. {LandNeedsMergeRoleCode}"],
                            null, transaction, ct);
                        committed = true;
                        throw new ConflictException(refusal, LandNeedsMergeRoleCode);
                    }
                    request.State = LandRequestState.Queued;
                    LandRequestWriteProvenance.Stamp(request, "admission-resume", _clock);
                    // CARD-2630 D-3: the previous attempt finished (NeedsResolution); it was not interrupted.
                    task.LandStartedAt = null;
                    if (task.Status == AgentTaskStatus.Blocked)
                    {
                        task.Status = AgentTaskStatus.Succeeded;
                        task.FailureReason = null;
                    }
                }
            }
            else
            {
                var published = task.ActiveLandingId is Guid opId
                    ? await _store.FindLandingUntrackedAsync(opId, ct)
                    : null;
                var inherit = published is not null && new AgentTaskLandingState().HasPublication(published);
                if (recoveryMode != LandRecoveryMode.None && published is not null
                    && published.Phase != LandPhase.Refused && !inherit)
                    throw new ConflictException("Resolve the previous unconfirmed publication first.",
                        "publication_unconfirmed");
                var expected = LandApproval.NormalizeExpectedSha(body.ExpectedSourceSha,
                    required: recoveryMode != LandRecoveryMode.None || !inherit);
                if (expected is null && inherit)
                    expected = published!.OriginalSourceSha;
                if (expected is not null && inherit && expected != published!.OriginalSourceSha)
                    throw new ConflictException("Cleanup retry expectedSourceSha does not match the published original.",
                        "land_request_identity_conflict");
                Guid? evidenceId = body.ReviewEvidenceId;
                AgentTask? source = null;
                if (recoveryMode != LandRecoveryMode.None)
                {
                    if (evidenceId is null)
                        throw new ConflictException("Reviewed recovery requires reviewEvidenceId.",
                            "recovery_review_required");
                    if (body.AdoptFromTaskId is Guid sourceId)
                    {
                        if (sourceId == task.Id)
                            throw new ConflictException("A task cannot adopt itself.", "adopt_source_self");
                        source = await _store.FindTaskUntrackedAsync(sourceId, ct)
                            ?? throw new ConflictException("Adoption source task was not found.", "adopt_source_not_found");
                        if (source.RepairSourceTaskId is not null)
                            throw new ConflictException(
                                "A task with RepairSourceTaskId set can never be an adoption source. " +
                                "Dispatch a fresh Code --worktree --start-ref <full-sha> task with no --repair-source " +
                                "that records at least one commit, Final-review that carrier, then land the owner with --from-task.",
                                "adopt_source_invalid");
                        if (!LandApproval.IsRecoverySource(task, source, recoveryMode)
                            || source.RepoPath is null || task.RepoPath is null)
                            throw new ConflictException("Adoption requires a same-card Code worktree or the owner's land-origin Merge worktree.",
                                "adopt_source_invalid");
                        if (!LandApproval.RecoverySourceSettled(source))
                            throw new ConflictException("Adoption source has no settled status.",
                                "adopt_source_not_settled");
                        if (await _store.AnyPendingRequestAsync(source.Id, ct))
                            throw new ConflictException("Adoption source is landing.", "adopt_source_landing");
                        if (_landingGit is not null)
                        {
                            var ownerCommon = await _landingGit.CommonDirectoryAsync(task.RepoPath, ct);
                            var sourceCommon = await _landingGit.CommonDirectoryAsync(source.RepoPath, ct);
                            if (!string.Equals(ownerCommon, sourceCommon,
                                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                                throw new ConflictException("Adoption source is in a different repository.",
                                    "adopt_source_foreign_repository");
                        }
                        else if (!string.Equals(task.RepoPath, source.RepoPath,
                            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                            throw new ConflictException("Adoption source is in a different repository.",
                                "adopt_source_foreign_repository");
                    }
                    source ??= task;
                    await LandApproval.LoadRecoveryEvidenceAsync(_store.Approvals, evidenceId.Value, expected!, source, ct,
                        recoveryMode == LandRecoveryMode.AdoptReviewedSource
                            ? LandApproval.EvidenceIdentity.AdoptionSource
                            : LandApproval.EvidenceIdentity.RecoveryOwner);
                }
                // CARD-0544 D-5: once any Interim work was admitted for this owner, no explicit-caller
                // fallback remains. A cleanup-only retry after confirmed publication needs no new sweep.
                if (!inherit && evidenceId is null && task.RequiresFinalVerificationReview)
                    throw new ConflictException(
                        "This owner had Interim verification; land requires reviewEvidenceId for a Clean Final Review that completed Full scope.",
                        LandApproval.FinalReviewRequiredCode);
                var kind = LandApprovalKind.ExplicitCaller;
                if (evidenceId is { } eid && recoveryMode == LandRecoveryMode.None)
                {
                    var evidence = await LandApproval.LoadUsableEvidenceAsync(_store.Approvals, eid, expected!, task, ct);
                    evidenceId = evidence.Id;
                    kind = LandApprovalKind.ReviewEvidence;
                }
                request = NewRequest(task, now, filter, expected, evidenceId, kind);
                request.RecoveryMode = recoveryMode;
                request.RecoveryOwnerStatus = recoveryMode == LandRecoveryMode.None ? null : task.Status;
                request.RecoverySourceTaskId = recoveryMode == LandRecoveryMode.AdoptReviewedSource ? source!.Id : task.Id;
                request.RecoverySourceFullRef = recoveryMode == LandRecoveryMode.None ? null
                    : source!.WorktreeBranch!.StartsWith("refs/", StringComparison.Ordinal)
                        ? source.WorktreeBranch : "refs/heads/" + source.WorktreeBranch;
                request.RecoveryStartBaseSha = recoveryMode == LandRecoveryMode.AdoptReviewedSource
                    ? source!.WorktreeBaseSha : null;
                request.SupersedesRequestId = supersede ? existing!.Id : null;
                if (recoveryMode != LandRecoveryMode.None) request.ApprovalKind = LandApprovalKind.ReviewEvidence;
                if (supersede)
                {
                    var helpers = await _store.ListLiveMergeHelpersAsync(task.Id, ct);
                    foreach (var helper in helpers)
                    {
                        if (helper.AgentSessionId is Guid sessionId && await _store.CancelHelperSessionLiveAsync(sessionId, ct))
                            throw new ConflictException("A merge helper still owns a live session; cancel it before recovery.",
                                "merge_helper_active");
                        helper.Status = AgentTaskStatus.Canceled;
                        helper.CompletedAt = now;
                        helper.FailureReason = $"Superseded by reviewed land request {request.Id:N}.";
                        helper.ConcurrencyToken = Guid.NewGuid();
                        _store.AddEvent(Event(helper.Id, AgentTaskEventType.Canceled,
                            helper.FailureReason, now));
                        retiredHelpers.Add(helper.Id);
                    }
                    Supersede(existing!, $"{request.Id:N}; reviewed={expected}.",
                        "admission-supersession", now);
                    // The partial unique pending index must see the old row closed before the new insert.
                    await _unit.SaveAsync(ct);
                }
                _store.AddRequest(request);
                task.CurrentLandRequestId = request.Id;
                task.LandRequestedAt = now;
                task.LandStartedAt = null;
                task.LandAttempt = 0;
                var requestedEvent = Event(task.Id, AgentTaskEventType.LandRequested,
                    ApprovalRequestedDetail(filter, expected, evidenceId, clearedBrokenTargets), now);
                requestedEvent.LandRequestId = request.Id;
                _store.AddEvent(requestedEvent);
            }
            task.LandVerifyFilter = request!.VerifyFilter;
            task.ConcurrencyToken = Guid.NewGuid();
            await _unit.SaveAsync(ct);
            await transaction.CommitAsync(ct);
            committed = true;
            if (_workspaceUse is not null)
                foreach (var helperId in retiredHelpers)
                    try { await _workspaceUse.ReleaseTaskConsumersAsync(helperId, CancellationToken.None); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Merge helper {HelperId} reservation release failed", helperId); }
            if (!_boundary.DropWakeup("land-request", request.Id)) _queue.TryEnqueue(taskId, request.VerifyFilter, request.Id);
            await PublishAsync(task, ct);
            return new LandRequestResult(task.Id, pending && !supersede ? "requeued" : "queued", request.Id,
                request.ReplyTo == AgentTaskReplyTo.None ? "not-required" : "tracked");
        }
        catch when (!committed)
        {
            // CARD-0664 D-4: a request refused after admission (land_running, identity conflict,
            // evidence, final review) gives its own Launch row back before the error surfaces.
            if (_workspaceUse is not null)
                await _workspaceUse.ReleaseAsync(admitted, CancellationToken.None);
            throw;
        }
    }

    /// <summary>Queue cleanup-only retry of a confirmed publication. Never publishes.</summary>
    public async Task<LandRequestResult> RequestCleanupRetryAsync(Guid taskId, Guid operationId, Guid? sweepRunId, CancellationToken ct)
        => await RequestCleanupRetryCoreAsync(taskId, operationId, sweepRunId, null, ct);

    /// <summary>
    /// CARD-1446 D-4 (S4c): the Publication lane's terminal state for a refused cleanup retried
    /// <c>WorktreeResidue:MaxCleanupRetries</c> times. Under the task row lock: requires the exact confirmed
    /// active operation with <c>Cleanup == Refused</c> and no pending request; sets <c>Abandoned</c>, keeps
    /// <c>LastReason</c>, and records one <c>LandingCleanup</c> event. The worktree is kept; an explicit
    /// -Land on the task is the retry path (<see cref="RequestCleanupRetryAsync"/> refuses only <c>Complete</c>).
    /// </summary>
    public async Task AbandonCleanupAsync(Guid taskId, Guid operationId, int refusedRetries, CancellationToken ct)
    {
        await using var transaction = await _unit.BeginAsync(ct, joinExisting: false);
        await LockTaskAsync(taskId, ct);
        var task = await _store.FindTaskAsync(taskId, ct)
            ?? throw new NotFoundException(nameof(AgentTask), taskId.ToString());
        var op = await _store.FindLandingTrackedAsync(operationId, ct);
        if (op is null || !op.Active || op.TaskId != taskId || task.ActiveLandingId != op.Id
            || !new AgentTaskLandingState().HasPublication(op) || op.Cleanup != LandCleanupStatus.Refused)
            throw new ConflictException("Cleanup abandonment requires the exact confirmed active operation with a refused cleanup.", "publication_unconfirmed");
        if (await _store.AnyPendingRequestAsync(taskId, ct))
            throw new ConflictException("A pending land request already exists.", "land_request_pending");

        var now = _clock.GetUtcNow().UtcDateTime;
        op.Cleanup = LandCleanupStatus.Abandoned;
        op.UpdatedAt = now;
        op.ConcurrencyToken = Guid.NewGuid();
        var detail = WorktreeCleanupPresentation.Clip(
            $"cleanup abandoned after {refusedRetries} refused retries ({op.LastReason ?? "no reason recorded"}); worktree kept at {op.WorktreePath}; an explicit land retries cleanup",
            WorktreeCleanupPresentation.DetailLimit);
        var abandoned = Event(taskId, AgentTaskEventType.LandingCleanup, detail, now);
        abandoned.LandingOperationId = op.Id;
        abandoned.LandingPublication = op.Publication;
        abandoned.LandingCleanup = op.Cleanup;
        abandoned.LandingMode = op.Mode;
        _store.AddEvent(abandoned);
        await _unit.SaveAsync(ct);
        await transaction.CommitAsync(ct);
    }

    internal async Task<LandRequestResult> RequestCardDoneCleanupRetryAsync(Guid endpointId, Guid? sweepRunId, CancellationToken ct)
    {
        var endpoint = await _store.GetEndpointUntrackedAsync(endpointId, ct);
        if (endpoint.Target.LandingOperationId is not Guid operationId)
            throw new ConflictException("CardDone cleanup requires a bound publication.", "publication_unconfirmed");
        return await RequestCleanupRetryCoreAsync(endpoint.Target.TaskId, operationId, sweepRunId, endpointId, ct);
    }

    private async Task<LandRequestResult> RequestCleanupRetryCoreAsync(Guid taskId, Guid operationId,
        Guid? sweepRunId, Guid? endpointId, CancellationToken ct)
    {
        await using var transaction = await _unit.BeginAsync(ct, joinExisting: false);
        await LockTaskAsync(taskId, ct);
        var task = await _store.FindTaskAsync(taskId, ct)
            ?? throw new NotFoundException(nameof(AgentTask), taskId.ToString());
        var endpoint = endpointId is Guid boundEndpoint
            ? await _store.GetEndpointUntrackedAsync(boundEndpoint, ct) : null;
        if (endpoint is not null && (endpoint.OperationId is null || endpoint.IntentAt is null
            || endpoint.Target.TaskId != taskId || endpoint.Target.LandingOperationId != operationId
            || endpoint.Target.RetirementId is not null || endpoint.State == CardWorktreeCleanupEndpointState.Revoked))
            throw new ConflictException("CardDone intent changed.", "card_done_authority_required");
        if (endpoint?.OperationId is Guid existingId
            && await _store.FindRequestUntrackedAsync(existingId, ct) is { } existing)
        {
            if (!existing.CleanupOnly || existing.RequiredLandingOperationId != operationId || existing.TaskId != taskId)
                throw new ConflictException("CardDone request changed.", "card_done_authority_required");
            await transaction.CommitAsync(ct);
            if (existing.IsPending && !_boundary.DropWakeup("land-request", existing.Id))
                _queue.TryEnqueue(taskId, existing.VerifyFilter, existing.Id);
            return new LandRequestResult(taskId, existing.IsPending ? "queued" : "complete", existing.Id, "not-required");
        }
        var op = await _store.FindLandingUntrackedAsync(operationId, ct);
        if (op is null || !op.Active || op.TaskId != taskId || task.ActiveLandingId != op.Id || !new AgentTaskLandingState().HasPublication(op)
            || op.Cleanup == LandCleanupStatus.Complete)
            throw new ConflictException("Cleanup retry requires the exact confirmed active operation.", "publication_unconfirmed");
        if (await _store.AnyPendingRequestAsync(taskId, ct))
            throw new ConflictException("A pending land request already exists.", "land_request_pending");

        var now = _clock.GetUtcNow().UtcDateTime;
        var request = NewRequest(task, now, task.LandVerifyFilter, op.OriginalSourceSha, op.ReviewEvidenceId,
            LandApprovalKind.InheritedResume);
        if (endpoint?.OperationId is Guid requestId) request.Id = requestId;
        request.CleanupOnly = true;
        request.RequiredLandingOperationId = operationId;
        request.RecoveryMode = op.RecoveryMode;
        request.RecoveryOwnerStatus = op.RecoveryOwnerStatus;
        request.RecoverySourceTaskId = op.RecoverySourceTaskId;
        request.RecoverySourceFullRef = op.RecoverySourceFullRef;
        request.SweepRunId = sweepRunId;
        request.Origin = LandRequestOrigin.ScheduledCleanup;
        request.ReplyTo = AgentTaskReplyTo.None;
        request.ParentSessionId = null;
        _store.AddRequest(request);
        task.CurrentLandRequestId = request.Id;
        task.LandRequestedAt = now;
        task.LandStartedAt = null;
        task.LandAttempt = 0;
        task.ConcurrencyToken = Guid.NewGuid();
        await _unit.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        if (!_boundary.DropWakeup("land-request", request.Id)) _queue.TryEnqueue(taskId, request.VerifyFilter, request.Id);
        return new LandRequestResult(task.Id, "queued", request.Id, "not-required");
    }

    /// <summary>Run one background land request. A Shared-writer hold leaves the request pending.</summary>
    public async Task<LandRunResult> RunAsync(Guid taskId, string? verifyFilter, CancellationToken ct)
        => await RunRequestAsync(taskId, null, verifyFilter, ct);

    public async Task<LandRunResult> RunRequestAsync(Guid taskId, Guid? requestId, string? verifyFilter, CancellationToken ct)
    {
        var task = await _store.FindTaskAsync(taskId, ct);
        if (task is not null && task.RepairSourceTaskId is Guid repairOwner)
            throw new ConflictException(
                LandApproval.RepairSourceOwnerRefusal(repairOwner),
                "repair_source_landing_owner_required");
        if (task is not null && (task.Role == AgentTaskRole.Mutation || task.SourceLandingOperationId is not null))
            throw new ConflictException("Mutation snapshots cannot be landed.", "verification_publication_forbidden");
        if (task is null)
            return LandRunResult.Complete;
        if (task.LandRequestedAt is null)
            return LandRunResult.Complete;
        if (requestId is not null && task.CurrentLandRequestId != requestId)
            return LandRunResult.Complete;
        var request = await EnsureRequestAsync(task, ct);
        try
        {
            return await RunEnsuredRequestAsync(task, request, ct);
        }
        finally
        {
            // CARD-0672 D-2: every return that leaves the request terminal ends its yield entry.
            if (!request.IsPending)
                _leaseWaiters?.EndYield(request.Id);
        }
    }

    private async Task<LandRunResult> RunEnsuredRequestAsync(AgentTask task, AgentTaskLandRequest request, CancellationToken ct)
    {
        if (!request.IsPending) return LandRunResult.Complete;
        await _boundary.ReachedAsync("before-execution", task.Id, request.Id, ct);
        request.LastEvaluatedAt = _clock.GetUtcNow().UtcDateTime;
        if (task.Status == AgentTaskStatus.Blocked && request.RecoveryMode == LandRecoveryMode.None)
            return LandRunResult.Complete;
        if (!LandApproval.RequestStatusEligible(task, request))
        {
            await using var canceled = await _unit.BeginAsync(ct, joinExisting: false);
            await LockTaskAsync(task.Id, ct);
            await _store.ReloadAsync(task, ct);
            await _store.ReloadAsync(request, ct);
            if (task.CurrentLandRequestId != request.Id || !request.IsPending || task.LandRequestedAt is null
                || task.Status == AgentTaskStatus.Blocked && request.RecoveryMode == LandRecoveryMode.None
                || LandApproval.RequestStatusEligible(task, request))
                return LandRunResult.Complete;
            request.State = LandRequestState.Canceled;
            request.IsPending = false;
            request.ReconciliationError = "task_no_longer_eligible";
            LandRequestWriteProvenance.Stamp(request, "admission-cancel", _clock);
            ClearPending(task);
            await _unit.SaveAsync(ct);
            await canceled.CommitAsync(ct);
            await ReleaseLandOwnerAsync(task.Id);
            return LandRunResult.Complete;
        }

        if (task.DesktopWorkspaceKind != DesktopWorkspaceKind.Checkout || task.TaskRefWorkspaceBindingId is not null)
        {
            try { await new TaskWorkspaceContextResolver(_store.WorkspaceContexts, _unit, _locks).ResolveAsync(task, ct); }
            catch (ConflictException ex)
            {
                await RefuseAsync(task, ex.Code!, ct);
                return LandRunResult.Complete;
            }
        }
        if (_protocol is null || _leases is null || _landingGit is null || task.RepoPath is null)
        {
            await RefuseAsync(task, "landing_protocol_unavailable", ct);
            return LandRunResult.Complete;
        }
        // CARD-0672 D-2: dispatch first. While a task refused the lease waits on this repository the
        // land stands aside before it acquires, for at most LandYieldToDispatchMaxSeconds.
        if (await YieldToDispatchAsync(task, request, ct) is { } yielded)
            return yielded;
        await using var executionLease = await _executionLeases!.TryAcquireAsync(task.RepoPath, ct);
        if (executionLease is null)
        {
            await HoldAsync(task, request, "land_execution_busy", null,
                "Another land owns this repository's land worktree and verification artifacts.", ct);
            return LandRunResult.Held;
        }
        var lease = await _leases.TryAcquireAsync(
            task.RepoPath, new RepositoryLeaseOwnerTag(task.Id, RepositoryLeasePurposes.Land), ct);
        if (lease is null)
        {
            await HoldOnBusyLeaseAsync(task, request, ct);
            return LandRunResult.Held;
        }
        await using var ownership = new LandRepositoryLeaseScope(_leases, _landingGit, task.RepoPath,
            new RepositoryLeaseOwnerTag(task.Id, RepositoryLeasePurposes.Land), lease);
        var wall = Stopwatch.StartNew();
        var outcome = "Exception";
        try
        {
            var run = await RunLeasedAsync(task, request, ownership, executionLease, ct);
            outcome = run.ToString();
            await ReleaseLandRefsAsync(task, request, ownership, ct);
            return run;
        }
        finally
        {
            var terminal = _store.FindTrackedTerminal(task.Id, request.Id);
            var profile = ownership.Profile;
            var phases = PhaseSeconds(task.ActiveLandingId is Guid landed
                ? _store.FindTrackedLanding(landed) : null,
                _protocol?.LastResetSeconds);
            _logger.LogInformation(
                "Land git profile task={TaskId} request={RequestId} outcome={Outcome} wallSeconds={WallSeconds} processes={Processes} "
                + "worktreeList={WorktreeList} registrationHits={RegistrationHits} canonicalHits={CanonicalHits} "
                + "inspections={Inspections} remote={Remote} gitSeconds={GitSeconds} "
                + "reset={Reset} rebase={Rebase} verify={Verify} push={Push} canonical={Canonical} cleanup={Cleanup} histogram={Histogram}",
                task.Id, request.Id, terminal is null ? outcome : $"{outcome}/{terminal.Type}",
                Math.Round(wall.Elapsed.TotalSeconds, 2), profile.Processes, profile.WorktreeLists, profile.RegistrationHits,
                profile.CanonicalHits, profile.Inspections, profile.RemoteRoundTrips, Math.Round(profile.GitSeconds, 2),
                phases.Reset, phases.Rebase, phases.Verify, phases.Push, phases.Canonical, phases.Cleanup, profile.DescribeHistogram());
        }
    }

    /// <summary>
    /// CARD-1432 S2 (D-3): once the request is terminal (its result is committed) and while this land still
    /// holds the repository lease, delete the task's land and progress refs. Never changes the land outcome.
    /// </summary>
    private async Task ReleaseLandRefsAsync(AgentTask task, AgentTaskLandRequest request,
        LandRepositoryLeaseScope ownership, CancellationToken ct)
    {
        if (ownership.Held is not { } lease) return;
        // The result is already committed: not even cancellation may turn it into an exception here.
        try
        {
            await _store.ReloadAsync(request, ct);
            if (request.IsPending) return;
            await new LandRefRetention(_store.RefProtection, _store.LandingOperations, _landingGit!, _logger)
                .ReleaseAsync(task, lease, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Land ref retention skipped task={TaskId}", task.Id);
        }
    }

    private async Task<LandRunResult> RunLeasedAsync(AgentTask task, AgentTaskLandRequest request,
        LandRepositoryLeaseScope ownership, IAsyncDisposable executionLease, CancellationToken ct)
    {
        await _store.ReloadAsync(task, ct);
        if (task.LandRequestedAt is null || !LandApproval.RequestStatusEligible(task, request)
            || task.CurrentLandRequestId != request.Id)
            return LandRunResult.Complete;
        await _store.ReloadAsync(request, ct);
        var holder = await FindWriterAsync(task, ownership.Lease.CommonDirectory, ct);
        if (holder is not null)
        {
            await HoldAsync(task, request, "repository_or_source_writer", holder,
                $"Landing waits for repository/source writer {holder.Id:N} ({holder.Status}).", ct);
            return LandRunResult.Held;
        }
        var indexLock = await ProbeAdmissionIndexLockAsync(task, request, ct);
        if (indexLock is not null)
        {
            await HoldAsync(task, request, indexLock.Value.Code, null, indexLock.Value.Detail, ct);
            return LandRunResult.Held;
        }
        await using (var admission = await _unit.BeginAsync(ct, joinExisting: false))
        {
        await LockTaskAsync(task.Id, ct);
        await _store.ReloadAsync(task, ct);
        await _store.ReloadAsync(request, ct);
        if (!request.IsPending || task.CurrentLandRequestId != request.Id
            || !LandApproval.RequestStatusEligible(task, request)
            || task.LandRequestedAt is null || request.State == LandRequestState.NeedsResolution) return LandRunResult.Complete;
        if (task.LandRequestedAt != request.RequestedAt || task.LandAttempt != request.Attempt)
        {
            request.ReconciliationError = "land_request_mirror_disagreement";
            LandRequestWriteProvenance.Stamp(request, "mirror-disagreement", _clock);
            await _unit.SaveAsync(ct); await admission.CommitAsync(ct);
            return LandRunResult.Complete;
        }
        if (request.State == LandRequestState.Held)
        {
            var released = Event(task.Id, AgentTaskEventType.HeldReleased, "Land admitted; hold released.", _clock.GetUtcNow().UtcDateTime);
            released.LandRequestId = request.Id;
            _store.AddEvent(released);
        }
        request.State = LandRequestState.Running;
        LandRequestWriteProvenance.Stamp(request, "start", _clock);
        request.HoldReasonCode = request.HoldDetail = null;
        request.HoldingTaskId = null;
        request.HoldingTaskStatus = null;
        request.HeldSince = null;
        // The durable request is the filter authority. Repair a stale task mirror at admission;
        // a subsequent change while verification runs is rejected before publication.
        task.LandVerifyFilter = request.VerifyFilter;
        if (request.HighestProgress < -1)
        {
            request.HighestProgress = -1;
            request.LastProgressAt = _clock.GetUtcNow().UtcDateTime;
            request.WarningAt = request.ErrorAt = null;
        }
        task.LandStartedAt = _clock.GetUtcNow().UtcDateTime;
        request.StartedAt ??= task.LandStartedAt;
        request.LastAttemptAt = task.LandStartedAt;
        request.Attempt = task.LandAttempt + 1;
        task.LandAttempt += 1;
        task.ConcurrencyToken = Guid.NewGuid();
        await _unit.SaveAsync(ct);
        await admission.CommitAsync(ct);
        }
        _execution = new LandExecutionIdentity(request.Id, request.Attempt);
        // CARD-0672 D-2: admission ends this request's yield budget; a retry of it yields afresh.
        _leaseWaiters?.EndYield(request.Id);
        await _store.ReloadAsync(task, ct);
        await _store.ReloadAsync(request, ct);
        var active = task.ActiveLandingId is Guid operationId
            ? await _store.FindLandingTrackedAsync(operationId, ct)
            : null;
        var published = active is not null && new AgentTaskLandingState().HasPublication(active);
        // Resume unpublished work in the protocol only when this same request already has a
        // durable remote-source snapshot. Missing snapshot (legacy/unpublished) and a replacement
        // request must resolve again; otherwise remote movement is never observed and a retry can
        // inherit null remote fields, which disables every later remote check.
        var resumeExisting = !published && active is not null && active.Phase != LandPhase.Refused
            && active.SchemaVersion is 2 or 3
            && GitObjectId.IsFull(active.SourceRemoteSha)
            && active.SourceRemoteFingerprint is { Length: 64 }
            && GitObjectId.IsFull(active.ReviewedSourceSha)
            && active.ApprovalLandRequestId == request.Id;
        if (request.CleanupOnly)
        {
            if (request.RequiredLandingOperationId is not Guid required
                || active is null || active.Id != required || !published)
            {
                await RefuseAsync(task, "cleanup_only_operation_mismatch", ct);
                return LandRunResult.Complete;
            }
        }
        var state = new AgentTaskLandingState();
        var raceRetries = 0;
        var budget = _settings.LandTargetRaceRetries;
        while (true)
        {
        if (!request.CleanupOnly && !published && !resumeExisting)
        {
            var canResolve = request.SchemaVersion == 2 && GitObjectId.IsFull(request.ExpectedSourceSha);
            if (!canResolve)
            {
                await RefuseAsync(task, FormatSourceRefusal(request, "legacy_review_binding_required"), ct);
                return LandRunResult.Complete;
            }
            try
            {
                var resolved = await new AgentTaskLandSourceResolver(_store.Sources, _store.Requests,
                    _unit, _locks, _landingGit, _leases, _clock,
                    _gitSettings is null ? null : Options.Create(_gitSettings), _protocol.LandWorkspace, _boundary)
                    .ResolveAsync(task, request, ownership.Lease, ct);
                if (resolved.StaleRequest) return LandRunResult.Complete;
                if (resolved.Reason is not null)
                {
                    await RefuseAsync(task, AppendDetail(FormatSourceRefusal(request, resolved.Reason), resolved.Detail), ct);
                    return LandRunResult.Complete;
                }
            }
            catch (LandSourceResolutionConflictException ex)
            {
                await FailRequestAsync(task.Id, request.Id, ex, ct);
                return LandRunResult.Complete;
            }
            await _store.ReloadAsync(task, ct);
            await _store.ReloadAsync(request, ct);
        }
        var result = _leases!.SupportsVerificationWindows
            ? await _protocol.PrepareAsync(task, ownership.Lease, request, ct)
            : await _protocol.RunAsync(task, ownership.Lease, request, ct);
        if (result.Verification is { } ticket)
        {
            await using var window = await _leases!.OpenVerificationWindowAsync(
                ownership.Lease, executionLease, ticket.Identity, ct);
            if (window is null)
            {
                // Legacy test providers cannot release R without a real coordinator.
                result = await _protocol.RunAsync(task, ownership.Lease, request, ct);
            }
            else
            {
                await ownership.ReleaseAsync(); // End the cache scope before closing the real R handle.
                _leaseWaiters?.SignalReady(force: true);
                _logger.LogInformation(
                    "Land verification window released R task={TaskId} request={RequestId} attempt={Attempt} operation={OperationId} window={WindowId}; L retained",
                    task.Id, request.Id, request.Attempt, ticket.Identity.OperationId, window.Id);
                LandingVerification verification;
                try { verification = await _protocol.VerifyPreparedAsync(ticket, window.Id, ct); }
                finally { await window.DisposeAsync(); }
                // The verifier has joined its children and released B. No transaction spans
                // this gap, and reacquisition polls never increment the durable land attempt.
                await ownership.ReacquireAsync(ct);
                ownership.BeginReadScope();
                await _store.ReloadAsync(task, ct);
                await _store.ReloadAsync(request, ct);
                _logger.LogInformation(
                    "Land verification window reacquired R task={TaskId} request={RequestId} attempt={Attempt} operation={OperationId} window={WindowId}",
                    task.Id, request.Id, request.Attempt, ticket.Identity.OperationId, window.Id);
                if (await FindWriterAsync(task, ownership.Lease.CommonDirectory, ct) is { } writer)
                {
                    await HoldAsync(task, request, "repository_or_source_writer", writer,
                        "A repository/source writer appeared during verification; this result is not publication authority.", ct);
                    return LandRunResult.Held;
                }
                result = await _protocol.ResumeAsync(task, ownership.Lease, request, ticket, verification, ct);
            }
        }
        if (result.Conflicts.Count > 0)
        {
            await using var transaction = await _unit.BeginAsync(ct, joinExisting: false);
            await LockTaskAsync(task.Id, ct);
            await _store.ReloadAsync(task, ct);
            await _store.ReloadAsync(request, ct);
            if (task.CurrentLandRequestId != request.Id || !request.IsPending || request.State == LandRequestState.NeedsResolution)
                return LandRunResult.Complete;
            var regenDetail = result.Detail is string detail
                && (detail.StartsWith(DerivedImpactIndexRegen.FailurePrefix, StringComparison.Ordinal)
                    || detail.StartsWith(DerivedImpactIndexRegen.UnavailablePrefix, StringComparison.Ordinal))
                ? detail : null;
            if (request.RecoveryMode == LandRecoveryMode.None)
            {
                task.Status = AgentTaskStatus.Blocked;
                // CARD-2723 A-4: a failed regeneration says what failed.
                task.FailureReason = regenDetail is null
                    ? "Landing rebase conflicted."
                    : $"Landing could not regenerate {DerivedImpactIndexRegen.RelativePath} ({regenDetail}).";
            }
            // A plain rebase would flatten a merge branch or skip the reverted patch again.
            var landing = result.Operation;
            var landGoal = result.IsReapplyConflict || result.Reason == AgentTaskLandingProtocol.MergeRoleReason
                ? LandResolverGoal.MergeReviewedTip : LandResolverGoal.RebaseOntoTarget;
            var reviewedSha = GitObjectId.IsFull(landing?.ReviewedSourceSha) ? landing!.ReviewedSourceSha : landing?.OriginalSourceSha;
            var helper = await _tasks.CreateMergeTaskAsync(task, result.Conflicts, ct,
                task.MergeTargetRef ?? "master", landing?.SourceRemoteSha, landGoal,
                landGoal == LandResolverGoal.MergeReviewedTip ? landing?.TargetBeforeSha : reviewedSha,
                reviewedSha, landing?.TargetBeforeSha);
            var stageBudget = regenDetail is null
                ? StageOutcome.DetailMaxLength
                : StageOutcome.DetailMaxLength - ("; ".Length + regenDetail.Length);
            var stageSummary = AgentTaskLandingProtocol.ConflictFileSummary(result.Conflicts, stageBudget);
            Record(task, OrchestrationStage.Rebase, StageOutcomeKind.Found, DurationSeconds(result.Operation, OrchestrationStage.Rebase),
                regenDetail is null ? stageSummary : Clip(AppendDetail(stageSummary, regenDetail)),
                helper is null ? "merge task cap reached" : DelegationReportFormatter.Short(helper.Id));
            var eventSummary = AgentTaskLandingProtocol.ConflictFileSummary(result.Conflicts);
            // Merge-role guidance already includes the bounded path list.
            var conflictDetail = regenDetail is null
                ? result.Detail ?? eventSummary : AppendDetail(eventSummary, regenDetail);
            var conflictEvent = Event(task.Id, AgentTaskEventType.Conflicted, conflictDetail, _clock.GetUtcNow().UtcDateTime);
            SetLandingEvidence(conflictEvent, result.Operation);
            conflictEvent.LandRequestId = request.Id;
            request.State = LandRequestState.NeedsResolution;
            LandRequestWriteProvenance.Stamp(request, "needs-resolution", _clock);
            request.LandingOperationId = result.Operation?.Id;
            _store.AddEvent(conflictEvent);
            AddNotification(task, request, conflictEvent, LandNotificationKind.Conflict);
            await _unit.SaveAsync(ct);
            await transaction.CommitAsync(ct);
            await PublishAsync(task, ct);
            return LandRunResult.Complete;
        }
        var op = result.Operation;
        if (!result.Published)
        {
            if (op?.RebasedSourceSha is not null && op.Mode != LandOperationMode.CleanupRetry)
                Record(task, OrchestrationStage.Rebase, RebaseOutcome(op), DurationSeconds(op, OrchestrationStage.Rebase));
            if (result.Reason == "client_lint_infrastructure")
                Record(task, OrchestrationStage.Verify, StageOutcomeKind.Failed, DurationSeconds(op, OrchestrationStage.Verify),
                    result.Detail ?? result.Reason, task.WorktreePath);
            else if (result.Reason is "verification_failed" or "target_build_broken" or "build_target_unresolved")
            {
                var verifyDetail = op?.VerificationFailureStep is { Length: > 0 } step
                    ? step + " failed\n" + (op.VerificationFailureOutput ?? "")
                    : "build failed or selected tests failed";
                Record(task, OrchestrationStage.Verify, StageOutcomeKind.Found, DurationSeconds(op, OrchestrationStage.Verify), verifyDetail, task.WorktreePath);
            }
            if (op?.VerifiedAt is not null)
                Record(task, OrchestrationStage.Verify, op.VerificationPassed ? StageOutcomeKind.Clean : StageOutcomeKind.Skipped,
                    DurationSeconds(op, OrchestrationStage.Verify), VerifyDetail(op, "verification passed"));
            if (op is not null && state.IsTargetRaceRefusal(op) && raceRetries < budget)
            {
                raceRetries++;
                if (!await WriteRaceRetryAsync(task, request, op, raceRetries, budget, result.Detail, ct))
                    return LandRunResult.Complete;
                await _store.ReloadAsync(task, ct);
                await _store.ReloadAsync(request, ct);
                resumeExisting = false;
                published = false;
                continue;
            }
            var reason = result.Reason ?? "publication_unconfirmed";
            var detail = reason == "remote_changed_before_push" && GitObjectId.IsFull(result.Detail) ? null : result.Detail;
            var line = raceRetries > 0 && op is not null && state.IsTargetRaceRefusal(op)
                ? $"{reason}; after {raceRetries} automatic rebases (Delegation:LandTargetRaceRetries={budget}); run land again"
                : AppendDetail(reason, detail);
            if (op is { Phase: LandPhase.PushStarted } && reason is
                "source_remote_changed" or "source_remote_missing" or "source_remote_unreadable" or
                "source_changed" or "remote_fetch_failed" or "remote_ancestry_error")
                line = AppendDetail(line, "Publication is unconfirmed. Inspect the saved target for the verified commit before retrying; if it is absent, obtain a new Review of the intended source and submit a new land request for that exact SHA.");
            await RefuseAsync(task, line, ct);
            return LandRunResult.Complete;
        }
        if (op!.Mode != LandOperationMode.CleanupRetry)
        {
            Record(task, OrchestrationStage.Rebase, RebaseOutcome(op), DurationSeconds(op, OrchestrationStage.Rebase));
            Record(task, OrchestrationStage.Verify, op.VerificationPassed ? StageOutcomeKind.Clean : StageOutcomeKind.Skipped,
                DurationSeconds(op, OrchestrationStage.Verify), VerifyDetail(op, "build OK; selected verification passed"));
        }
        Record(task, OrchestrationStage.Cleanup,
            op.Cleanup == LandCleanupStatus.Complete ? StageOutcomeKind.Clean : StageOutcomeKind.Failed,
            DurationSeconds(op, OrchestrationStage.Cleanup), AppendDetail(result.Reason ?? "cleanup complete", result.Detail));
        var type = TerminalType(op);
        var (siblings, warnings) = await CollectUnlandedSiblingsAsync(task, op.RepositoryPath, ct, op.VerifiedSourceSha);
        var marker = UnlandedMarker(siblings);
        if (CanonicalWarning(op) is { } canonical) warnings = [.. warnings, canonical];
        await SettleLandedAsync(task, type, AppendUnlandedMarker(FormatOutcome(op, result.Detail), marker),
            warnings, siblings, ct, result.Detail);
        return LandRunResult.Complete;
        }
    }

    /// <summary>CARD-0711: one warning and a restarted progress clock, in the same transaction as the refused operation.</summary>
    private async Task<bool> WriteRaceRetryAsync(AgentTask task, AgentTaskLandRequest request, AgentTaskLanding op,
        int retry, int budget, string? observedTip, CancellationToken ct)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var warning = Event(task.Id, AgentTaskEventType.Warning,
            $"Land raced with a push to {op.RemoteName}:{op.DestinationFullRef} (retry {retry} of {budget}): the target moved from "
            + $"{ShortSha(op.RemoteBeforeSha ?? op.TargetBeforeSha)} to {ShortSha(observedTip)} after the candidate "
            + $"{ShortSha(op.VerifiedSourceSha ?? op.RebasedSourceSha ?? op.OriginalSourceSha)} was verified; rebasing "
            + $"{ShortSha(op.ReviewedSourceSha ?? op.OriginalSourceSha)} onto the new tip.", now);
        warning.LandRequestId = request.Id;
        warning.LandingOperationId = op.Id;
        await using var transaction = await _unit.BeginAsync(ct, joinExisting: false);
        await LockTaskAsync(task.Id, ct);
        await _store.ReloadAsync(task, ct);
        await _store.ReloadAsync(request, ct);
        if (task.CurrentLandRequestId != request.Id || !request.IsPending) return false;
        request.HighestProgress = -1;
        request.LastProgressAt = now;
        request.WarningAt = request.ErrorAt = null;
        LandRequestWriteProvenance.Stamp(request, "target-race-retry", _clock);
        _store.AddEvent(warning);
        await _unit.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private static string ShortSha(string? sha) => sha is { Length: >= 8 } ? sha[..8] : "unknown";

    internal static string FormatOutcome(AgentTaskLanding op, string? cleanupDetail = null) =>
        $"{(op.Publication == LandPublicationOutcome.AlreadyPresent ? "already present" : "landed")} operation={op.Id:N} mode={op.Mode} "
        + $"source={op.OriginalSourceSha} reviewed={op.ReviewedSourceSha ?? op.OriginalSourceSha} verified={op.VerifiedSourceSha} -> {op.RemoteName}:{op.DestinationFullRef}; "
        + $"remote={op.ObservedRemoteTargetSha} confirmed at {op.RemoteConfirmedAt:O}; "
        + (op.PushStartedAt is null ? "no push attempted; " : $"push exit={op.PushExitCode?.ToString() ?? "unknown"}; ")
        + $"cleanup={op.Cleanup}" + (op.LastReason is null ? "" : $": {op.LastReason}")
        + (op.DesktopCleanupDisposition == DesktopCleanupDisposition.NotRequired
            ? $"; desktop=NotRequired workspace={op.SourceDesktopWorkspaceKind} binding={op.SourceTaskRefWorkspaceBindingId:D}" : "")
        + (op.RecoveryMode == LandRecoveryMode.None ? "" : $"; recovery={op.RecoveryMode} "
            + $"source-task={op.RecoverySourceTaskId:N} source-ref={op.RecoverySourceFullRef} "
            + $"owner-status={op.RecoveryOwnerStatus} local-before={op.RecoveryLocalBeforeSha} "
            + $"remote-before={op.RecoveryOwnerRemoteBeforeSha} remote-after={op.RecoveryOwnerRemoteAfterSha} "
            + $"relationship={op.RecoveryRelationship} review={op.ReviewEvidenceId:N} "
            + $"supersedes={op.SupersedesRequestId:N}")
        + (string.IsNullOrEmpty(cleanupDetail) ? "" : $"; {cleanupDetail}")
        + (CanonicalOutcome(op) is { } canonical ? $"; canonical={canonical}" : "");

    /// <summary>CARD-0688 D-4: <c>advanced</c>, <c>already</c> or the residue reason; null before the step ran.</summary>
    internal static string? CanonicalOutcome(AgentTaskLanding op) =>
        op.CanonicalAdvanceReason
        ?? (op.CanonicalAdvancedAt is null ? null
            : op.SchemaVersion == 3 && op.LocalTargetAfterSha is not null && op.LocalTargetAfterSha == op.VerifiedSourceSha
                ? "advanced" : "already");

    /// <summary>A published land whose canonical checkout did not advance is landed with residue (D-4).</summary>
    internal static AgentTaskEventType TerminalType(AgentTaskLanding op) =>
        op.Publication == LandPublicationOutcome.AlreadyPresent ? AgentTaskEventType.AlreadyPresent
        : op.Cleanup == LandCleanupStatus.Complete && op.CanonicalAdvanceReason is null ? AgentTaskEventType.Landed
        : AgentTaskEventType.LandedWithResidue;

    internal static string? CanonicalWarning(AgentTaskLanding op) => op.CanonicalAdvanceReason is not { } reason ? null
        : $"Published {op.VerifiedSourceSha} to {op.RemoteName}:{op.DestinationFullRef}, but the canonical checkout "
          + $"{op.TargetCheckoutPath ?? op.RepositoryPath} was not fast-forwarded ({reason}). Fix it there with `git pull --rebase`, "
          + "then restart with scripts/antiphon restart-apphost (CARD-0358 runbook). Publication is unaffected.";

    internal static string FormatSourceRefusal(AgentTaskLandRequest request, string reason) =>
        LandFailureDiagnostic.AppendInspection(
            $"{reason} expected={request.ExpectedSourceSha ?? "null"} local={request.LocalBeforeSha ?? "null"} "
            + $"remote={request.RemoteSourceSha ?? "null"} candidate={request.CandidateSourceSha ?? "null"}",
            request);

    internal static string AppendDetail(string reason, string? detail) =>
        string.IsNullOrEmpty(detail) ? reason : reason + "; " + detail;

    /// <summary>
    /// CARD-0543 V-11s / CARD-0688 D-10: probe the source worktree when its directory still exists (cleanup
    /// still mutates it), the land worktree when it exists, and the main checkout only when
    /// <c>&lt;common&gt;/HEAD</c> names the merge target. Ordinary admission does not list registrations:
    /// only a published plain replacement with a source path error needs a live listing. It may reach
    /// guarded cleanup's refusal, never acquire deletion authority here. A missing source directory is not a lock: cleanup never clears
    /// <see cref="AgentTask.WorktreePath"/>, and probing it would turn <c>index_lock_path_error</c> into a
    /// permanent <c>git_index_lock_held</c> hold. A common-directory lookup failure falls back to RepoPath.
    /// </summary>
    private async Task<(string Code, string Detail)?> ProbeAdmissionIndexLockAsync(AgentTask task,
        AgentTaskLandRequest request, CancellationToken ct)
    {
        if (_landingGit is null || task.RepoPath is null)
            return null;
        if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.Checkout && WindowsSlotCheckout.LandSourcePath(task) is { } sourcePath
            && await ProbeCheckoutIndexLockAsync(sourcePath, ct) is { } source)
        {
            if (source.Reason != GitIndexLock.PathErrorReason
                || !await IsPublishedPlainReplacementAsync(task, request, ct))
                return (source.Code, source.Detail);
        }

        string? land = null, rebase = null, targetCheckout = null;
        try
        {
            var common = await _landingGit.CommonDirectoryAsync(task.RepoPath, ct);
            land = _protocol?.LandWorkspace?.PathFor(common);
            if (land is not null && !request.CleanupOnly) rebase = ILandWorkspace.RebasePathFor(land);
            // Only a real worktree can hold a lock; a foreign directory there is EnsureAsync's named refusal,
            // never a permanent index_lock_path_error hold.
            if (land is not null && !Path.Exists(Path.Combine(land, ".git"))) land = null;
            if (rebase is not null && !Path.Exists(Path.Combine(rebase, ".git"))) rebase = null;
            var targetRef = FullRef(task.MergeTargetRef ?? "master");
            var main = Infrastructure.Git.LandingHeadFiles.Scan(common).First(h => h.IsMain);
            if (main.SymbolicRef == targetRef) targetCheckout = main.WorktreePath ?? task.RepoPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            targetCheckout = task.RepoPath;
        }

        foreach (var checkout in new[] { land, rebase, targetCheckout })
        {
            if (checkout is null || GitIndexLock.PathsEqual(checkout, task.WorktreePath)) continue;
            if (await ProbeCheckoutIndexLockAsync(checkout, ct) is { } hit) return (hit.Code, hit.Detail);
        }
        return null;
    }

    private async Task<bool> IsPublishedPlainReplacementAsync(AgentTask task, AgentTaskLandRequest request,
        CancellationToken ct)
    {
        if (task.ActiveLandingId is not Guid operationId || task.RepoPath is null
            || task.WorktreePath is null || task.WorktreeBranch is null)
            return false;
        var operation = await _store.FindLandingUntrackedAsync(operationId, ct);
        if (operation is null || !operation.Active || operation.TaskId != task.Id
            || !new AgentTaskLandingState().HasPublication(operation)
            || request.CleanupOnly && request.RequiredLandingOperationId != operation.Id)
            return false;
        try
        {
            if (!GitIndexLock.PathsEqual(operation.RepositoryPath, task.RepoPath)
                || !GitIndexLock.PathsEqual(operation.WorktreePath, task.WorktreePath)
                || operation.SourceFullRef != FullRef(task.WorktreeBranch)
                || operation.TargetFullRef != FullRef(task.MergeTargetRef ?? "master")
                || !GitIndexLock.PathsEqual(operation.CommonDirectory,
                    await _landingGit!.CommonDirectoryAsync(task.RepoPath, ct)))
                return false;
            var attributes = File.GetAttributes(task.WorktreePath);
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0
                || !GitIndexLock.PathsEqual(await _landingGit!.CanonicalDirectoryAsync(task.WorktreePath, ct), operation.WorktreePath))
                return false;
            // Only a missing entry is evidence of absence. Exists() also returns false on I/O failures.
            try
            {
                File.GetAttributes(Path.Combine(task.WorktreePath, ".git"));
                return false;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            var registrations = await _landingGit.LiveRegistrationsAsync(task.RepoPath, ct);
            foreach (var registration in registrations)
            {
                if (GitIndexLock.PathsEqual(registration.Path, task.WorktreePath)
                    || GitIndexLock.PathsEqual(await _landingGit.CanonicalDirectoryAsync(registration.Path, ct), operation.WorktreePath))
                    return false;
            }
            // An absent parent during the .git observation or a changed directory is not proof.
            attributes = File.GetAttributes(task.WorktreePath);
            return (attributes & FileAttributes.Directory) != 0 && (attributes & FileAttributes.ReparsePoint) == 0
                && GitIndexLock.PathsEqual(await _landingGit.CanonicalDirectoryAsync(task.WorktreePath, ct), operation.WorktreePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or TimeoutException)
        {
            return false;
        }
    }

    private async Task<(string Code, string Detail, string? Reason)?> ProbeCheckoutIndexLockAsync(string checkout, CancellationToken ct)
    {
        if (!Directory.Exists(checkout))
            return null;
        var observation = await _landingGit!.InspectIndexLockAsync(checkout, ct);
        if (!Directory.Exists(checkout))
            return null;
        var refusal = GitIndexLock.Refusal(observation, GitIndexLock.StaleAfter(_gitSettings?.IndexLockStaleAfterSeconds),
            _clock.GetUtcNow().UtcDateTime);
        return refusal is { } hit ? (hit.Code, hit.Detail, observation.Reason) : null;
    }

    private static StageOutcomeKind RebaseOutcome(AgentTaskLanding op) =>
        op.RebasedSourceSha is null || AgentTaskLandingState.IsDirectPreparation(op)
            ? StageOutcomeKind.Skipped : StageOutcomeKind.Clean;

    private static string FullRef(string branch) =>
        branch.StartsWith("refs/", StringComparison.Ordinal) ? branch : "refs/heads/" + branch;

    private async Task<AgentTask?> FindWriterAsync(AgentTask task, string common, CancellationToken ct)
    {
        var taskPath = WindowsSlotCheckout.LandSourcePath(task);
        var candidates = await _store.ListWriterCandidatesAsync(task.Id, ct);
        foreach (var candidate in candidates)
        {
            if (candidate.Workspace == WorkspaceMode.Shared && candidate.Role == AgentTaskRole.Merge
                && !await IsLiveMergeHelperAsync(candidate, ct)) continue;
            var sourcePath = candidate.WorktreePath ?? candidate.WorkingDirectory;
            if (taskPath is not null && string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(taskPath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return candidate;
            if (taskPath is not null && Directory.Exists(taskPath) && Directory.Exists(sourcePath))
            {
                try
                {
                    if (string.Equals(await _landingGit!.CanonicalDirectoryAsync(taskPath, ct),
                        await _landingGit.CanonicalDirectoryAsync(sourcePath, ct),
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return candidate;
                }
                catch (IOException) { return candidate; }
            }
            if (candidate.Workspace != WorkspaceMode.Shared) continue;
            try
            {
                if (string.Equals(await _landingGit!.CommonDirectoryAsync(candidate.RepoPath ?? candidate.WorkingDirectory, ct), common,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return candidate;
            }
            catch (IOException) { return candidate; } // An inaccessible active writer cannot prove disjoint ownership.
        }
        return null;
    }

    private async Task<bool> IsLiveMergeHelperAsync(AgentTask candidate, CancellationToken ct)
    {
        if (candidate.AgentSessionId is not Guid sessionId) return false;
        var live = await _store.MergeHelperSessionLiveAsync(sessionId, ct);
        return live && await _store.HasUserPromptAsync(sessionId, ct);
    }

    private async Task SettleLandedAsync(
        AgentTask task,
        AgentTaskEventType type,
        string outcome,
        IReadOnlyList<string> warnings,
        IReadOnlyList<string>? unlandedSiblings,
        CancellationToken ct,
        string? cleanupDetail = null)
    {
        var expectedRequest = task.CurrentLandRequestId;
        await using var transaction = await _unit.BeginAsync(ct, joinExisting: false);
        await LockTaskAsync(task.Id, ct);
        await _store.ReloadAsync(task, ct);
        if (task.CurrentLandRequestId != expectedRequest) return;
        var request = await EnsureRequestAsync(task, ct);
        await _store.ReloadAsync(request, ct);
        if (request.TerminalEventId is not null) return;
        await CompleteTerminalLockedAsync(task, request, type, outcome, warnings, unlandedSiblings, transaction, ct, cleanupDetail);
    }

    private static string AppendUnlandedMarker(string outcome, string? marker) =>
        marker is null ? outcome : $"{outcome}, {marker}";

    /// <summary>The landed-event marker for the sibling tokens; null when nothing is unlanded.</summary>
    internal static string? UnlandedMarker(IReadOnlyList<string> siblings) =>
        siblings.Count == 0 ? null : $"unlanded-sibling={string.Join(",", siblings)}";

    /// <summary>
    /// Same-card kept Worktree branches whose committed work is proven absent from the rebased
    /// HEAD. Merge ranges and failed observations are reported as unknown, never stranded.
    /// Internal so the stage-outcome component rows call it as a typed seam (CARD-0567).
    /// </summary>
    internal async Task<(IReadOnlyList<string> Siblings, IReadOnlyList<string> Warnings)> CollectUnlandedSiblingsAsync(
        AgentTask task, string rebasedHeadRepo, CancellationToken ct, string? verifiedSha = null)
    {
        if (task.CardId is null || task.RepoPath is null || !Directory.Exists(rebasedHeadRepo))
            return ([], []);

        var siblings = await _store.ListSiblingWorktreesAsync(task, ct);
        if (siblings.Count == 0)
            return ([], []);

        var cardIdentifier = await _store.ReadCardIdentifierAsync(task.CardId.Value, ct) ?? "the card";

        var tokens = new List<string>();
        var warnings = new List<string>();
        var siblingIds = siblings.Select(s => s.Id).ToArray();
        var completedIds = await _store.ListCompletedSiblingIdsAsync(siblingIds, ct);
        var completed = completedIds.ToHashSet();
        var pendingSiblings = siblings.Where(s => !completed.Contains(s.Id))
            .OrderBy(s => s.Id).ToArray();
        var candidateLimit = Math.Max(1, _gitSettings?.WorktreeBaseMaxCandidates ?? 16);
        if (pendingSiblings.Length > candidateLimit)
            warnings.Add($"{cardIdentifier}: sibling inspection incomplete: candidate_limit "
                + $"({pendingSiblings.Length} total, {candidateLimit} inspected). Inspect remaining branches separately.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Max(1,
            _gitSettings?.WorktreeBaseInspectionTimeoutSeconds
            ?? GitSettings.DefaultWorktreeBaseInspectionTimeoutSeconds)));
        string? landingCommon = null;
        if (_landingGit is not null)
        {
            try { landingCommon = await _landingGit.CommonDirectoryAsync(rebasedHeadRepo, deadline.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                warnings.Add($"{cardIdentifier}: sibling inspection unknown (inspection_timeout).");
                return ([], warnings);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warnings.Add($"{cardIdentifier}: sibling repository inspection unknown ({ex.GetType().Name}).");
                return ([], warnings);
            }
        }
        foreach (var sibling in pendingSiblings.Take(candidateLimit))
        {
            if (deadline.IsCancellationRequested)
            {
                ct.ThrowIfCancellationRequested();
                warnings.Add($"{cardIdentifier}: sibling inspection incomplete (inspection_timeout).");
                break;
            }
            var branch = sibling.WorktreeBranch!;
            if (landingCommon is not null)
            {
                try
                {
                    var candidateRepository = sibling.RepoPath is { } original && Directory.Exists(original)
                        ? original : sibling.WorktreePath ?? string.Empty;
                    var candidateCommon = await _landingGit!.CommonDirectoryAsync(
                        candidateRepository, deadline.Token);
                    if (!string.Equals(landingCommon, candidateCommon,
                            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                        continue;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    warnings.Add($"{cardIdentifier}: sibling inspection incomplete (inspection_timeout).");
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    warnings.Add($"{cardIdentifier}'s kept branch {branch} (task {DelegationReportFormatter.Short(sibling.Id)}) "
                        + $"inspection unknown: repository identity ({ex.GetType().Name}).");
                    continue;
                }
            }
            else if (!DelegationWorktreeService.SharesRepo(task.RepoPath, sibling.RepoPath)
                     && !DelegationWorktreeService.SharesRepo(task.RepoPath, sibling.WorktreePath))
                continue;
            DelegationWorktreeService.CommitContainmentObservation observation;
            try
            {
                if (!await _worktrees.KeptBranchExistsAsync(task.RepoPath, branch, deadline.Token))
                    continue;
                observation = await _worktrees.ObserveContainmentAsync(
                    rebasedHeadRepo, branch, verifiedSha ?? "HEAD", deadline.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                warnings.Add($"{cardIdentifier}: sibling inspection incomplete (inspection_timeout).");
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warnings.Add($"{cardIdentifier}'s kept branch {branch} (task {DelegationReportFormatter.Short(sibling.Id)}) "
                    + $"inspection unknown: {ex.GetType().Name}.");
                continue;
            }
            if (observation.Result == DelegationWorktreeService.CommitContainment.Contained)
                continue;

            if (observation.Result == DelegationWorktreeService.CommitContainment.Unknown)
            {
                warnings.Add($"{cardIdentifier}'s kept branch {branch} (task {DelegationReportFormatter.Short(sibling.Id)}) "
                    + $"inspection unknown: {observation.Reason}. Inspect before selecting another source.");
                continue;
            }

            var shortId = DelegationReportFormatter.Short(sibling.Id);
            tokens.Add($"{shortId}:{branch}");
            warnings.Add(
                $"{cardIdentifier}'s kept branch {branch} (task {shortId}) has committed work absent from the rebased HEAD.");
        }

        return (tokens, warnings);
    }

    /// <summary>Pure form of the Shared-writer rule, kept visible for the lease contract tests.</summary>
    internal static bool IsHeldBehindSharedWriter(AgentTask landing, IEnumerable<AgentTask> candidates,
        Func<AgentTask, bool>? helperIsLive = null)
    {
        var key = ScopeResolver.KeyFor(landing.RepoPath, landing.WorkingDirectory);
        return candidates.Any(t => t.Id != landing.Id && t.Workspace == WorkspaceMode.Shared
            && !AgentTaskRoles.IsSpecialist(t.Role)
            && (t.Role != AgentTaskRole.Merge || helperIsLive?.Invoke(t) == true)
            && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working)
            && ScopeResolver.KeyFor(t.RepoPath, t.WorkingDirectory) == key);
    }

    /// <summary>
    /// Re-enqueue pending lands this process does not hold. Runs immediately at boot and every
    /// <see cref="DelegationSettings.LandSweepSeconds"/>.
    /// </summary>
    public Task SweepAsync(CancellationToken ct) => ReconcileQueueAsync(nextGeneration: true, ct);

    internal async Task ReconcileQueueAsync(bool nextGeneration, CancellationToken ct)
    {
        var conflicts = new List<(AgentTask Owner, AgentTaskLandRequest Request)>();
        await _queue.ReconciliationGate.WaitAsync(ct);
        try
        {
            _queue.InvalidateSnapshot();
            var pending = await ReconcilePendingAsync(conflicts, ct);
            _queue.Reconcile(pending, nextGeneration);
        }
        finally { _queue.ReconciliationGate.Release(); }

        // Only the periodic sweep inspects publications. The drain can select work during the Git reads.
        if (nextGeneration)
        {
            foreach (var check in _queue.CarrierChecks)
                if (check.Value.RetryAt <= _clock.GetUtcNow())
                    _queue.CarrierChecks.TryRemove(check.Key, out _);
            foreach (var (owner, request) in conflicts)
                await SupersedeCarriedAsync(owner, request, ct);
        }
    }

    private async Task<IReadOnlyList<AgentTaskLandQueue.LandRequest>> ReconcilePendingAsync(
        List<(AgentTask Owner, AgentTaskLandRequest Request)> conflicts, CancellationToken ct)
    {
        var ready = new List<AgentTaskLandQueue.LandRequest>();
        var stale = await _store.ListStaleLandTasksAsync(ct);
        foreach (var row in stale)
        {
            await using var canceled = await _unit.BeginAsync(ct, joinExisting: false);
            await LockTaskAsync(row.Id, ct);
            await _store.ReloadAsync(row, ct);
            if (row.LandRequestedAt is null || row.Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Blocked) continue;
            var request = await EnsureRequestAsync(row, ct);
            await _store.ReloadAsync(request, ct);
            if (LandApproval.RequestStatusEligible(row, request)) continue;
            if (!request.IsPending) continue;
            request.State = LandRequestState.Canceled;
            request.IsPending = false;
            request.ReconciliationError = "task_no_longer_eligible";
            LandRequestWriteProvenance.Stamp(request, "sweep-cancel", _clock);
            ClearPending(row);
            await _unit.SaveAsync(ct);
            await canceled.CommitAsync(ct);
            await ReleaseLandOwnerAsync(row.Id);
        }

        var pending = await _store.ListSweepCandidatesAsync(ct);
        var maxAttempts = Math.Clamp(_settings.LandMaxAttempts, 1, 10);
        foreach (var row in pending)
        {
            if (_queue.IsExecuting(row.Id))
                continue;
            var request = await EnsureRequestAsync(row, ct);
            if (!request.IsPending || !LandApproval.RequestStatusEligible(row, request)) continue;
            if (request.State == LandRequestState.NeedsResolution)
            {
                if (request.RecoveryPatchesContained == true && string.IsNullOrEmpty(request.RecoveryUncontainedPatches))
                    conflicts.Add((row, request));
                continue;
            }
            if (row.LandAttempt >= maxAttempts)
            {
                var last = row.LandStartedAt?.ToString("u") ?? "unknown";
                await RefuseAsync(row,
                    $"land interrupted {row.LandAttempt} times without finishing (last started {last}); not retried automatically — run land again",
                    ct);
                continue;
            }

            if (row.LandStartedAt is not null)
            {
                var expectedRequestId = row.CurrentLandRequestId;
                await using (var restart = await _unit.BeginAsync(ct, joinExisting: false))
                {
                    await LockTaskAsync(row.Id, ct);
                    await _store.ReloadAsync(row, ct);
                    if (row.CurrentLandRequestId == expectedRequestId && row.LandStartedAt is not null
                        && LandApproval.RequestStatusEligible(row, request))
                    {
                        request = await GetRequestAsync(row, ct);
                        if (request is { IsPending: true })
                        {
                            await _store.ReloadAsync(request, ct);
                            if (request.IsPending)
                            {
                                _store.AddEvent(Event(row.Id, AgentTaskEventType.Warning,
                                    $"Land attempt {row.LandAttempt} started {row.LandStartedAt:u} did not finish (server restarted); re-running.",
                                    _clock.GetUtcNow().UtcDateTime));
                                row.LandStartedAt = null;
                                row.ConcurrencyToken = Guid.NewGuid();
                                await _unit.SaveAsync(ct);
                                await restart.CommitAsync(ct);
                            }
                        }
                    }
                }
            }

            await _store.ReloadAsync(row, ct);
            if (row.LandRequestedAt is null) continue;
            request = await GetRequestAsync(row, ct);
            if (request is null || !request.IsPending || request.State == LandRequestState.NeedsResolution
                || !LandApproval.RequestStatusEligible(row, request)) continue;
            ready.Add(new(row.Id, request.VerifyFilter, request.Id, request.RequestedAt));
        }
        return ready;
    }

    private async Task SupersedeCarriedAsync(AgentTask owner, AgentTaskLandRequest request, CancellationToken ct)
    {
        if (_landingGit is null || _leases is null || string.IsNullOrWhiteSpace(owner.RepoPath)
            || owner.WorktreeBranch is not { Length: > 0 } branch || request.TaskId != owner.Id
            || !GitObjectId.IsFull(request.ExpectedSourceSha)
            || request.RepositoryPathSnapshot != owner.RepoPath || request.SourceFullRefSnapshot != FullRef(branch)
            || request.TargetFullRefSnapshot != FullRef(owner.MergeTargetRef ?? "master")) return;

        var attempt = request.Attempt;
        var reviewed = request.ExpectedSourceSha!;
        Guid? probed = null;
        AgentTaskLanding? carrier = null;
        string? reason;
        try
        {
            if (await _store.LatestCarrierIdAsync(request, ct) is not Guid latest
                || _queue.CarrierChecks.TryGetValue(request.Id, out var check) && check.Carrier == latest) return;
            await using var lease = await _leases.TryAcquireAsync(owner.RepoPath,
                new RepositoryLeaseOwnerTag(owner.Id, RepositoryLeasePurposes.WorktreeSettlement), ct);
            if (lease is null) return;
            probed = latest;
            var tip = await MergeHelperContainment.FetchAsync(_landingGit, owner.RepoPath, branch, ct);
            if (tip is null) reason = "Carrier evidence unreadable on the owner branch";
            else
            {
                carrier = await _store.FindCarrierAsync(request, tip, ct);
                if (carrier is null || !new AgentTaskLandingState().HasPublication(carrier)) return;
                var proof = await MergeHelperContainment.ReadTargetAsync(_landingGit, owner.RepoPath,
                    carrier.TargetFullRef, tip, classifyBranch: null, ct);
                if (proof.Verdict == MergeHelperContainment.Verdict.Uncontained) return;
                reason = proof.Verdict == MergeHelperContainment.Verdict.Supersede
                    ? await MergeHelperContainment.CarrierErrorAsync(_landingGit, owner.RepoPath,
                        carrier.TargetFullRef, proof.TargetTip!, tip, reviewed, ct)
                    : $"Carrier evidence unreadable on {carrier.TargetFullRef}: {proof.Reason}";
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Carrier publication unknown for land request {RequestId}: {ExceptionType}",
                request.Id, ex.GetType().Name);
            if (probed is null) return;
            reason = "Carrier publication evidence unreadable";
        }
        finally
        {
            // A slow fetch can itself consume the entire pause.
            if (probed is Guid id)
                _queue.CarrierChecks[request.Id] = (id, _clock.GetUtcNow().AddMinutes(5));
        }

        // A heartbeat may have restamped the request, or another admission may have replaced it.
        await using var transaction = await _unit.BeginAsync(ct, joinExisting: false);
        await LockTaskAsync(owner.Id, ct);
        await _store.ReloadAsync(owner, ct);
        if (owner.CurrentLandRequestId != request.Id || owner.LandRequestedAt != request.RequestedAt
            || owner.LandAttempt != attempt) return;
        await _store.ReloadAsync(request, ct);
        if (!request.IsPending || request.State != LandRequestState.NeedsResolution || request.Attempt != attempt
            || request.ExpectedSourceSha != reviewed
            || request.TerminalEventId is not null || !LandApproval.RequestStatusEligible(owner, request)) return;

        if (reason is not null)
        {
            if (request.ReconciliationError == reason) return;
            request.ReconciliationError = reason;
            LandRequestWriteProvenance.Stamp(request, "carrier-missing", _clock);
            await _unit.SaveAsync(ct);
            await transaction.CommitAsync(ct);
            return;
        }
        request.ReconciliationError = null;
        var terminal = Supersede(request, $"Merge task {carrier!.TaskId:N} "
            + $"publishing {carrier.VerifiedSourceSha} to {carrier.DestinationFullRef} (operation {carrier.Id:N}).",
            "carrier-supersession", _clock.GetUtcNow().UtcDateTime);
        AddNotification(owner, request, terminal, LandNotificationKind.Outcome);
        ClearPending(owner);
        await _unit.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        await ReleaseLandOwnerAsync(owner.Id);
        await PublishAsync(owner, ct);
    }

    private AgentTaskEvent Supersede(AgentTaskLandRequest request, string successor, string writer, DateTime now)
    {
        var terminal = Event(request.TaskId, AgentTaskEventType.LandSuperseded,
            $"Land request {request.Id:N} superseded by {successor}", now);
        terminal.LandRequestId = request.Id;
        terminal.IsLandTerminal = true;
        request.State = LandRequestState.Superseded;
        request.IsPending = false;
        request.TerminalEventId = terminal.Id;
        LandRequestWriteProvenance.Stamp(request, writer, _clock);
        _store.AddEvent(terminal);
        return terminal;
    }

    /// <summary>
    /// Drain-side failure: <c>RunAsync</c> threw. Writes <c>LandRefused</c>, keeps the branch,
    /// clears the pending request. If this write itself throws the row stays pending for the sweep.
    /// </summary>
    public async Task FailAsync(Guid taskId, Exception exception, CancellationToken ct)
        => await FailRequestAsync(taskId, null, exception, ct);

    public async Task<LandFailureHandleResult> FailRequestAsync(Guid taskId, Guid? requestId, Exception exception, CancellationToken ct)
    {
        var diagnosticId = Guid.NewGuid();
        var entrySummary = LandFailureDiagnostic.CaptureConcurrency(exception);
        _unit.Discard();
        var task = await _store.FindTaskAsync(taskId, ct);
        if (task is null)
            return new(diagnosticId, LandFailureDiagnostic.Unexpected, LandFailureDiagnostic.ExceptionTypeName(exception), requestId ?? Guid.Empty, 0);
        var expectedRequest = _execution?.RequestId ?? requestId ?? task.CurrentLandRequestId;
        var expectedAttempt = _execution?.Attempt;
        if (expectedRequest is null)
        {
            if (task.LandRequestedAt is null)
                return new(diagnosticId, LandFailureDiagnostic.Unexpected, LandFailureDiagnostic.ExceptionTypeName(exception), Guid.Empty, 0);
            expectedRequest = (await EnsureRequestAsync(task, ct)).Id;
        }
        if (requestId is not null && requestId != expectedRequest)
            return new(diagnosticId, LandFailureDiagnostic.Unexpected, LandFailureDiagnostic.ExceptionTypeName(exception), expectedRequest.Value, expectedAttempt ?? 0);

        var code = LandFailureDiagnostic.Classify(exception);
        var typeName = LandFailureDiagnostic.ExceptionTypeName(exception);
        string? concurrencySummary = null;
        if (entrySummary is not null)
        {
            AgentTaskLandRequest? observed = null;
            var unavailable = false;
            try { observed = await _store.FindRequestUntrackedAsync(expectedRequest.Value, ct); }
            catch (Exception readError) when (readError is not OperationCanceledException) { unavailable = true; }
            concurrencySummary = entrySummary + "; " + LandFailureDiagnostic.ObservedDatabaseWriter(observed, unavailable);
        }
        _logger.LogWarning(
            "Land operation failed for task {TaskId} request {RequestId} attempt {Attempt} exception {ExceptionType} code {Code} diagnostic {DiagnosticId} concurrency {ConcurrencySummary} frames {Frames}",
            taskId, expectedRequest, expectedAttempt ?? 0, typeName, code, diagnosticId, concurrencySummary,
            LandFailureDiagnostic.RedactedFrames(exception));
        try
        {
            await PersistFailureAsync(task, expectedRequest.Value, expectedAttempt, diagnosticId, exception,
                concurrencySummary, ct);
        }
        catch (Exception persistEx) when (persistEx is not OperationCanceledException)
        {
            throw new LandFailurePersistenceException(diagnosticId, persistEx);
        }
        return new(diagnosticId, code, typeName, expectedRequest.Value, expectedAttempt ?? 0);
    }

    private async Task PersistFailureAsync(AgentTask task, Guid expectedRequest, int? expectedAttempt,
        Guid diagnosticId, Exception exception, string? concurrencySummary, CancellationToken ct)
    {
        await using var transaction = await _unit.BeginAsync(ct, joinExisting: false);
        await LockTaskAsync(task.Id, ct);
        await _store.ReloadAsync(task, ct);
        if (task.CurrentLandRequestId != expectedRequest) return;
        var request = await GetRequestAsync(task, ct);
        if (request is null) return;
        await _store.ReloadAsync(request, ct);
        if (request.Id != expectedRequest) return;
        if (expectedAttempt is int attempt && request.Attempt != attempt) return;
        if (request.TerminalEventId is not null) return;
        if (task.LandRequestedAt is null && task.ActiveLandingId is null) return;

        var op = task.ActiveLandingId is Guid id
            ? await _store.FindLandingTrackedAsync(id, ct) : null;
        var published = op is not null && new AgentTaskLandingState().HasPublication(op);
        var code = LandFailureDiagnostic.Classify(exception, published);
        var typeName = LandFailureDiagnostic.ExceptionTypeName(exception);
        request.TerminalFailureCode = code;
        request.FailureDiagnosticId = diagnosticId;
        request.FailureExceptionType = typeName;

        if (published)
        {
            op!.LastReason = LandFailureDiagnostic.InterruptedAfterPublication;
            // CARD-1446 S4c: an interrupted retry of an Abandoned cleanup stays Abandoned (out of the lane).
            if (op.Cleanup is not (LandCleanupStatus.Complete or LandCleanupStatus.Abandoned)) op.Cleanup = LandCleanupStatus.Pending;
            await CompleteTerminalLockedAsync(task, request, TerminalType(op), FormatOutcome(op), [], null, transaction, ct);
            return;
        }

        if (task.LandRequestedAt is null) return;
        var line = LandFailureDiagnostic.FormatUnconfirmed(code, diagnosticId, typeName, request, concurrencySummary);
        await CompleteTerminalLockedAsync(task, request, AgentTaskEventType.LandRefused, line,
            [$"Landing not confirmed; no cleanup authorized by this result. {code}"], null, transaction, ct);
    }

    private async Task RefuseAsync(AgentTask task, string detail, CancellationToken ct) =>
        await PersistRefusalAsync(task, $"land refused: {detail}", detail, ct);

    private async Task PersistRefusalAsync(AgentTask task, string line, string warningDetail, CancellationToken ct)
    {
        var expectedRequest = task.CurrentLandRequestId;
        await using var transaction = await _unit.BeginAsync(ct, joinExisting: false);
        await LockTaskAsync(task.Id, ct);
        await _store.ReloadAsync(task, ct);
        if (task.CurrentLandRequestId != expectedRequest) return;
        var request = await EnsureRequestAsync(task, ct);
        await _store.ReloadAsync(request, ct);
        if (request.TerminalEventId is not null) return;
        await CompleteTerminalLockedAsync(task, request, AgentTaskEventType.LandRefused, line,
            [$"Landing not confirmed; no cleanup authorized by this result. {warningDetail}"], null, transaction, ct);
    }

    private async Task CompleteTerminalLockedAsync(AgentTask task, AgentTaskLandRequest request,
        AgentTaskEventType type, string outcome, IReadOnlyList<string> warnings, IReadOnlyList<string>? unlandedSiblings,
        ITransactionScope scope, CancellationToken ct, string? cleanupDetail = null)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        foreach (var warning in warnings)
            _store.AddEvent(Event(task.Id, AgentTaskEventType.Warning, warning, now));
        var opId = request.LandingOperationId ?? task.ActiveLandingId;
        var op = opId is Guid bound
            ? await _store.FindLandingTrackedAsync(bound, ct)
            : null;
        if (op is not null && type is AgentTaskEventType.Landed or AgentTaskEventType.LandedWithResidue
            or AgentTaskEventType.AlreadyPresent)
        {
            var alreadyReported = await _store.LandingAlreadyReportedAsync(task.Id, op.Id, ct);
            if (alreadyReported) type = AgentTaskEventType.LandingCleanup;
        }
        WorktreeCleanupAttempt? cleanupAttempt = null;
        WorktreeCleanupReference? notificationCapture = null;
        if (op is not null && _protocol is not null)
        {
            var cleanupEvidence = await _protocol.ReadCleanupEvidenceAsync(op.Id, request.Id, ct);
            if (cleanupEvidence.CurrentAttemptId is Guid attemptId)
            {
                cleanupAttempt = await _store.GetCleanupAttemptAsync(attemptId, ct);
                if (cleanupAttempt.CaptureState == WorktreeCleanupCaptureState.Pending
                    || cleanupAttempt.InitialCommandId is not null && cleanupAttempt.InitialCompletedAt is null
                        && cleanupAttempt.CaptureState == WorktreeCleanupCaptureState.NotNeeded)
                {
                    cleanupAttempt.CaptureState = WorktreeCleanupCaptureState.Interrupted;
                    cleanupAttempt.Summary = $"capture={cleanupAttempt.Id:N} at {cleanupAttempt.CaptureAt ?? cleanupAttempt.InitialIntentAt:O}; Interrupted";
                    cleanupEvidence = cleanupEvidence with { Capture = new WorktreeCleanupPresentation().Reference(cleanupAttempt) };
                }
            }
            var detail = new WorktreeCleanupPresentation().Detail(op.LastReason ?? "cleanup complete", cleanupEvidence.Capture);
            if (cleanupEvidence.Capture is not null)
            {
                outcome += "; " + detail;
                notificationCapture = cleanupEvidence.Capture;
            }
            if (op.CleanupStartedAt is not null && new AgentTaskLandingState().HasPublication(op))
            {
                var stage = _store.FindAddedCleanupStage(task.Id);
                // CARD-0665 D-8: the stage keeps the protected paths / retained count; the outcome
                // line already carries them from the protocol result.
                var stageDetail = cleanupDetail is null ? detail : new WorktreeCleanupPresentation().Detail(
                    AppendDetail(op.LastReason ?? "cleanup complete", cleanupDetail), cleanupEvidence.Capture);
                if (stage is null) Record(task, OrchestrationStage.Cleanup,
                    op.Cleanup == LandCleanupStatus.Complete ? StageOutcomeKind.Clean : StageOutcomeKind.Failed,
                    DurationSeconds(op, OrchestrationStage.Cleanup), stageDetail);
                else stage.Detail = stageDetail;
            }
        }
        var terminal = Event(task.Id, type, outcome, now);
        if (op is not null && request.CleanupOnly)
        {
            var endpoint = await _store.FindCleanupEndpointTrackedAsync(request.Id, op.Id, task.Id, ct);
            if (endpoint is not null)
            {
                endpoint.DirectoryRemoved = op.DirectoryRemoved;
                endpoint.RegistrationRemoved = op.RegistrationRemoved;
                endpoint.BranchRemoved = op.BranchRemoved;
                if (op.DesktopCleanupDisposition == DesktopCleanupDisposition.NotRequired)
                {
                    endpoint.Target.DesktopWorkspaceKind = op.SourceDesktopWorkspaceKind;
                    endpoint.Target.TaskRefWorkspaceBindingId = op.SourceTaskRefWorkspaceBindingId;
                    endpoint.Target.DesktopCleanupDisposition = DesktopCleanupDisposition.NotRequired;
                }
                endpoint.State = op.DesktopCleanupDisposition == DesktopCleanupDisposition.NotRequired ? CardWorktreeCleanupEndpointState.NotRequired
                    : op.Cleanup == LandCleanupStatus.Complete ? CardWorktreeCleanupEndpointState.Complete
                    : op.DirectoryRemoved || op.RegistrationRemoved || op.BranchRemoved ? CardWorktreeCleanupEndpointState.Partial
                    : CardWorktreeCleanupEndpointState.Refused;
                endpoint.Reason = op.LastReason;
                endpoint.UpdatedAt = now;
                endpoint.ConcurrencyToken = Guid.NewGuid();
            }
        }
        if (cleanupAttempt is not null && op is not null)
        {
            cleanupAttempt.DirectoryGone = op.DirectoryRemoved;
            cleanupAttempt.Unregistered = op.RegistrationRemoved;
            cleanupAttempt.BranchDeleted = op.BranchRemoved;
            cleanupAttempt.Residue = op.LastReason;
            cleanupAttempt.FinalizedAt = now;
            cleanupAttempt.TerminalEventId = terminal.Id;
            cleanupAttempt.ConcurrencyToken = Guid.NewGuid();
        }
        SetLandingEvidence(terminal, op);
        _store.AddEvent(terminal);
        CompleteRequest(task, request, terminal);
        AddNotification(task, request, terminal, LandNotificationKind.Outcome, notificationCapture, unlandedSiblings,
            AppendDetail(AppendDetail(op?.LastReason ?? "cleanup complete",
                op?.CanonicalAdvanceReason is { } canonicalReason ? $"canonical={canonicalReason}" : null), cleanupDetail));
        ClearPending(task);
        await _unit.SaveAsync(ct);
        await scope.CommitAsync(ct);
        await ReleaseLandOwnerAsync(task.Id);
        await _boundary.ReachedAsync("terminal-committed", task.Id, terminal.Id, ct);
        await PublishAsync(task, ct);
    }

    /// <summary>
    /// CARD-0664 D-4: after a ClearPending commit no pending land keeps the owner live, so its
    /// ended-owner Launch rows go back. Best-effort; the outcome is already committed.
    /// </summary>
    private Task ReleaseLandOwnerAsync(Guid taskId) =>
        _workspaceUse?.ReleaseTaskConsumersAsync(taskId, CancellationToken.None) ?? Task.CompletedTask;

    private static void ClearPending(AgentTask task)
    {
        task.LandRequestedAt = null;
        task.LandVerifyFilter = null;
        task.LandStartedAt = null;
        task.ConcurrencyToken = Guid.NewGuid();
    }

    private static void SetLandingEvidence(AgentTaskEvent terminal, AgentTaskLanding? op)
    {
        terminal.LandingOperationId = op?.Id;
        terminal.LandingPublication = op?.Publication;
        terminal.LandingCleanup = op?.Cleanup;
        terminal.LandingMode = op?.Mode;
    }

    /// <summary>CARD-0688 D-11: per-phase wall seconds from the operation's own timestamps; "-" when a phase did not run.</summary>
    internal static (string Reset, string Rebase, string Verify, string Push, string Canonical, string Cleanup) PhaseSeconds(
        AgentTaskLanding? op, double? resetSeconds = null)
    {
        static string Span(DateTime? start, DateTime? end) => start is { } s && end is { } e
            ? Math.Round(Math.Max(0, (e - s).TotalSeconds), 2).ToString(System.Globalization.CultureInfo.InvariantCulture) : "-";
        if (op is null) return (resetSeconds is null ? "-" : Math.Round(resetSeconds.Value, 2).ToString(System.Globalization.CultureInfo.InvariantCulture), "-", "-", "-", "-", "-");
        // The reset is timed in-process (RebaseStartedAt keeps meaning rebase intent, after the reset).
        var reset = resetSeconds is { } r ? Math.Round(r, 2).ToString(System.Globalization.CultureInfo.InvariantCulture) : "-";
        return (reset, Span(op.RebaseStartedAt, op.PreparedAt), Span(op.VerificationStartedAt, op.VerifiedAt),
            Span(op.PushStartedAt, op.RemoteConfirmedAt), Span(op.CanonicalAdvanceStartedAt, op.CanonicalAdvancedAt ?? (op.CanonicalAdvanceReason is null ? null : op.CleanupStartedAt)),
            Span(op.CleanupStartedAt, op.CleanupCompletedAt));
    }

    internal static int DurationSeconds(AgentTaskLanding? op, OrchestrationStage stage)
    {
        if (op is null) return 0;
        var (start, end) = stage switch
        {
            OrchestrationStage.Rebase => (op.RebaseStartedAt, op.PreparedAt ?? op.UpdatedAt),
            OrchestrationStage.Verify => (op.VerificationStartedAt, op.VerifiedAt ?? op.UpdatedAt),
            OrchestrationStage.Cleanup => (op.CleanupStartedAt, op.CleanupCompletedAt ?? op.UpdatedAt),
            _ => ((DateTime?)null, op.UpdatedAt),
        };
        return start is null ? 0 : (int)Math.Clamp((end - start.Value).TotalSeconds, 0, int.MaxValue);
    }

    private static string? ClipFilter(string? verifyFilter)
    {
        if (string.IsNullOrWhiteSpace(verifyFilter))
            return null;
        var trimmed = verifyFilter.Trim();
        return trimmed.Length <= 400 ? trimmed : trimmed[..400];
    }

    private async Task LockTaskAsync(Guid id, CancellationToken ct) =>
        _ = await _locks.LockAsync<AgentTask>(id, ct);

    private async Task<AgentTaskLandRequest?> GetRequestAsync(AgentTask task, CancellationToken ct) =>
        task.CurrentLandRequestId is Guid id ? await _store.GetRequestAsync(id, ct) : null;

    private AgentTaskLandRequest NewRequest(AgentTask task, DateTime at, string? filter,
        string? expectedSha = null, Guid? evidenceId = null, LandApprovalKind kind = LandApprovalKind.ExplicitCaller)
    {
        var request = new AgentTaskLandRequest
        {
        Id = Guid.NewGuid(), TaskId = task.Id, RequestedAt = at, VerifyFilter = filter,
        ReplyTo = task.ReplyTo, ParentSessionId = task.ParentSessionId, State = LandRequestState.Queued,
        LastEvaluatedAt = at, LastProgressAt = at,
        SchemaVersion = expectedSha is null ? 1 : 2,
        ExpectedSourceSha = expectedSha,
        ReviewEvidenceId = evidenceId,
        ApprovalKind = kind,
        ApprovedAt = expectedSha is null ? null : at,
        SourceFullRefSnapshot = task.WorktreeBranch is null ? null
            : task.WorktreeBranch.StartsWith("refs/", StringComparison.Ordinal) ? task.WorktreeBranch : "refs/heads/" + task.WorktreeBranch,
        RepositoryPathSnapshot = task.RepoPath,
        WorktreePathSnapshot = WindowsSlotCheckout.LandSourcePath(task),
        SourceDesktopWorkspaceKindSnapshot = task.DesktopWorkspaceKind,
        SourceTaskRefWorkspaceBindingIdSnapshot = task.TaskRefWorkspaceBindingId,
        TargetFullRefSnapshot = task.MergeTargetRef is null ? "refs/heads/master"
            : task.MergeTargetRef.StartsWith("refs/", StringComparison.Ordinal) ? task.MergeTargetRef : "refs/heads/" + task.MergeTargetRef,
        };
        LandRequestWriteProvenance.Stamp(request, "admission", _clock);
        return request;
    }

    private static string ApprovalRequestedDetail(string? filter, string? expected, Guid? evidence,
        int? clearedBrokenTargets = null)
    {
        var bits = new List<string>();
        if (expected is not null) bits.Add($"expected={expected}");
        if (evidence is { } id) bits.Add($"evidence={id:N}");
        if (filter is not null) bits.Add($"filter={filter}");
        if (clearedBrokenTargets is { } cleared) bits.Add($"ignoreKnownBrokenTarget (cleared {cleared})");
        return bits.Count == 0 ? "Land requested." : "Land requested: " + string.Join("; ", bits);
    }

    private async Task<AgentTaskLandRequest> EnsureRequestAsync(AgentTask task, CancellationToken ct)
    {
        var request = await GetRequestAsync(task, ct);
        if (request is not null) return request;
        request = NewRequest(task, task.LandRequestedAt ?? _clock.GetUtcNow().UtcDateTime, task.LandVerifyFilter);
        request.StartedAt = request.LastAttemptAt = task.LandStartedAt;
        request.Attempt = task.LandAttempt;
        _store.AddRequest(request);
        task.CurrentLandRequestId = request.Id;
        await _unit.SaveAsync(ct);
        return request;
    }

    /// <summary>
    /// CARD-0672 D-2. Null means acquire as usual. This bounded yield applies before admission;
    /// CARD-1379 separately releases R during verification while L retains the workspace.
    /// Reacquisition in the same admitted attempt does not start a new yield budget.
    /// </summary>
    private async Task<LandRunResult?> YieldToDispatchAsync(AgentTask task, AgentTaskLandRequest request, CancellationToken ct)
    {
        if (_leaseWaiters is null)
            return null;
        var max = _settings.LandYieldToDispatchMaxSeconds;
        if (max <= 0 || _leaseWaiters.IsEmpty)
        {
            _leaseWaiters.EndYield(request.Id);
            return null;
        }

        string common;
        try
        {
            common = await _landingGit!.CommonDirectoryAsync(task.RepoPath!, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The acquire below resolves the same directory and reports its own failure.
            return null;
        }

        // CARD-1427 D-8: the decision is the registry's; this method owns the database writes.
        var now = _clock.GetUtcNow();
        var decision = _leaseWaiters.DecideYield(common, request.Id, now, max);
        if (decision.Outcome == LandYieldOutcome.Proceed)
            return null;
        var waiters = decision.Waiters;
        var first = decision.FirstYield;
        if (decision.Outcome == LandYieldOutcome.ProceedExhausted)
        {
            if (decision.FirstExhaustion)
            {
                var waited = (int)(now - first).TotalSeconds;
                var warning = Event(task.Id, AgentTaskEventType.Warning,
                    $"Land yield budget exhausted after {waited}s; proceeding with {waiters.Count} queued dispatch(es) still waiting "
                    + "(Delegation:LandYieldToDispatchMaxSeconds).", now.UtcDateTime);
                warning.LandRequestId = request.Id;
                // Under the task lock with a fresh request row, so the event alone is written.
                await using var warned = await _unit.BeginAsync(ct, joinExisting: false);
                await LockTaskAsync(task.Id, ct);
                await _store.ReloadAsync(request, ct);
                _store.AddEvent(warning);
                await _unit.SaveAsync(ct);
                await warned.CommitAsync(ct);
                _logger.LogWarning(
                    "Land of task {TaskId} request {RequestId} stops yielding after {Seconds}s with {Waiters} lease waiter(s)",
                    task.Id, request.Id, waited, waiters.Count);
            }

            return null;
        }

        var shorts = string.Join(", ", waiters.Take(8).Select(w => DelegationReportFormatter.Short(w.TaskId)));
        var purposes = string.Join(", ", waiters.Select(w => w.Purpose).Distinct(StringComparer.Ordinal));
        var detail = $"Land yields the repository mutation lease to {waiters.Count} queued dispatch(es): {shorts} ({purposes}); "
            + "resumes within Delegation:LandSweepSeconds.";
        await using var transaction = await _unit.BeginAsync(ct, joinExisting: false);
        await LockTaskAsync(task.Id, ct);
        await _store.ReloadAsync(request, ct);
        if (!request.IsPending)
            return LandRunResult.Complete;
        var at = now.UtcDateTime;
        request.LastEvaluatedAt = at;
        // One Held event per episode, deduplicated on the reason as HoldAsync is. No caller note:
        // a yield resolves itself within a sweep (the CARD-0641 note is for holds that need one).
        var changed = request.State != LandRequestState.Held || request.HoldReasonCode != LeaseYieldedToDispatchCode;
        request.State = LandRequestState.Held;
        request.HoldReasonCode = LeaseYieldedToDispatchCode;
        request.HoldDetail = detail.Length <= 2000 ? detail : detail[..2000];
        request.HoldingTaskId = null;
        request.HoldingTaskStatus = null;
        if (changed)
        {
            request.HeldSince = first.UtcDateTime;
            request.HoldEpisode++;
            var held = Event(task.Id, AgentTaskEventType.Held, request.HoldDetail, at);
            if (task.ActiveLandingId is Guid operationId)
                SetLandingEvidence(held, await _store.GetLandingUntrackedAsync(operationId, ct));
            held.LandRequestId = request.Id;
            _store.AddEvent(held);
        }

        LandRequestWriteProvenance.Stamp(request, "yield", _clock);
        await _unit.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        if (changed)
            await PublishAsync(task, ct);
        return LandRunResult.Held;
    }

    private async Task HoldOnBusyLeaseAsync(AgentTask task, AgentTaskLandRequest request, CancellationToken ct)
    {
        var observed = await _leases!.FindOwnerAsync(task.RepoPath!, ct);
        if (observed?.State == RepositoryLeaseOwnerState.Known)
        {
            var owner = observed.TaskId is Guid ownerId
                ? await _store.FindTaskUntrackedAsync(ownerId, ct)
                : null;
            var who = observed.TaskId is Guid id ? id.ToString("N") : "none";
            var status = owner?.Status.ToString() ?? "unknown";
            // The tagged id decides note ownership even when its task row is missing.
            await HoldAsync(task, request, "repository_mutation_lease_busy", owner,
                $"Repository mutation lease is occupied by task {who} ({observed.Purpose}); acquired={observed.AcquiredAt:O}; status={status}.", ct,
                observed.TaskId);
            return;
        }

        if (observed is null)
        {
            await HoldAsync(task, request, "repository_mutation_lease_busy", null,
                "Repository mutation lease is occupied; owner unknown.", ct);
            return;
        }

        AgentTask? writer = null;
        try
        {
            var common = await _landingGit!.CommonDirectoryAsync(task.RepoPath!, ct);
            writer = await FindWriterAsync(task, common, ct);
        }
        catch (IOException) { }

        var keepKnown = request.HoldReasonCode == "repository_mutation_lease_busy" && request.HoldingTaskId is Guid;
        AgentTask? preserved = null;
        if (keepKnown)
        {
            preserved = await _store.FindTaskUntrackedAsync(request.HoldingTaskId!.Value, ct);
            preserved ??= new AgentTask
            {
                Id = request.HoldingTaskId!.Value,
                Status = request.HoldingTaskStatus ?? AgentTaskStatus.Working,
            };
        }

        var detail = "Repository mutation lease is occupied; owner unknown.";
        if (keepKnown)
            detail += $" last-known lease owner={request.HoldingTaskId:N}.";
        if (writer is not null)
            detail += $" admission writer {writer.Id:N} ({writer.Status}).";
        await HoldAsync(task, request, "repository_mutation_lease_busy", preserved, detail, ct);
    }

    private async Task HoldAsync(AgentTask task, AgentTaskLandRequest request, string reason,
        AgentTask? holder, string detail, CancellationToken ct, Guid? ownerTaskId = null)
    {
        await using var transaction = await _unit.BeginAsync(ct, joinExisting: false);
        await _boundary.ReachedAsync("hold-before-lock", task.Id, request.Id, ct);
        await LockTaskAsync(task.Id, ct);
        await _store.ReloadAsync(request, ct);
        if (!request.IsPending) return;
        var now = _clock.GetUtcNow().UtcDateTime;
        request.LastEvaluatedAt = now;
        // The note owner is the identified task even when its row is gone (a tagged lease names it).
        var owner = ownerTaskId ?? holder?.Id;
        var observedOwner = owner is Guid ownerId ? HoldNotificationOwnerKey(ownerId) : UnknownHoldNotificationOwner;
        var changed = request.State != LandRequestState.Held || request.HoldReasonCode != reason
            || request.HoldingTaskId != holder?.Id
            || owner is not null && request.HoldNotificationOwnerKey is { } anchor && anchor != observedOwner;
        // Unconditional: the first post-upgrade evaluation adopts existing Held debt even when the
        // diagnostics are unchanged, so a later takeover compares against a real anchor.
        var notify = await AdvanceHoldNotificationOwnerAsync(request, observedOwner, ct);
        request.State = LandRequestState.Held;
        request.HoldReasonCode = reason;
        request.HoldDetail = detail.Length <= 2000 ? detail : detail[..2000];
        request.HoldingTaskId = holder?.Id;
        request.HoldingTaskStatus = holder?.Status;
        if (changed)
        {
            request.HeldSince = now;
            request.HoldEpisode++;
            var held = Event(task.Id, AgentTaskEventType.Held, request.HoldDetail, now);
            if (task.ActiveLandingId is Guid operationId)
                SetLandingEvidence(held, await _store.GetLandingUntrackedAsync(operationId, ct));
            held.LandRequestId = request.Id;
            _store.AddEvent(held);
            if (notify)
                AddNotification(task, request, held, LandNotificationKind.Held);
        }
        LandRequestWriteProvenance.Stamp(request, "hold", _clock);
        await _unit.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        await PublishAsync(task, ct);
    }

    internal const string UnknownHoldNotificationOwner = "unknown";

    internal static string HoldNotificationOwnerKey(Guid taskId) => $"task:{taskId:N}";

    // CARD-0641 D-5: caller notes deduplicate per request and stable holder; the Held event above
    // stays per episode. Runs inside HoldAsync's task-locked transaction so anchor and note commit
    // or roll back together. Unknown never replaces or refines into a new holder. A true result on an
    // unchanged evaluation mints nothing: that case is only the silent adoption of a null anchor.
    private async Task<bool> AdvanceHoldNotificationOwnerAsync(AgentTaskLandRequest request, string observed, CancellationToken ct)
    {
        var anchor = request.HoldNotificationOwnerKey;
        if (anchor is null)
        {
            // Pre-upgrade Held notes for this request are existing debt: adopt, never replay.
            var existing = await _store.AnyHeldNotificationAsync(request.Id, ct);
            request.HoldNotificationOwnerKey = observed;
            return !existing;
        }

        if (observed == UnknownHoldNotificationOwner || observed == anchor)
            return false;
        request.HoldNotificationOwnerKey = observed;
        return anchor != UnknownHoldNotificationOwner;
    }

    private void CompleteRequest(AgentTask task, AgentTaskLandRequest request, AgentTaskEvent terminal)
    {
        terminal.LandRequestId = request.Id;
        terminal.IsLandTerminal = true;
        request.TerminalEventId = terminal.Id;
        request.LandingOperationId = terminal.LandingOperationId;
        request.State = LandRequestState.Completed;
        request.IsPending = false;
        request.HoldReasonCode = request.HoldDetail = null;
        request.HoldingTaskId = null;
        request.HoldingTaskStatus = null;
        request.HeldSince = null;
        LandRequestWriteProvenance.Stamp(request, "terminal", _clock);
    }

    private void AddNotification(AgentTask task, AgentTaskLandRequest request, AgentTaskEvent source, LandNotificationKind kind,
        WorktreeCleanupReference? cleanupCapture = null, IReadOnlyList<string>? unlandedSiblings = null, string? cleanupReason = null)
        => _store.AddNotification(LandNotificationPayload.Create(request, source, kind, cleanupCapture, unlandedSiblings, cleanupReason));

    internal static async Task<LandVerification> VerifyAsync(string worktree, string? filter, CancellationToken ct)
        => await VerifyWithObserverAsync(worktree, filter, null, ct);

    /// <summary>Spans for the verifier's child processes (no listener, no cost).</summary>
    private static readonly ActivitySource VerifierTrace = new("Antiphon.Server.LandVerifier");

    /// <summary>Starts one verifier child and waits for it; the seam V-8 fakes so nothing is built.</summary>
    internal delegate Task<ProcessResult> LandProcessRunner(string cwd, ILandingChildObserver? observer, CancellationToken ct, string file, string[] args);

    internal static Task<LandVerification> VerifyWithObserverAsync(string worktree, string? filter,
        ILandingChildObserver? observer, CancellationToken ct, IBuildSlotGate? buildSlots = null, LandProcessRunner? runProcess = null, string? artifactsPath = null,
        Action<ProcessResult>? buildExited = null, bool lintClient = false)
    {
        if (artifactsPath is not null) Directory.CreateDirectory(artifactsPath);
        // A supplied compiler owns its build command. The desktop compiler selects its input before requesting a slot.
        if (runProcess is null)
            return VerifyDotNetAsync(worktree, filter, observer, ct, RunProcessAsync, buildSlots, artifactsPath, buildExited, lintClient);
        return VerifyCommandsAsync(worktree, filter, observer, ct, buildSlots, runProcess, artifactsPath, buildExited, [], lintClient);
    }

    internal static Task<LandVerification> VerifyDotNetAsync(string worktree, string? filter, ILandingChildObserver? observer,
        CancellationToken ct, LandProcessRunner runProcess, IBuildSlotGate? buildSlots = null, string? artifactsPath = null,
        Action<ProcessResult>? buildExited = null, bool lintClient = false)
    {
        worktree = Path.GetFullPath(worktree);
        ct.ThrowIfCancellationRequested();
        string[] targets;
        try { targets = BuildTargets(worktree, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(LandVerification.Failure("build-target", "cannot read build targets: " + ex.Message));
        }
        if (targets.Length != 1)
            return Task.FromResult(LandVerification.Failure("build-target", targets.Length == 0
                ? "no solution or project found" : "ambiguous build targets: " + string.Join(", ", targets).Replace(Path.DirectorySeparatorChar, '/')));
        return VerifyCommandsAsync(worktree, filter, observer, ct, buildSlots, runProcess, artifactsPath, buildExited,
            [Path.Combine(worktree, targets[0])], lintClient);
    }

    private static string[] BuildTargets(string worktree, CancellationToken ct)
    {
        // A root entry point owns its dependencies. Only search below it when the root has no entry point.
        // The root uses the same choice as `dotnet build` in that folder (MSBuild ProcessProjectSwitch).
        var root = RootEntryPoint(worktree);
        if (root is not null)
            return root;

        var directories = new Stack<string>();
        directories.Push(worktree);
        var solutions = new List<string>();
        var projects = new List<string>();
        while (directories.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (entry is DirectoryInfo)
                {
                    if (entry.Name is not (".git" or ".antiphon" or "bin" or "obj" or "node_modules"))
                        directories.Push(entry.FullName);
                    continue;
                }
                switch (entry.Extension.ToLowerInvariant())
                {
                    case ".sln" or ".slnx": solutions.Add(Path.GetRelativePath(worktree, entry.FullName)); break;
                    case ".csproj" or ".fsproj" or ".vbproj" or ".proj": projects.Add(Path.GetRelativePath(worktree, entry.FullName)); break;
                }
            }
            if (directory == worktree && (solutions.Count != 0 || projects.Count != 0)) break;
        }
        return (solutions.Count == 0 ? projects : solutions).Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// The file <c>dotnet build</c> picks in <paramref name="worktree"/> itself, or every candidate when that
    /// choice is ambiguous. Null when the folder has no project, solution, or solution filter.
    /// </summary>
    private static string[]? RootEntryPoint(string worktree)
    {
        var projects = new List<string>();
        foreach (var path in Directory.GetFiles(worktree, "*.*proj"))
        {
            if (IsReparsePoint(path) || path.EndsWith("~", StringComparison.CurrentCultureIgnoreCase))
                continue;
            projects.Add(path);
        }

        var solutions = new List<string>();
        var filters = new List<string>();
        foreach (var path in Directory.GetFiles(worktree, "*.sln?"))
        {
            if (IsReparsePoint(path))
                continue;
            var extension = Path.GetExtension(path);
            if (extension.Equals(".slnf", StringComparison.OrdinalIgnoreCase))
                filters.Add(path);
            else if (extension.Equals(".sln", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase))
                solutions.Add(path);
        }

        if (projects.Count == 0 && solutions.Count == 0 && filters.Count == 0)
            return null;

        string? chosen = null;
        if (projects.Count == 1 && solutions.Count == 1)
        {
            if (string.Equals(Path.GetFileNameWithoutExtension(solutions[0]), Path.GetFileNameWithoutExtension(projects[0]), StringComparison.OrdinalIgnoreCase))
                chosen = solutions[0];
        }
        else if (solutions.Count > 1)
        {
            chosen = null;
        }
        else if (projects.Count > 1)
        {
            if (projects.Count == 2)
            {
                var first = Path.GetExtension(projects[0]);
                var second = Path.GetExtension(projects[1]);
                if (!first.Equals(second, StringComparison.OrdinalIgnoreCase))
                {
                    if (first.Equals(".proj", StringComparison.OrdinalIgnoreCase))
                        chosen = projects[0];
                    else if (second.Equals(".proj", StringComparison.OrdinalIgnoreCase))
                        chosen = projects[1];
                }
            }
        }
        else
        {
            chosen = solutions.Count == 1 ? solutions[0]
                : projects.Count == 1 ? projects[0]
                : filters.Count == 1 ? filters[0]
                : null;
        }

        if (chosen is not null)
            return [Path.GetRelativePath(worktree, chosen)];

        return projects.Concat(solutions).Concat(filters)
            .Select(path => Path.GetRelativePath(worktree, path))
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static bool IsReparsePoint(string path)
        => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static async Task<LandVerification> VerifyCommandsAsync(string worktree, string? filter,
        ILandingChildObserver? observer, CancellationToken ct, IBuildSlotGate? buildSlots, LandProcessRunner runProcess,
        string? artifactsPath, Action<ProcessResult>? buildExited, string[] target, bool lintClient)
    {
        var unwrapped = runProcess;
        // Each verifier child is one span, so traces show where a land's verification time goes.
        runProcess = async (cwd, obs, token, file, args) =>
        {
            using var span = VerifierTrace.StartActivity("process-wait " + file + (args.Length > 0 ? " " + args[0] : ""));
            var result = await unwrapped(cwd, obs, token, file, args);
            span?.SetTag("process.ok", result.Ok);
            return result;
        };
        // CARD-0589 S4: the build and the test run hold one host build slot, like a delegate's
        // checkpoint row. No gate (a verifier built outside DI) keeps the unbudgeted behaviour; an
        // unreachable runner builds unleased at -maxcpucount:4 and is never a land failure.
        BuildSlotHold? slot = null;
        void Report(string line)
        {
            try { observer?.Line(line); } catch (Exception) { /* Secondary observation only. */ }
        }
        void MemoryWait(BuildSlotMemoryWait? wait)
        {
            try { observer?.MemoryWait(wait); } catch (Exception) { /* Secondary observation only. */ }
        }
        if (buildSlots is not null)
        {
            var name = Path.GetFileName(worktree.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            // CARD-1470/1467: each memory-floor refusal reaches the observer (the land status), and
            // the fallback build stays visible while it runs; a held slot clears it.
            slot = await buildSlots.AcquireAsync("land-verify " + name, Report, MemoryWait, ct);
            MemoryWait(slot.MemoryWait is { Fallback: true } fallback ? fallback : null);
            if (slot.Outcome == BuildSlotHoldOutcome.Timeout)
                return LandVerification.Failure("build-slot", $"build_slot_timeout position={slot.QueuePosition}") with { MemoryWait = slot.MemoryWait };
        }
        Antiphon.Build.LeaseTempHandle? leaseTemp = null;
        try
        {
            if (buildSlots is not null)
            {
                leaseTemp = Antiphon.Build.LeaseTempDirectory.TryCreate();
                if (leaseTemp is not null)
                    Antiphon.Build.LeaseTempDirectory.Ambient.Value = leaseTemp.DirectoryPath;
            }
            var verified = await VerifyUnderSlotAsync(worktree, filter, observer, ct, slot, runProcess, artifactsPath, buildExited, target, lintClient);
            return verified with { MemoryWait = slot?.MemoryWait };
        }
        finally
        {
            Antiphon.Build.LeaseTempDirectory.Ambient.Value = null;
            try { leaseTemp?.Dispose(); }
            catch (Exception) { }
            if (slot is not null)
                await buildSlots!.ReleaseAsync(slot, Report, CancellationToken.None);
        }
    }

    private static async Task<LandVerification> VerifyUnderSlotAsync(string worktree, string? filter,
        ILandingChildObserver? observer, CancellationToken ct, BuildSlotHold? slot, LandProcessRunner runProcess, string? artifactsPath,
        Action<ProcessResult>? buildExited, string[] target, bool lintClient)
    {
        // SDK artifacts isolate both bin and obj by project, outside the source checkout.
        // The disposable temp folder this call creates is removed after success (CARD-0669).
        // A supplied path, including a warm generation, stays. Never erase pre-existing bin-* paths.
        var disposable = artifactsPath is null;
        var output = artifactsPath ?? Path.Combine(Path.GetTempPath(), "antiphon-land-verify-" + Guid.NewGuid().ToString("N"));
        if (disposable) Directory.CreateDirectory(output);
        LandVerification Finish(LandVerification result)
        {
            // The awaited build child has returned. A lock, a link, or a delete error leaves the folder.
            if (result.Ok && disposable)
                ReleaseDisposableVerifyFolder(output);
            return result.Ok ? result : result with { ArtifactsPath = DiagnosticsRedactor.RedactWithPaths(output) };
        }
        string[] buildArgs = slot is { MaxCpuCount: > 0 }
            ? ["build", .. target, "--artifacts-path", output, "--configuration", "Debug", "-maxcpucount:" + slot.MaxCpuCount]
            : ["build", .. target, "--artifacts-path", output, "--configuration", "Debug"];
        var build = await runProcess(worktree, observer, ct, "dotnet", buildArgs);
        // CARD-1994: the build child returned an exit status (it was not cancelled or killed by this verifier).
        buildExited?.Invoke(build);
        if (!build.Ok) return Finish(LandVerification.Failure("build", Output(build), build.ExitCode));
        if (lintClient)
        {
            var lint = await VerifyClientLintAsync(worktree, observer, runProcess, TimeProvider.System, ct);
            if (!lint.Ok) return Finish(lint);
        }
        var passed = lintClient ? "build OK, client lint OK" : "build OK";
        if (string.IsNullOrWhiteSpace(filter)) return Finish(LandVerification.Success(passed));
        string[] projects;
        try { projects = LandVerificationProjects.Read(worktree); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
            or InvalidOperationException or KeyNotFoundException)
        {
            return Finish(LandVerification.Failure("tests", "invalid_verification_project_catalog"));
        }

        long executed = 0;
        foreach (var project in projects)
        {
            var results = Infrastructure.Git.LandArtifactPaths.CreateResultsDirectory(output);
            // Reuse the capped build's artifacts. Run each test assembly in its own process.
            var tests = await runProcess(worktree, observer, ct, "dotnet", ["run", "--project", project,
                "--no-build", "--artifacts-path", output, "--configuration", "Debug", "--", "--treenode-filter", filter,
                "--report-trx", "--results-directory", results, "--report-trx-filename", "landing-verification.trx"]);
            // MTP uses exit 8 when the selected filter executes no cases in this assembly.
            if (!tests.Ok && tests.ExitCode != TestHostExit.ZeroTests)
                return Finish(LandVerification.Failure("tests", project + ": " + (tests.ExitCode == TestHostExit.Abnormal
                    ? TestHostExit.Describe(TestHostExit.Abnormal, tests.StdOut, tests.StdErr)
                    : Output(tests)), tests.ExitCode));
            var reportPath = Path.Combine(results, "landing-verification.trx");
            if (!File.Exists(reportPath))
            {
                if (tests.ExitCode == TestHostExit.ZeroTests) continue;
                return Finish(LandVerification.Failure("tests", "fresh_test_report_missing_or_ambiguous"));
            }

            Infrastructure.Git.LandArtifactPaths.RequireNoLinks(reportPath);
            System.Xml.Linq.XDocument report;
            try { report = System.Xml.Linq.XDocument.Load(reportPath); }
            catch (Exception ex) when (ex is System.Xml.XmlException or IOException)
            { return Finish(LandVerification.Failure("tests", "invalid_test_report")); }

            var counters = report.Descendants().Where(e => e.Name.LocalName == "Counters").Take(2).ToArray();
            if (counters.Length != 1)
                return Finish(LandVerification.Failure("tests", "fresh_test_report_missing_or_ambiguous"));
            if (tests.ExitCode == TestHostExit.ZeroTests && (string?)counters[0].Attribute("executed") == "0"
                && (string?)counters[0].Attribute("failed") == "0")
                continue;
            if (!tests.Ok || !HasPassingTestCounters(counters[0], out var count))
                return Finish(LandVerification.Failure("tests", "no_confirmed_passing_tests"));
            executed += count;
        }

        return Finish(executed > 0 ? LandVerification.Success($"{passed}, tests {executed}/{executed}")
            : LandVerification.Failure("tests", "no_confirmed_passing_tests"));
    }

    // CARD-0612: the land worktree is cleaned with git clean -fdx. Install from this candidate and
    // run its whole-client lint script (eslint . --max-warnings 0) under the existing slot and journal.
    // Cold install + lint measured 168-275s. Seven minutes leaves 91s after a 389s build in a 15m land.
    internal static async Task<LandVerification> VerifyClientLintAsync(string worktree, ILandingChildObserver? observer,
        LandProcessRunner runProcess, TimeProvider clock, CancellationToken ct)
    {
        var client = Path.Combine(worktree, "client");
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(7), clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        var phase = "install";
        void Log(string message)
        {
            try { observer?.Line($"client-lint phase={phase} {message}"); } catch (Exception) { /* Secondary observation only. */ }
        }
        async Task<ProcessResult> NpmAsync(string[] args)
        {
            deadline.Token.ThrowIfCancellationRequested();
            var start = clock.GetTimestamp();
            Log("started");
            ProcessResult? result = null;
            try
            {
                // Use the same cancellable process tree and stream join as the build, including npm's children.
                result = OperatingSystem.IsWindows()
                    ? await runProcess(client, observer, deadline.Token, "cmd.exe", ["/d", "/c", "npm.cmd", .. args])
                    : await runProcess(client, observer, deadline.Token, "npm", args);
                deadline.Token.ThrowIfCancellationRequested();
                return result;
            }
            finally
            {
                Log($"elapsed_ms={clock.GetElapsedTime(start).TotalMilliseconds:F0} exit={result?.ExitCode?.ToString() ?? "interrupted"}");
            }
        }
        LandVerification Infrastructure(string reason, int? exitCode = null) =>
            LandVerification.Failure("client-lint-infrastructure", $"client lint {phase}: {reason}", exitCode);
        try
        {
            var verb = File.Exists(Path.Combine(client, "package-lock.json")) ? "ci" : "install";
            var install = await NpmAsync([verb, "--no-save", "--prefer-offline", "--no-audit", "--no-fund"]);
            // npm diagnostics can include registry details. Never forward install output into a landing.
            if (!install.Ok) return Infrastructure($"npm {verb} exited {install.ExitCode}", install.ExitCode);
            phase = "eslint";
            string[] workers = OperatingSystem.IsWindows() ? ["--concurrency", "4"] : [];
            var lint = await NpmAsync(["run", "lint", "--", "--cache", "--cache-strategy", "content",
                "--cache-location", "node_modules/.tmp/eslintcache", .. workers]);
            return lint.Ok ? LandVerification.Success("client lint OK") : LandVerification.Failure("client-lint", Output(lint), lint.ExitCode);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            return Infrastructure("seven-minute client lint budget expired");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            return Infrastructure(ex.GetType().Name);
        }
    }

    /// <summary>
    /// CARD-0669. Removes the disposable <c>antiphon-land-verify-&lt;guid&gt;</c> folder this call created.
    /// A link is not followed, another landing's folder is not named by this path, and a delete
    /// failure (a file a build child still holds) leaves the folder. The verification result stands.
    /// </summary>
    private static void ReleaseDisposableVerifyFolder(string output)
    {
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var full = Path.GetFullPath(output);
            var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            var parent = Path.GetDirectoryName(full);
            if (parent is null || !string.Equals(Path.TrimEndingDirectorySeparator(parent), temp, comparison))
                return;
            const string prefix = "antiphon-land-verify-";
            var name = Path.GetFileName(full);
            if (name.Length != prefix.Length + 32 || !name.StartsWith(prefix, StringComparison.Ordinal))
                return;
            foreach (var c in name.AsSpan(prefix.Length))
                if (c is < '0' or > 'f' || c is > '9' and < 'a') return;
            FileAttributes attributes;
            try { attributes = File.GetAttributes(full); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return; }
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                return;
            DeleteWithoutFollowingLinks(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file the build child still holds, or any other delete failure, leaves the folder.
        }
    }

    private static void DeleteWithoutFollowingLinks(string directory)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                if ((attributes & FileAttributes.Directory) != 0) Directory.Delete(entry, recursive: false);
                else File.Delete(entry);
                continue;
            }
            if ((attributes & FileAttributes.Directory) != 0) DeleteWithoutFollowingLinks(entry);
            else File.Delete(entry);
        }
        Directory.Delete(directory, recursive: false);
    }


    // Keep report interpretation independently testable from the child exit-code guard.
    internal static bool HasPassingTestCounters(System.Xml.Linq.XElement? counters, out int executed)
        => int.TryParse(counters?.Attribute("executed")?.Value, out executed) && executed != 0
            && counters?.Attribute("passed")?.Value == executed.ToString()
            && counters?.Attribute("failed")?.Value == "0";

    internal static Task<ProcessResult> RunProcessAsync(string cwd, ILandingChildObserver? observer,
        CancellationToken ct, string file, params string[] args)
        => RunProcessAsync(cwd, observer, ct, observer is null ? Process.Start : observer.Start, file, args);

    internal static async Task<ProcessResult> RunProcessAsync(string cwd, ILandingChildObserver? observer,
        CancellationToken ct, Func<ProcessStartInfo, Process?> startProcess, string file, params string[] args)
    {
        var start = new ProcessStartInfo { FileName = file, WorkingDirectory = cwd, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        if (string.Equals(file, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            // A reusable SDK server can inherit the journal lock, or be killed with the landing's tree.
            start.Environment["ANTIPHON_LINUX_COMPILER_POLICY"] = "0";
            start.Environment["UseSharedCompilation"] = "false";
            start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
            start.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
            var leaseDir = Antiphon.Build.LeaseTempDirectory.Ambient.Value;
            if (!string.IsNullOrEmpty(leaseDir))
                start.Environment["TMPDIR"] = leaseDir;
        }
        new Antiphon.Build.BuildDriverEnvironment().Apply(start);
        if (observer is not null) await observer.BeforeStartAsync(ct);
        Process process;
        try
        {
            process = startProcess(start) ?? throw new InvalidOperationException($"Could not start {file}.");
        }
        catch (Exception ex) when (observer is not null)
        {
            observer.StartFailed(ex);
            throw;
        }
        using var processLifetime = process;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            if (observer is not null) await observer.StartedAsync(process, ct);
            await process.WaitForExitAsync(ct);
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(stdout, stderr);
            if (observer is not null) await observer.ExitedAsync(process, CancellationToken.None);
            throw;
        }
        await Task.WhenAll(stdout, stderr);
        if (observer is not null) await observer.ExitedAsync(process, CancellationToken.None);
        try { observer?.Completed(); } catch (Exception) { /* Secondary observation only. */ }
        return new ProcessResult(process.ExitCode == 0, await stdout, await stderr) { ExitCode = process.ExitCode };
    }

    private static string Output(ProcessResult result) => (result.StdOut + "\n" + result.StdErr).Trim();

    private void Record(
        AgentTask task,
        OrchestrationStage stage,
        StageOutcomeKind outcome,
        int durationSeconds,
        string detail = "",
        string? @ref = null)
    {
        _store.AddStage(new StageOutcome
        {
            Id = Guid.NewGuid(),
            Stage = stage,
            Outcome = outcome,
            Source = StageOutcomeSource.Server,
            SubjectTaskId = task.Id,
            CardId = task.CardId,
            DurationSeconds = durationSeconds,
            Detail = Clip(detail),
            Ref = @ref,
            RecordedAt = _clock.GetUtcNow().UtcDateTime,
        });
    }

    /// <summary>CARD-1470: the Verify row names a recorded build-slot memory-floor wait or fallback.</summary>
    private static string VerifyDetail(AgentTaskLanding op, string passed) =>
        AgentTaskLandingProtocol.BuildSlotNote(op.VerificationCommand) is { } note
            ? AppendDetail(op.VerificationSkipReason ?? passed, "build-slot=" + note)
            : op.VerificationSkipReason ?? passed;

    internal static string Clip(string detail) =>
        detail.Length <= StageOutcome.DetailMaxLength
            ? detail
            : detail[..StageOutcome.DetailMaxLength];

    private Task PublishAsync(AgentTask task, CancellationToken ct) =>
        _eventBus.PublishToAllAsync("AgentTaskChanged", new { taskId = task.Id, rootId = task.RootTaskId }, ct);

    private static AgentTaskEvent Event(Guid taskId, AgentTaskEventType type, string detail, DateTime at) =>
        new() { Id = Guid.NewGuid(), AgentTaskId = taskId, Type = type, Detail = detail, At = at };

    internal sealed record ProcessResult(bool Ok, string StdOut, string StdErr)
    {
        /// <summary>CARD-1994: the child's own exit status; null when a fake did not record one.</summary>
        public int? ExitCode { get; init; }
    }
}

internal sealed record LandVerification(bool Ok, string Step, string Tail, string Description)
{
    /// <summary>CARD-1470: the build-slot memory-floor wait or fallback, recorded on the land operation.</summary>
    public BuildSlotMemoryWait? MemoryWait { get; init; }

    /// <summary>CARD-1995: the last 40 lines of the failing step, kept in full up to <see cref="LandVerificationFailure.StoredChars"/>.</summary>
    public string KeptOutput { get; init; } = "";

    /// <summary>CARD-0844: the child exit status, when this failure came from a process.</summary>
    public int? ExitCode { get; init; }
    public string? ArtifactsPath { get; init; }

    public static LandVerification Success(string description) => new(true, string.Empty, string.Empty, description);
    public static LandVerification Failure(string step, string full, int? exitCode = null)
    {
        var text = DiagnosticsRedactor.RedactWithPaths(full) ?? "";
        var tail = text.Length <= 1800 ? text : text[^1800..];
        return new(false, step, tail, string.Empty)
        {
            KeptOutput = LandVerificationFailure.LastLines(text),
            ExitCode = exitCode,
        };
    }
}

public sealed record LandRequestResult(Guid TaskId, string Status, Guid RequestId = default, string Notification = "tracked");
public enum LandRunResult { Complete, Held }
internal sealed record LandExecutionIdentity(Guid RequestId, int Attempt);
public sealed record LandFailureHandleResult(Guid DiagnosticId, string Code, string? ExceptionType, Guid RequestId, int Attempt);
