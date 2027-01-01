using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Git;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Durable checkpoints precede their dependent mutation. Publication is monotonic.
/// CARD-0688 (schema 3): the source is the task branch ref plus the reviewed SHA; the rebase and the
/// verification build run in the one detached land worktree; the push comes first and the canonical
/// checkout is fast-forwarded after publication. The task worktree is not touched until cleanup.
/// </summary>
public sealed class AgentTaskLandingProtocol(IAgentTaskLandingProtocolStore store, ILandingProtocolAdmissionReader admission, IUnitOfWork work,
    IRowLocks locks, ILandingGit git,
    IRepositoryMutationLease leases, IWorktreeManager worktrees, ILandingVerifier verifier, TimeProvider clock,
    IWorktreeCleanupJournal? cleanupJournal = null, ILogger<AgentTaskLandingProtocol>? logger = null,
    IOptions<GitSettings>? gitSettings = null, ILandWorkspace? landWorkspace = null,
    IOptions<LandingSettings>? landingSettings = null, IBuildSlotGate? buildSlots = null)
{
    private readonly AgentTaskLandingState _state = new();

    /// <summary>CARD-0688 D-11: wall seconds of this invocation's land-worktree reset(s), for the profile line.</summary>
    internal double? LastResetSeconds { get; private set; }

    /// <summary>Tests replace this. Production builds the driver in the land worktree under one build slot.</summary>
    internal IDerivedImpactIndexRegenerator IndexRegenerator { get; set; } = new DerivedImpactIndexRegenerator(buildSlots);
    internal Action<Guid>? TaskIdentityCompared { get; set; }

    /// <summary>The configured land worktree seam.</summary>
    internal ILandWorkspace? LandWorkspace { get; } = landWorkspace;

    public Task<LandingProtocolResult> RunAsync(AgentTask task, RepositoryLease lease, CancellationToken ct)
        => RunAsync(task, lease, null, ct);

    public async Task<LandingProtocolResult> RunAsync(AgentTask task, RepositoryLease lease,
        AgentTaskLandRequest? request, CancellationToken ct)
        => await RunCoreAsync(task, lease, request, false, null, null, ct);

    internal Task<LandingProtocolResult> PrepareAsync(AgentTask task, RepositoryLease lease,
        AgentTaskLandRequest request, CancellationToken ct)
        => RunCoreAsync(task, lease, request, true, null, null, ct);

    internal Task<LandingVerification> VerifyPreparedAsync(PreparedLandingVerification ticket, Guid windowId, CancellationToken ct)
        => verifier.VerifyAsync(ticket.Identity.WorktreePath, ticket.Filter,
            new(ticket.Identity.TaskId, ticket.Identity.OperationId, ticket.Identity.RequestId,
                CommonDirectory: ticket.Common, WindowId: windowId, TargetRef: ticket.Identity.TargetRef,
                LintClient: ticket.LintClient), ct);

    internal Task<LandingProtocolResult> ResumeAsync(AgentTask task, RepositoryLease lease,
        AgentTaskLandRequest request, PreparedLandingVerification ticket, LandingVerification verification, CancellationToken ct)
        => RunCoreAsync(task, lease, request, false, ticket, verification, ct);

    private async Task<LandingProtocolResult> RunCoreAsync(AgentTask task, RepositoryLease lease,
        AgentTaskLandRequest? request, bool deferVerification, PreparedLandingVerification? ticket,
        LandingVerification? completedVerification, CancellationToken ct)
    {
        if (task.RepairSourceTaskId is Guid repairOwner)
            throw new Application.Exceptions.ConflictException(
                LandApproval.RepairSourceOwnerRefusal(repairOwner),
                "repair_source_landing_owner_required");
        if (task.Role == AgentTaskRole.Mutation || task.SourceLandingOperationId is not null)
            throw new Application.Exceptions.ConflictException("Mutation snapshots cannot be landed.", "verification_publication_forbidden");
        AgentTaskLanding? op = task.ActiveLandingId is Guid id
            ? await store.RequireOperationAsync(id, task.Id, ct) : null;
        // CARD-1463: a ticketed re-entry whose owner no longer points at the ticket's operation still records
        // its refusal on that operation, as the single-pass protocol did when the pointer moved mid-verification.
        if (ticket is not null && op is null)
            op = await store.FindOperationAsync(ticket.Identity.OperationId, task.Id, ct);
        AgentTaskLanding? previousToReplace = null;
        try
        {
            if (task.RepoPath is null || task.WorktreePath is null || task.WorktreeBranch is null)
                throw new LandingRefusal("source_coordinates_missing");
            if (ticket is not null)
            {
                // CARD-1463: the owner row is judged against the ticket's operation first, as the in-lease
                // RecheckSourceAsync did before the window existed, so a task moved during verification refuses
                // as task_coordinates_changed rather than as a lease or pending-operation mismatch measured
                // against the moved coordinates.
                Require(op is not null && request is not null, "verification_ticket_changed");
                await store.ReloadAsync(op!, ct);
                await RequireTaskIdentityAsync(op!, ct);
            }
            TaskWorkspaceContext context;
            try { context = await admission.ResolveWorkspaceAsync(task, ct); }
            catch (Application.Exceptions.ConflictException ex) { throw new LandingRefusal(ex.Code!); }
            if (context.Kind == DesktopWorkspaceKind.RefOnly && context.PreparationState != TaskRefWorkspacePreparationState.Published)
                throw new LandingRefusal("ref_only_preparation_incomplete");
            var coordinates = new LandSourceCoordinates(task.Id, task.RepoPath, WindowsSlotCheckout.LandSourcePath(task)!,
                FullRef(task.WorktreeBranch), FullRef(task.MergeTargetRef ?? "master"))
            { DesktopWorkspaceKind = context.Kind, TaskRefWorkspaceBindingId = context.BindingId };
            if (context.Kind == DesktopWorkspaceKind.RefOnly
                && (request is not null && RefOnlyLandRecovery.IsUnsupported(request)
                    || op is not null && (op.RecoveryMode != LandRecoveryMode.None || op.ChildOperation == "source-adopt-reset")))
                throw new LandingRefusal("ref_only_land_recovery_unsupported");
            var common = await git.CommonDirectoryAsync(coordinates.RepositoryPath, ct);
            try { TaskWorkspaceContextResolver.RequireRepositoryIdentity(context, common); }
            catch (Application.Exceptions.ConflictException ex) { throw new LandingRefusal(ex.Code!); }
            Require(leases.Owns(lease, common), "repository_lease_required");
            if (ticket is not null)
            {
                await store.ReloadAsync(request!, ct);
                await ValidateTicketAsync(task, op!, request!, ticket, ct);
            }
            if (op is not null)
            {
                await store.ReloadAsync(op, ct);
                Require(op.SchemaVersion is 1 or 2 or 3, "landing_schema_unsupported");
                Require(op.Active, "landing_operation_inactive");
                if (op.ChildOperation is not null)
                {
                    Require(op.ChildProcessId is not null && op.ChildProcessStartTicks is not null,
                        "interrupted_process_requires_inspection");
                    var alive = await git.IsProcessAliveAsync(op.ChildProcessId!.Value, op.ChildProcessStartTicks!.Value, ct);
                    Require(alive == false, "interrupted_process_requires_inspection");
                    op.ChildOperation = null;
                    op.ChildProcessId = null;
                    op.ChildProcessStartTicks = null;
                    await SaveAsync(op, ct);
                }
                var published = _state.HasPublication(op);
                if (op.SchemaVersion != 3 && !published
                    && op.Phase is not (LandPhase.LocalTargetAdvanced or LandPhase.PushStarted or LandPhase.Refused))
                    // CARD-0688 D-7: the old protocol's unpublished work resumes only where both protocols coincide.
                    throw new LandingRefusal("landing_schema_superseded");
                if (op.SchemaVersion == 3 && op.Phase == LandPhase.RebaseStarted)
                    // D-3: the land worktree is disposable; the next request's reset is the inspection.
                    throw new LandingRefusal("interrupted_rebase");
                if (op.Phase >= LandPhase.TargetAdvanceStarted && op.Phase != LandPhase.Refused)
                {
                    RequireCoordinates(op, coordinates, common);
                    Require(await git.DestinationAsync(coordinates.RepositoryPath, coordinates.TargetFullRef, ct)
                        == Destination(op), "remote_configuration_changed");
                }
                else if (op.Phase == LandPhase.Verified && !published
                    && request is not null && request.Id != op.ApprovalLandRequestId
                    && await PreparationChangedAsync(op, coordinates, request.VerifyFilter ?? task.LandVerifyFilter, ct))
                {
                    previousToReplace = op;
                    op = null;
                }
                else if (op.Phase == LandPhase.Refused)
                {
                    var explicitRequest = request is not null
                        && GitObjectId.IsFull(request.ExpectedSourceSha)
                        && (op.ApprovalLandRequestId is null || request.Id != op.ApprovalLandRequestId);
                    Require(_state.CanReplaceRefused(op, explicitRequest, true),
                        op.LastReason ?? "refused_operation_requires_new_evidence");
                    previousToReplace = op;
                    op = null;
                }
                else
                {
                    RequireCoordinates(op, coordinates, common);
                    Require(await git.DestinationAsync(coordinates.RepositoryPath, coordinates.TargetFullRef, ct)
                        == Destination(op), "remote_configuration_changed");
                }
            }

            if (request is { CleanupOnly: true })
            {
                Require(request.RequiredLandingOperationId is Guid required && op is not null && op.Id == required
                    && _state.HasPublication(op), "cleanup_only_operation_mismatch");
            }

            if (op is not null && _state.HasPublication(op))
            {
                op.Mode = LandOperationMode.CleanupRetry;
                op.CleanupStartedAt = Now();
                op.CleanupCompletedAt = null;
                await SaveAsync(op, ct);
                return await CleanupAsync(op, lease, request, ct);
            }

            if (op is null)
            {
                // The resolver creates operations; this path replaces one for an explicit, already-resolved request.
                Require(request is not null && GitObjectId.IsFull(request.ExpectedSourceSha),
                    "legacy_review_binding_required");
                var approval = request!;
                if (approval.RecoveryMode == LandRecoveryMode.None)
                    await RecheckFinalVerificationAsync(task.Id, approval.ReviewEvidenceId, approval.ExpectedSourceSha, ct);
                else
                {
                    var recoverySource = await store.FindTaskAsync(approval.RecoverySourceTaskId, ct);
                    Require(recoverySource is not null && approval.ReviewEvidenceId is not null,
                        "recovery_authority_changed");
                    try
                    {
                        await admission.LoadRecoveryEvidenceAsync(approval.ReviewEvidenceId!.Value,
                            approval.ExpectedSourceSha!, recoverySource!, approval.RecoveryMode, ct);
                    }
                    catch (Antiphon.Server.Application.Exceptions.ConflictException ex)
                    {
                        throw new LandingRefusal(ex.Code ?? "recovery_review_invalid", ex.Message);
                    }
                }
                Require(approval.SourceResolutionState == LandSourceResolutionState.Resolved
                    && approval.ResolvedSourceSha == approval.ExpectedSourceSha
                    && GitObjectId.IsFull(approval.RemoteSourceSha) && approval.RemoteSourceFingerprint is { Length: 64 }
                    && GitObjectId.IsFull(approval.LocalBeforeSha), "source_resolution_required");
                var created = await LandOperationFactory.CreateAsync(git, RequireWorkspace(), Now(), task, approval,
                    coordinates, common, previousToReplace, ct);
                Require(created.Operation is not null, created.Reason ?? "landing_io_error");
                op = created.Operation!;
                await PersistNewOperationAsync(task, op, previousToReplace, ct);
            }
            else
            {
                // CARD-1449: a fresh entry that finds this operation mid-flight is a resumption. The
                // ticketed pass after the verification window re-enters with the operation this same
                // run created or already relabelled, so it keeps the mode it has (Fresh stays Fresh).
                if (ticket is null && (op.SourcePinned || op.Phase != LandPhase.Inspected))
                    op.Mode = LandOperationMode.ResumePublication;
                // A saved push may have reached the endpoint even when its acknowledgement was lost.
                // Check the immutable approval and recovery evidence before observing the exact saved
                // payload. A moved source must not hide a publication that already happened.
                if (op.Phase == LandPhase.PushStarted)
                {
                    RequireSourceSnapshot(op);
                    await RecheckApprovalAsync(op, request, ct, skipRecoverySourceFreshness: true);
                    await RecheckSourceIdentityAndPinsAsync(op, ct);
                    Require(GitObjectId.IsFull(op.VerifiedSourceSha), "verified_source_missing");
                    var savedTarget = await ObserveAsync(op, op.VerifiedSourceSha!, ct);
                    if (savedTarget.ContainsSource)
                    {
                        await ConfirmAsync(op, savedTarget,
                            op.PushExitCode == 0 ? LandPublicationOutcome.Landed : LandPublicationOutcome.AlreadyPresent, ct);
                        return await CleanupAsync(op, lease, request, ct);
                    }
                }
                await RecheckApprovalAsync(op, request, ct);
                await RecheckRemoteSourceAsync(op, ct);
                await RecheckSourceAsync(op, ct);
                await SaveAsync(op, ct);
            }

            if (op.Phase == LandPhase.Inspected)
            {
                await RecheckApprovalAsync(op, request, ct);
                await RecheckSourceAsync(op, ct);
                await PinAsync(op, "source", op.OriginalSourceSha, ct);
                op.SourcePinned = true;
                await SaveAsync(op, ct);
                await PinAsync(op, "target-before", op.TargetBeforeSha, ct);
                op.TargetPinned = true;
                await TransitionAsync(op, LandPhase.RecoveryPinned, ct);
            }
            var landReady = false;
            if (op.Phase == LandPhase.RecoveryPinned)
            {
                await RecheckApprovalAsync(op, request, ct);
                await RecheckSourceAsync(op, ct);
                if (await IsAncestorAsync(op.RepositoryPath, InputSha(op), op.TargetBeforeSha, ct))
                {
                    // The observed remote target already carries the reviewed commit.
                    var remote = await RecheckRemoteSourceAndObserveAsync(op, InputSha(op), ct);
                    if (!remote.ContainsSource)
                        throw new LandingRefusal("remote_changed_before_push", remote.Sha);
                    await RecheckSourceAsync(op, ct);
                    op.VerifiedSourceSha = InputSha(op);
                    op.VerifiedAt = Now();
                    op.VerificationSkipReason = "exact_remote_containment";
                    await TransitionAsync(op, LandPhase.Verified, ct);
                    await ConfirmAsync(op, remote, LandPublicationOutcome.AlreadyPresent, ct);
                    return await CleanupAsync(op, lease, request, ct);
                }
                await RecheckRemoteSourceAsync(op, ct);
                await RecheckSourceAsync(op, ct);
                var input = InputSha(op);
                var direct = AgentTaskLandingState.CanPrepareDirectly(op) && await IsPublicationMergeAsync(op, input, ct);
                var land = direct ? await PrepareLandWorktreeAsync(op, input, ct) : await PrepareRebaseWorktreeAsync(op, input, ct);
                string? preparedHead = input;
                if (!direct)
                {
                    op.RebaseStartedAt = Now();
                    await TransitionAsync(op, LandPhase.RebaseStarted, ct);
                    await RecheckApprovalAsync(op, request, ct);
                    await RecheckSourceAsync(op, ct);
                    var (rebase, files, retried) = await ReplayAsync(op, land, ct);
                    string? regeneratedHead = null;
                    if (!rebase.Succeeded)
                    {
                        if (retried && files.Length > 0)
                        {
                            await AbortRebaseAsync(op, land, ct);
                            op.Publication = LandPublicationOutcome.Refused;
                            return RefuseRebaseConflict(op, files) with
                            {
                                IsReapplyConflict = true,
                                Detail = $"Landing conflicted in {ConflictFileSummary(files)} while restoring a reverted patch. "
                                    + "Use a Merge-role task to integrate the reviewed source at the target tip.",
                            };
                        }
                        // FT-5: the derived-impact index is the only conflict this land resolves, and only when
                        // the candidate is linear. Every other path aborts first, then scans, as before.
                        var resolved = false;
                        if (DerivedImpactIndexRegen.IsOnlyIndex(files))
                        {
                            var attempt = await TryResolveIndexOnlyAsync(op, land, ct);
                            if (attempt.Refusal is not null)
                                return attempt.Refusal;
                            if (attempt.Continued is not null)
                            {
                                rebase = attempt.Continued;
                                var regenerated = await RegenerateIndexAsync(op, land, ct);
                                if (regenerated.Refusal is not null)
                                    return regenerated.Refusal;
                                regeneratedHead = regenerated.Head;
                                resolved = true;
                            }
                        }
                        if (!resolved)
                        {
                            await AbortRebaseAsync(op, land, ct);
                            // CARD-1637: ordinary replay flattens internal merges. When that conflicts, a
                            // rebase resolver would redo what the merge already resolved; name the Merge-role path.
                            if (files.Length > 0 && await HasMergeCommitsAsync(op.RepositoryPath, op.TargetBeforeSha, InputSha(op), ct))
                            {
                                var contained = await IsAncestorAsync(op.RepositoryPath, op.TargetBeforeSha, InputSha(op), ct);
                                op.LastReason = MergeRoleReason;
                                _state.Transition(op, LandPhase.Refused, Now());
                                // CARD-2448 D-1: return the unmerged paths so the land service blocks the owner,
                                // leaves the request NeedsResolution and spawns the Merge-role child.
                                return new(op, op.LastReason, files) { Detail = MergeRoleDetail(op, contained, files) };
                            }
                            op.LastReason = files.Length > 0 ? "rebase_conflict" : "rebase_failed";
                            _state.Transition(op, LandPhase.Refused, Now());
                            return new(op, op.LastReason, files);
                        }
                    }
                    else if (await IndexMayBeStaleAsync(op, land, ct))
                    {
                        // CARD-2706: a clean rebase regenerates the index when the landed change moves a builder input.
                        // CARD-2723: without the toolchain it lands the reviewed commits as they are, with a Warning.
                        var regenerated = await RegenerateIndexAsync(op, land, ct, clean: true, request?.Id);
                        if (regenerated.Refusal is not null)
                            return regenerated.Refusal;
                        regeneratedHead = regenerated.Head;
                    }
                    preparedHead = regeneratedHead ?? rebase.RebaseHeadSha;
                    Require(preparedHead is not null, "interrupted_rebase");
                }
                await RecheckSourceAsync(op, ct);
                Require(await CommitAsync(land, "HEAD", ct) == preparedHead, "land_worktree_changed");
                op.RebasedSourceSha = preparedHead;
                await PinAsync(op, "prepared", op.RebasedSourceSha, ct);
                op.PreparedPinned = true;
                op.PreparedAt = Now();
                await TransitionAsync(op, LandPhase.Prepared, ct);
                // Only now does the build worktree move, once, from the previous candidate to this one.
                if (!direct) await PrepareLandWorktreeAsync(op, preparedHead!, ct);
                landReady = true;
            }
            if (op.Phase == LandPhase.Prepared)
            {
                await RecheckApprovalAsync(op, request, ct);
                await RecheckSourceAsync(op, ct);
                if (ticket is not null)
                {
                    RecordBuildSlot(op, completedVerification, request?.Id);
                    if (completedVerification?.Passed != true)
                        await RememberFailureAsync(op, completedVerification, ct);
                    RequireVerification(completedVerification, op.RebasedSourceSha);
                    op.VerificationPassed = true;
                }
                else
                {
                op.VerificationStartedAt = Now();
                var decision = await new LandVerificationPolicy(git).DecideAsync(op.RepositoryPath,
                    op.TargetFullRef, op.TargetBeforeSha, op.RebasedSourceSha, op.VerificationFilter,
                    landingSettings?.Value.ForceVerificationBuild ?? false, ct);
                op.VerificationPassed = false;
                op.VerificationSkipReason = null;
                op.VerificationCommand = decision.Skip
                    ? $"Skipped({decision.Reason}); target={op.TargetBeforeSha}; candidate={op.RebasedSourceSha}; graph={decision.Graph}; trust={decision.Trust}"
                    : null;
                try { logger?.LogInformation(
                    "Landing verification decision task {TaskId} operation {OperationId} request {RequestId} reason {Reason} target {TargetSha} candidate {CandidateSha}",
                    op.TaskId, op.Id, request?.Id, decision.Reason, op.TargetBeforeSha, op.RebasedSourceSha); } catch (Exception) { }
                await SaveAsync(op, ct);
                if (decision.Skip)
                {
                    op.VerificationSkipReason = decision.Reason;
                    try { logger?.LogInformation("Landing verifier skipped task {TaskId} operation {OperationId} request {RequestId}; no child",
                        op.TaskId, op.Id, request?.Id); } catch (Exception) { }
                }
                else
                {
                    if (decision.LintClient is not bool lintClient)
                        throw new LandingRefusal("client_lint_infrastructure", "cannot read pinned verification diff");
                    await RefuseKnownBrokenTargetAsync(op, ct);
                    // On a resume, another land may have moved the land worktree or a killed build left files in it.
                    var land = landReady ? op.LandWorktreePath! : await PrepareLandWorktreeAsync(op, op.RebasedSourceSha!, ct);
                    op.VerificationCommand = $"{LandVerificationProjects.Describe(land, op.VerificationFilter)}; policy={decision.Reason}";
                    if (lintClient) op.VerificationCommand += "; client: npm run lint";
                    await SaveAsync(op, ct);
                    if (deferVerification && request is not null)
                        return new(op, null, []) { Verification = (await CaptureTicketAsync(op, request, ct)).Ticket with { LintClient = lintClient } };
                    var verification = await verifier.VerifyAsync(land, op.VerificationFilter,
                        new(op.TaskId, op.Id, request?.Id, CommonDirectory: common, TargetRef: op.TargetFullRef,
                            LintClient: lintClient), ct);
                    RecordBuildSlot(op, verification, request?.Id);
                    if (!verification.Passed)
                        await RememberFailureAsync(op, verification, ct);
                    RequireVerification(verification, op.RebasedSourceSha);
                    op.VerificationPassed = true;
                }
                }
                await RecheckSourceAsync(op, ct);
                op.VerifiedSourceSha = op.RebasedSourceSha;
                op.VerifiedAt = Now();
                await TransitionAsync(op, LandPhase.Verified, ct);
            }
            if (op.Phase is LandPhase.Verified or LandPhase.LocalTargetAdvanced or LandPhase.PushStarted)
            {
                await RecheckApprovalAsync(op, request, ct);
                var beforePush = await RecheckRemoteSourceAndObserveAsync(op, op.VerifiedSourceSha!, ct,
                    () => RecheckSourceAsync(op, ct));
                if (!beforePush.ContainsSource)
                {
                    // The pre-push observation is the CAS: a plain push of a descendant of the observed tip.
                    var baseline = op.RemoteBeforeSha ?? op.TargetBeforeSha;
                    if (beforePush.Sha != baseline)
                        throw new LandingRefusal("remote_changed_before_push", beforePush.Sha);
                    await RecheckSourceAsync(op, ct);
                    if (op.Phase != LandPhase.PushStarted)
                    {
                        op.PushStartedAt = Now();
                        await TransitionAsync(op, LandPhase.PushStarted, ct);
                    }
                    await RecheckSourceAsync(op, ct);
                    var pushed = await OwnedAsync(op, "push", started =>
                        git.PushOwnedAsync(op.RepositoryPath, Destination(op), op.VerifiedSourceSha!, started, ct), ct);
                    op.PushExitCode = pushed.ExitCode;
                    await SaveAsync(op, ct);
                    beforePush = await ObserveAsync(op, op.VerifiedSourceSha!, ct);
                    if (!beforePush.ContainsSource)
                    {
                        // A rejected push is a target race only when this re-observation shows the tip moved.
                        // A successful push that the remote does not contain stays push_unconfirmed.
                        if (!pushed.Succeeded && beforePush.Sha != baseline)
                            throw new LandingRefusal("remote_changed_before_push", beforePush.Sha);
                        Require(false, pushed.Succeeded ? "push_unconfirmed" : "push_rejected");
                    }
                }
                await ConfirmAsync(op, beforePush,
                    op.PushExitCode == 0 ? LandPublicationOutcome.Landed : LandPublicationOutcome.AlreadyPresent, ct);
            }
            Require(_state.HasPublication(op), "publication_unconfirmed");
            return await CleanupAsync(op, lease, request, ct);
        }
        catch (Exception ex) when (ex is LandingRefusal or IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Durable publication is FailRequestAsync's job: swallowing here would settle as
            // a normal land with LastReason=landing_io_error and skip the interrupted-after-publication path.
            if (op is not null && _state.HasPublication(op)) throw;
            var reason = ex is LandingRefusal ? ex.Message : "landing_io_error";
            var detail = ex is LandingRefusal refusal ? refusal.Detail : null;
            if (op is not null)
            {
                op.LastReason = reason;
                // RebaseStarted is not resumable: a lock refusal after abort (or a rebase that
                // never started) must become Refused, or the next POST hits interrupted_rebase.
                // RecoveryPinned / Inspected / Prepared keep lock codes excluded so V-8 stays pinned.
                // CARD-0688: superseded schema-2 work, and a schema-3 remote that moved before the push
                // (nothing published; the next request rebases onto the new tip), are terminal too.
                var lockCode = reason is GitIndexLock.StaleCode or GitIndexLock.HeldCode;
                if (op.Phase != LandPhase.Refused && (op.Phase == LandPhase.RebaseStarted
                    || (op.Phase is LandPhase.Inspected or LandPhase.RecoveryPinned or LandPhase.Prepared && !lockCode)
                    || reason == "landing_schema_superseded"
                    || op.SchemaVersion == 3 && reason == "remote_changed_before_push"
                        && op.Phase is LandPhase.Verified or LandPhase.PushStarted
                    || op.SchemaVersion != 3
                        && (reason is "remote_changed_before_push" or "source_changed")
                        && op.Phase is LandPhase.LocalTargetAdvanced or LandPhase.PushStarted))
                {
                    op.Publication = LandPublicationOutcome.Refused;
                    _state.Transition(op, LandPhase.Refused, Now());
                }
                // The caller commits terminal evidence, event, stages and pending state together.
                op.UpdatedAt = Now();
                op.ConcurrencyToken = Guid.NewGuid();
            }
            return new(op, reason, []) { Detail = detail };
        }
    }

    internal Task<WorktreeCleanupEvidence> ReadCleanupEvidenceAsync(Guid operationId, Guid requestId, CancellationToken ct) =>
        cleanupJournal?.ReadEvidenceAsync(operationId, requestId, ct) ?? Task.FromResult(new WorktreeCleanupEvidence(null, null));

    private async Task<LandingProtocolResult> CleanupAsync(AgentTaskLanding op, RepositoryLease lease,
        AgentTaskLandRequest? request, CancellationToken ct)
    {
        if (op.Phase == LandPhase.PublicationConfirmed)
        {
            await AdvanceCanonicalAsync(op, ct);
            op.CleanupStartedAt = Now();
            op.ExpectedDeletionSha = AgentTaskLandingState.ExpectedDeletion(op);
            op.Cleanup = LandCleanupStatus.Pending;
            await TransitionAsync(op, LandPhase.CleanupStarted, ct);
        }
        // CARD-2140 S3a: a direct slot is the runner's; land never removes or reads it.
        if (op.SourceDesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly || WindowsSlotCheckout.IsReleased(op.WorktreePath))
        {
            if (op.SourceDesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
                Require(op.SourceTaskRefWorkspaceBindingId is not null && op.GitDirectory is null, "ref_only_binding_required");
            op.DesktopCleanupDisposition = DesktopCleanupDisposition.NotRequired;
            op.DirectoryRemoved = false;
            op.RegistrationRemoved = false;
            op.BranchRemoved = false;
            op.Cleanup = LandCleanupStatus.Complete;
            op.CleanupCompletedAt = Now();
            op.LastReason = null;
            if (op.Phase != LandPhase.Complete) _state.Transition(op, LandPhase.Complete, Now());
            return new(op, null, []);
        }
        WorktreeRemoval removed;
        try
        {
            if (request is null || cleanupJournal is null)
                removed = new(false, false, false, "cleanup_request_journal_required");
            else
            {
                // D-6: the branch and worktree identity is ExpectedDeletionSha; containment is proven for the landed SHA.
                var attempt = await cleanupJournal.GetOrCreateAsync(new(request.Id, op.Id, op.TaskId,
                    op.RepositoryPath, op.WorktreePath, op.CommonDirectory, op.GitDirectory,
                    op.SourceFullRef, op.TargetFullRef, op.ExpectedDeletionSha!, op.TargetBeforeSha), ct);
                var context = new WorktreeCleanupContext(attempt.Id, request.Id, op.Id, op.TaskId);
                var cardDone = request.CleanupOnly ? await store.FindCleanupEndpointAsync(request.Id, op.TaskId, op.Id, ct) : null;
                removed = await worktrees.TryRemoveAsync(new(WorktreeRemovalPurpose.Publication, Coordinates(op),
                    op.CommonDirectory, op.GitDirectory, op.ExpectedDeletionSha!, op.TargetBeforeSha, op.Id, lease,
                    CleanupContext: context, LandedSha: op.VerifiedSourceSha,
                    CardDoneEndpointId: cardDone?.Id, HasDeletionIntent: cardDone?.IntentAt is not null), ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { removed = new(false, false, false, "cleanup_evidence_storage_unavailable"); }
        op.DirectoryRemoved = removed.DirectoryGone;
        op.RegistrationRemoved = removed.Unregistered;
        op.BranchRemoved = removed.BranchDeleted;
        op.LastReason = removed.Residue is null ? null : WorktreeCleanupPresentation.Clip(removed.Residue, 400);
        // CARD-1446 D-4 (S4c): an explicit retry of an Abandoned cleanup that refuses again stays Abandoned,
        // so the daily Publication lane does not pick it up a fourth time; a clean retry completes it.
        op.Cleanup = removed.IsClean ? LandCleanupStatus.Complete
            : op.Cleanup == LandCleanupStatus.Abandoned ? LandCleanupStatus.Abandoned : LandCleanupStatus.Refused;
        op.CleanupCompletedAt = Now();
        // The terminal cleanup evidence is committed with the outcome event and pending-task
        // changes by AgentTaskLandService. Until then the saved cleanup intent supports retry.
        if (removed.IsClean && op.Phase != LandPhase.Complete) _state.Transition(op, LandPhase.Complete, Now());
        // CARD-0665 D-8: LastReason keeps the bare code; the protected paths or retained count ride beside it.
        return new(op, removed.Residue, []) { Detail = removed.Detail };
    }

    /// <summary>
    /// CARD-0688 D-4/D-5: after publication, fast-forward the canonical checkout as one known path. Every
    /// failure is a recorded residue reason, never a refusal: publication is already confirmed and final.
    /// </summary>
    private async Task AdvanceCanonicalAsync(AgentTaskLanding op, CancellationToken ct)
    {
        if (op.CanonicalAdvancedAt is not null || op.CanonicalAdvanceReason is not null) return;
        op.CanonicalAdvanceStartedAt ??= Now();
        await SaveAsync(op, ct);
        string? reason;
        try { reason = await CanonicalAdvanceAsync(op, ct); }
        catch (Exception ex) when (ex is LandingRefusal or IOException or UnauthorizedAccessException
            or ArgumentException or TimeoutException)
        { reason = ex is LandingRefusal refusal && refusal.Message.StartsWith("canonical_", StringComparison.Ordinal)
            ? refusal.Message : "canonical_advance_failed"; }
        if (reason is null) op.CanonicalAdvancedAt = Now();
        else
        {
            op.CanonicalAdvanceReason = reason;
            try { logger?.LogWarning("Land {OperationId} published but did not advance the canonical checkout: {Reason} ({Checkout})",
                op.Id, reason, op.TargetCheckoutPath ?? op.RepositoryPath); } catch (Exception) { }
        }
        await SaveAsync(op, ct);
    }

    private async Task<string?> CanonicalAdvanceAsync(AgentTaskLanding op, CancellationToken ct)
    {
        var (reason, checkout) = await CanonicalDecisionAsync(op, ct);
        op.TargetCheckoutRecorded = true;
        op.TargetCheckoutPath = checkout;
        if (reason is not null) return reason;
        var verified = op.VerifiedSourceSha!;
        var current = checkout is null
            ? await CommitAsync(op.RepositoryPath, op.TargetFullRef, ct)
            : await CommitAsync(checkout, "HEAD", ct);
        if (current == verified)
        {
            // Already advanced is also a proven local identity (including schema-2 recovery).
            op.LocalTargetAfterSha = current;
            return null;
        }
        if (!await IsAncestorAsync(op.RepositoryPath, current, verified, ct)) return "canonical_diverged";
        // CARD-0642 R1 carried over: the HEAD-file read is the last check before the mutation, because another
        // process can switch a worktree onto the target unseen while the ancestry check runs.
        var (again, currentCheckout) = ScanTarget(op);
        if (again is not null) return again;
        if (!GitIndexLock.PathsEqual(checkout, currentCheckout))
            return "canonical_checkout_changed";
        LandingGitResult advanced;
        if (checkout is null)
            advanced = await MutateAsync(op, op.RepositoryPath,
                ["update-ref", "--no-deref", op.TargetFullRef, verified, current], ct);
        else
        {
            advanced = await MutateAsync(op, checkout, ["-c", "merge.autoStash=false", "merge", "--ff-only", verified], ct);
            if (!advanced.Succeeded && await TryIndexLockRefusalAsync(checkout, ct) is not null) return "canonical_index_lock";
        }
        if (!advanced.Succeeded) return "canonical_advance_failed";
        var after = checkout is null
            ? await CommitAsync(op.RepositoryPath, op.TargetFullRef, ct)
            : await CommitAsync(checkout, "HEAD", ct);
        if (after != verified) return "canonical_advance_failed";
        op.LocalTargetAfterSha = verified;
        return null;
    }

    /// <summary>
    /// D-5: HEAD files (no git) prove the target is checked out nowhere but the main checkout, then the main
    /// checkout's lock, sequencer and dirtiness are read once. A null checkout means the target is checked out
    /// nowhere and moves by <c>update-ref</c>. Separate from the mutation so each decision is testable alone.
    /// </summary>
    private async Task<(string? Reason, string? Checkout)> CanonicalDecisionAsync(AgentTaskLanding op, CancellationToken ct)
    {
        var (reason, checkout) = ScanTarget(op);
        if (reason is not null || checkout is null) return (reason, checkout);
        if (await TryIndexLockRefusalAsync(checkout, ct) is not null) return ("canonical_index_lock", checkout);
        if (await git.HasActiveSequencerAsync(checkout, ct)) return ("canonical_active_sequencer", checkout);
        var status = await git.StatusVerdictAsync(checkout,
            ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=none"], ct);
        if (!status.Succeeded || status.Output.Length != 0) return ("canonical_checkout_dirty", checkout);
        return (null, checkout);
    }

    private IReadOnlyList<LandingHeadFile> HeadsOf(AgentTaskLanding op) =>
        LandWorkspace?.ScanHeadFiles(op.CommonDirectory) ?? LandingHeadFiles.Scan(op.CommonDirectory);

    /// <summary>The file-only half of the decision: the target is checked out in the main checkout (its path),
    /// nowhere (null) or elsewhere / unknowably (a residue reason). An unreadable main HEAD is never "nowhere".</summary>
    private (string? Reason, string? Checkout) ScanTarget(AgentTaskLanding op)
    {
        var heads = HeadsOf(op);
        var elsewhere = heads.FirstOrDefault(h => !h.IsMain && h.SymbolicRef == op.TargetFullRef);
        if (elsewhere is not null) return ("target_checked_out_elsewhere", elsewhere.WorktreePath ?? elsewhere.AdminDirectory);
        var unknown = heads.FirstOrDefault(h => h.SymbolicRef is null && h.Sha is null);
        if (unknown is not null) return ("canonical_checkout_unknown", unknown.WorktreePath ?? unknown.AdminDirectory);
        var main = heads.First(h => h.IsMain);
        if (main.SymbolicRef != op.TargetFullRef) return (null, null);
        return main.WorktreePath is null ? ("canonical_checkout_unknown", null) : (null, main.WorktreePath);
    }

    private ILandWorkspace RequireWorkspace() => LandWorkspace ?? throw new LandingRefusal("land_worktree_root_unavailable");

    /// <summary>D-3/D-10: reset the land worktree (or its rebase sibling, <paramref name="path"/>) to <paramref name="sha"/>
    /// (owned children), then refuse a live index lock.</summary>
    private async Task<string> PrepareLandWorktreeAsync(AgentTaskLanding op, string sha, CancellationToken ct, string? path = null)
    {
        Require(!string.IsNullOrWhiteSpace(op.LandWorktreePath), "land_worktree_root_unavailable");
        path ??= op.LandWorktreePath!;
        var started = clock.GetTimestamp();
        var ready = await RequireWorkspace().EnsureAsync(op.RepositoryPath, path, sha,
            (directory, arguments, token) => MutateAsync(op, directory, arguments, token), ct);
        LastResetSeconds = (LastResetSeconds ?? 0) + clock.GetElapsedTime(started).TotalSeconds;
        if (ready.Reason is not null) throw new LandingRefusal(ready.Reason, ready.Detail);
        if (op.Phase == LandPhase.RecoveryPinned) op.LandWorkspaceReadyAt = Now();
        await SaveAsync(op, ct);
        await RequireNoIndexLockAsync(path, ct);
        return path;
    }

    /// <summary>
    /// The rebase sibling of the land worktree at <paramref name="input"/>. A rebase first rewinds to the reviewed
    /// commit's old base, and every rewound file gets a new write time, so in the land worktree the build would
    /// recompile projects whose content did not change. The land worktree is only created here when it is missing (a
    /// foreign directory refuses now, not after the rebase) or probed for a held lock.
    /// </summary>
    private async Task<string> PrepareRebaseWorktreeAsync(AgentTaskLanding op, string input, CancellationToken ct)
    {
        Require(!string.IsNullOrWhiteSpace(op.LandWorktreePath), "land_worktree_root_unavailable");
        var land = op.LandWorktreePath!;
        if (Path.Exists(Path.Combine(land, ".git"))) await RequireNoIndexLockAsync(land, ct);
        else await PrepareLandWorktreeAsync(op, op.TargetBeforeSha, ct);
        return await PrepareLandWorktreeAsync(op, input, ct, ILandWorkspace.RebasePathFor(land));
    }

    private async Task<(PreparedLandingVerification Ticket, IReadOnlyList<LandingRegistration> Registrations)> CaptureTicketAsync(
        AgentTaskLanding op, AgentTaskLandRequest request, CancellationToken ct)
    {
        var admin = await git.RunAsync(op.LandWorktreePath!, ["rev-parse", "--absolute-git-dir"], ct);
        Require(admin.Succeeded, "land_worktree_identity_changed");
        var registrations = await git.LiveRegistrationsAsync(op.RepositoryPath, ct);
        if (op.SourceDesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
            Require(!registrations.Any(r => r.Branch == op.SourceFullRef), "ref_only_source_registered");
        return (new(new(op.TaskId, request.Id, request.Attempt, op.Id, op.RebasedSourceSha!, op.LandWorktreePath!,
                op.WorktreePath, op.SourceFullRef, op.TargetFullRef),
            op.RepositoryPath, op.CommonDirectory, admin.Output.Trim(), op.TargetBeforeSha, Destination(op),
            op.VerificationFilter, request.ExpectedSourceSha, request.ReviewEvidenceId, request.RecoveryMode,
            request.RecoverySourceTaskId, op.RecoveryRefPrefix,
            // A branch switch in the task checkout is cleanup residue (CARD-1463). Bind its
            // registration path independently of its current branch; other registrations still fence resume.
            registrations.Where(r => r.Branch == op.SourceFullRef
                    || op.SourceDesktopWorkspaceKind == DesktopWorkspaceKind.Checkout && SamePath(r.Path, op.WorktreePath))
                .Select(r => r.Path).Order(StringComparer.Ordinal).ToArray(),
            op.SourceDesktopWorkspaceKind == DesktopWorkspaceKind.Checkout && Directory.Exists(op.WorktreePath)
                ? await git.CanonicalDirectoryAsync(op.WorktreePath, ct) : null)
        {
            SourceDesktopWorkspaceKind = op.SourceDesktopWorkspaceKind,
            SourceTaskRefWorkspaceBindingId = op.SourceTaskRefWorkspaceBindingId,
        },
            registrations);
    }

    private async Task ValidateTicketAsync(AgentTask task, AgentTaskLanding op, AgentTaskLandRequest request,
        PreparedLandingVerification ticket, CancellationToken ct)
    {
        // A competing drain can record its wait while this coordinator retains the
        // genuine execution lease. Its hold does not replace this request or ticket.
        var executing = request.State == LandRequestState.Running
            || request.State == LandRequestState.Held && request.HoldReasonCode == "land_execution_busy";
        Require(request.IsPending && executing
            && task.CurrentLandRequestId == request.Id && task.ActiveLandingId == op.Id
            && task.LandAttempt == request.Attempt && LandApproval.RequestStatusEligible(task, request)
            && op.Active && op.Phase == LandPhase.Prepared, "verification_ticket_changed");
        Require(LandRequestSourceIdentity.Matches(request, Coordinates(op)), "verification_ticket_changed");
        var (current, registrations) = await CaptureTicketAsync(op, request, ct);
        Require(current.Identity == ticket.Identity && current.Repository == ticket.Repository && current.Common == ticket.Common
            && current.LandGitDirectory == ticket.LandGitDirectory && current.TargetBeforeSha == ticket.TargetBeforeSha
            && current.Destination == ticket.Destination && current.Filter == ticket.Filter
            && current.ExpectedSourceSha == ticket.ExpectedSourceSha && current.ReviewEvidenceId == ticket.ReviewEvidenceId
            && current.SourceDesktopWorkspaceKind == ticket.SourceDesktopWorkspaceKind
            && current.SourceTaskRefWorkspaceBindingId == ticket.SourceTaskRefWorkspaceBindingId
            && current.RecoveryMode == ticket.RecoveryMode && current.RecoverySourceTaskId == ticket.RecoverySourceTaskId
            && current.RecoveryRefPrefix == ticket.RecoveryRefPrefix && current.SourceCanonical == ticket.SourceCanonical
            && current.SourceRegistrations.SequenceEqual(ticket.SourceRegistrations), "verification_ticket_changed");
        Require(await git.CommonDirectoryAsync(ticket.Identity.WorktreePath, ct) == ticket.Common,
            "land_worktree_identity_changed");
        // CARD-1384: these rows are the post-reacquire live list just parsed for the
        // comparison above. Nothing since that list mutates registrations, so a second
        // LiveRegistrationsAsync would only repeat it. The pre-release capture stays a
        // separate live sample because R is released between the two captures.
        var land = registrations.Where(r => SamePath(r.Path, ticket.Identity.WorktreePath)).ToArray();
        // The persistent land checkout is deliberately locked against pruning. Resume
        // must retain that protection, not mistake it for an index/sequencer lock.
        Require(land.Length == 1 && land[0].Branch is null && land[0].Locked && !land[0].Prunable
            && land[0].Head == ticket.Identity.CandidateSha, "land_worktree_identity_changed");
        var protection = Path.Combine(ticket.LandGitDirectory, "locked");
        LandArtifactPaths.RequireNoLinks(protection);
        Require((await File.ReadAllTextAsync(protection, ct)).Trim() == ILandWorkspace.LockReason,
            "land_worktree_identity_changed");
        // The land worktree is the candidate: a lock, a sequencer or tracked dirt there refuses the resume.
        var candidate = ticket.Identity.WorktreePath;
        await RequireNoIndexLockAsync(candidate, ct);
        Require(!await git.HasActiveSequencerAsync(candidate, ct), "verification_sequencer_changed");
        var status = await git.StatusVerdictAsync(candidate, ["status", "--porcelain=v1", "-z", "--untracked-files=no"], ct);
        Require(status.Succeeded && status.Output.Length == 0, "verification_tracked_tree_changed");
        if (ticket.SourceCanonical is not null)
        {
            // CARD-1463 (CARD-0688 D-2/D-12): the task worktree is a live checkout whose tree is guarded-cleanup
            // residue, never a landing precondition. The same three probes run there read-only. CARD-1453:
            // ServerGitProcess.SuppressOptionalLocks sets GIT_OPTIONAL_LOCKS=0 after configuration, so the
            // status refreshes no index and takes no lock. A finding is logged; cleanup re-inspects the tree
            // and records it Refused with its own reason.
            var residue = await ObserveSourceResidueAsync(ticket.Identity.SourcePath, ct);
            if (residue is not null)
                try { logger?.LogInformation(
                    "Land {OperationId} task worktree {Path} holds {Residue} after the verification window; publication proceeds and guarded cleanup keeps the tree",
                    op.Id, ticket.Identity.SourcePath, residue); } catch (Exception) { }
        }
        var head = await git.RunAsync(candidate, ["rev-parse", "--verify", "HEAD^{commit}"], ct);
        Require(head.Succeeded && head.Output.Trim() == ticket.Identity.CandidateSha, "land_worktree_changed");
    }

    /// <summary>CARD-1463: the post-window look at the task worktree. Read-only, the CARD-1449 C688 inventory
    /// (index-lock probe, sequencer probe, tracked-tree status) and never a refusal: the reason names what guarded
    /// cleanup will find there.</summary>
    private async Task<string?> ObserveSourceResidueAsync(string source, CancellationToken ct)
    {
        if (await TryIndexLockRefusalAsync(source, ct) is { } held) return held.Code;
        if (await git.HasActiveSequencerAsync(source, ct)) return "active_sequencer";
        var status = await git.StatusVerdictAsync(source, ["status", "--porcelain=v1", "-z", "--untracked-files=no"], ct);
        return !status.Succeeded ? "status_error" : status.Output.Length == 0 ? null : "source_dirty";
    }

    /// <summary>The DB half of the source identity recheck (I-1): the owner still points at this operation, is in
    /// a landable status and names the operation's coordinates. CARD-1463: also the first check of a ticketed
    /// re-entry, so a task moved during the verification window refuses as task_coordinates_changed.</summary>
    private async Task RequireTaskIdentityAsync(AgentTaskLanding op, CancellationToken ct)
    {
        var currentTask = await store.FindTaskAsync(op.TaskId, ct);
        Require(currentTask is not null && currentTask.ActiveLandingId == op.Id
            && (op.RecoveryMode == LandRecoveryMode.None
                ? currentTask.Status == AgentTaskStatus.Succeeded
                : currentTask.Role == AgentTaskRole.Code
                    && LandApproval.RecoveryStatusEligible(currentTask.Status))
            && currentTask.RepoPath is not null && SamePath(currentTask.RepoPath, op.RepositoryPath)
            && WindowsSlotCheckout.LandSourcePath(currentTask) is { } sourcePath && SamePath(sourcePath, op.WorktreePath)
            && currentTask.WorktreeBranch is not null && FullRef(currentTask.WorktreeBranch) == op.SourceFullRef
            && currentTask.DesktopWorkspaceKind == op.SourceDesktopWorkspaceKind
            && currentTask.TaskRefWorkspaceBindingId == op.SourceTaskRefWorkspaceBindingId
            && FullRef(currentTask.MergeTargetRef ?? "master") == op.TargetFullRef, "task_coordinates_changed");
        TaskIdentityCompared?.Invoke(op.TaskId);
        try
        {
            var context = await admission.ResolveWorkspaceAsync(currentTask!, ct);
            TaskWorkspaceContextResolver.RequireRepositoryIdentity(context, op.CommonDirectory);
        }
        catch (Application.Exceptions.ConflictException) { throw new LandingRefusal("task_coordinates_changed"); }
    }

    private async Task ConfirmAsync(AgentTaskLanding op, LandingRemoteObservation remote,
        LandPublicationOutcome publication, CancellationToken ct)
    {
        Require(remote.Reason is null && remote.ContainsSource && remote.Sha is not null, "publication_unconfirmed");
        op.Publication = publication;
        op.ObservedRemoteTargetSha = remote.Sha;
        op.RemoteConfirmedAt = Now();
        op.ConfirmationMethod = "push-endpoint-read-fetch-ancestry";
        await TransitionAsync(op, LandPhase.PublicationConfirmed, ct);
    }

    private async Task PersistNewOperationAsync(AgentTask task, AgentTaskLanding operation,
        AgentTaskLanding? previous, CancellationToken ct)
    {
        // The unique active-operation constraint needs the old row updated first. Both saves
        // and the task pointer change commit together; failed preparation leaves the old row active.
        await using var transaction = previous is null ? null : await work.BeginAsync(ct, joinExisting: false);
        if (previous is not null)
        {
            previous.Active = false;
            previous.ConcurrencyToken = Guid.NewGuid();
            await work.SaveAsync(ct);
        }
        store.Add(operation);
        task.ActiveLandingId = operation.Id;
        task.ConcurrencyToken = Guid.NewGuid();
        await work.SaveAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
    }

    private static string InputSha(AgentTaskLanding op) =>
        op.PreparationInputSha ?? op.OriginalSourceSha;

    /// <summary>The branch tip the source must still have: schema 3 never moves it; schema 1/2 rebased it.</summary>
    private static string ExpectedBranch(AgentTaskLanding op) => op.SchemaVersion == 3
        ? op.SourceLocalSha!
        : op.VerifiedSourceSha ?? op.RebasedSourceSha ?? InputSha(op);

    /// <summary>
    /// CARD-0544 D-5. Every unpublished checkpoint re-reads the owner's final-review latch and its
    /// persisted approval; a removed, superseded or scope-invalidated approval, or an owner newly
    /// latched without one, refuses before the next target/push mutation.
    /// </summary>
    private async Task RecheckFinalVerificationAsync(Guid ownerId, Guid? evidenceId, string? expectedSha, CancellationToken ct)
    {
        var refusal = await admission.RevalidateFinalVerificationAsync(ownerId, evidenceId, expectedSha, ct);
        if (refusal is { } value) throw new LandingRefusal(value.Code, value.Detail);
    }

    /// <summary>CARD-0642 D-6 / CARD-0688 D-8: the DB half (latch, request identity, filter), at every boundary.</summary>
    private async Task RecheckApprovalAsync(AgentTaskLanding op, AgentTaskLandRequest? request, CancellationToken ct,
        bool skipRecoverySourceFreshness = false)
    {
        if (op.RecoveryMode == LandRecoveryMode.None && !_state.HasPublication(op))
            await RecheckFinalVerificationAsync(op.TaskId, request?.ReviewEvidenceId ?? op.ReviewEvidenceId,
                op.OriginalSourceSha, ct);
        else if (!_state.HasPublication(op))
        {
            Require(request is not null && request.RecoveryMode == op.RecoveryMode
                && request.RecoveryOwnerStatus == op.RecoveryOwnerStatus
                && request.RecoverySourceTaskId == op.RecoverySourceTaskId
                && request.RecoverySourceFullRef == op.RecoverySourceFullRef
                && request.ReviewEvidenceId == op.ReviewEvidenceId,
                "recovery_authority_changed");
            var source = await store.FindTaskAsync(op.RecoverySourceTaskId, ct);
            var owner = await store.FindTaskAsync(op.TaskId, ct);
            Require(source is not null && owner is not null && LandApproval.IsRecoverySource(owner, source, op.RecoveryMode)
                && (source.Role != AgentTaskRole.Merge || LandApproval.RecoverySourceSettled(source)
                    && FullRef(source.WorktreeBranch!) == op.RecoverySourceFullRef
                    && source.WorktreeBaseSha == op.RecoveryStartBaseSha),
                "recovery_source_invalid");
            try
            {
                await admission.LoadRecoveryEvidenceAsync(op.ReviewEvidenceId!.Value,
                    op.OriginalSourceSha, source!, op.RecoveryMode, ct);
            }
            catch (Antiphon.Server.Application.Exceptions.ConflictException ex)
            {
                throw new LandingRefusal(ex.Code ?? "recovery_review_invalid", ex.Message);
            }
            Require(op.SourceRemoteFingerprint is { Length: 64 }
                && op.RecoverySourceFullRef is not null, "recovery_source_unbound");
            if (!skipRecoverySourceFreshness)
            {
                var sourceRemote = await git.RecheckSourceRemoteAsync(op.RepositoryPath,
                    op.RecoverySourceFullRef!, op.OriginalSourceSha, op.SourceRemoteFingerprint!, ct);
                Require(sourceRemote.Accepted && sourceRemote.Sha == op.OriginalSourceSha,
                    sourceRemote.Reason ?? "recovery_source_changed");
            }
        }
        if (request is null) return;
        Require(request.TaskId == op.TaskId, "stale_land_request");
        if (op.ApprovalLandRequestId is Guid bound && bound != request.Id)
        {
            Require(request.ExpectedSourceSha == op.OriginalSourceSha, "land_request_identity_conflict");
            var boundRequest = await store.FindRequestAsync(bound, op.TaskId, ct);
            Require(boundRequest is not null && boundRequest.RequestedAt <= request.RequestedAt,
                "land_request_identity_conflict");
        }
        if (request.ExpectedSourceSha is not null)
            Require(request.ExpectedSourceSha == op.OriginalSourceSha, "resume_approval_changed");
        if (request.ReviewEvidenceId is not null && op.ReviewEvidenceId is not null)
            Require(request.ReviewEvidenceId == op.ReviewEvidenceId, "resume_approval_changed");
        Require(request.VerifyFilter == op.VerificationFilter, "verification_filter_changed");
        if (!_state.HasPublication(op))
        {
            var ownerFilter = await store.FindTaskFilterAsync(op.TaskId, ct);
            Require(ownerFilter == op.VerificationFilter, "verification_filter_changed");
        }
    }

    /// <summary>The network half: one <c>ls-remote</c> (no fetch, no pin) before each mutation (D-8).</summary>
    private async Task RecheckRemoteSourceAsync(AgentTaskLanding op, CancellationToken ct)
    {
        if (_state.HasPublication(op))
            return;
        RequireSourceSnapshot(op);
        RequireRemoteSource(op, await git.RecheckSourceRemoteAsync(op.RepositoryPath, op.SourceFullRef,
            op.SourceRemoteSha!, op.SourceRemoteFingerprint!, ct));
    }

    /// <summary>
    /// The D-8 source recheck and the target observation of one boundary, read by one <c>ls-remote</c>. The refusals
    /// keep their order: the remote source first (as <see cref="RecheckRemoteSourceAsync"/>), then
    /// <paramref name="between"/> (the local source fence, inside the read before target processing), then the target.
    /// After publication the source is not rechecked, so only the target is observed.
    /// </summary>
    private async Task<LandingRemoteObservation> RecheckRemoteSourceAndObserveAsync(AgentTaskLanding op, string sha,
        CancellationToken ct, Func<Task>? between = null)
    {
        if (_state.HasPublication(op))
        {
            if (between is not null) await between();
            return await ObserveAsync(op, sha, ct);
        }
        RequireSourceSnapshot(op);
        var read = await git.ObserveSourceAndTargetAsync(op.RepositoryPath, op.SourceFullRef, op.SourceRemoteSha!,
            op.SourceRemoteFingerprint!, Destination(op), sha, op.RecoveryRefPrefix + "/remote-observed", between, ct);
        RequireRemoteSource(op, read.Source);
        var observed = read.Target ?? throw new LandingRefusal("source_remote_changed");
        Require(observed.Reason is null && observed.Sha is not null, observed.Reason ?? "remote_unknown");
        return observed;
    }

    private static void RequireRemoteSource(AgentTaskLanding op, LandingSourceRecheck recheck)
    {
        // A different endpoint is a different remote source, as the full observation always reported it.
        Require(recheck.Reason != "source_remote_endpoint_changed", "source_remote_changed");
        Require(recheck.Accepted, recheck.Reason ?? "source_remote_unreadable");
        Require(recheck.Sha == op.SourceRemoteSha && recheck.Fingerprint == op.SourceRemoteFingerprint,
            "source_remote_changed");
    }

    private static void RequireSourceSnapshot(AgentTaskLanding op)
    {
        if (op.SchemaVersion is not (2 or 3) || op.SourceRemoteSha is null || op.SourceRemoteFingerprint is null
            || !GitObjectId.IsFull(op.ReviewedSourceSha) || op.ApprovalLandRequestId is null)
        {
            throw new LandingRefusal(op.SchemaVersion is not (2 or 3) || !GitObjectId.IsFull(op.ReviewedSourceSha)
                || op.ApprovalLandRequestId is null
                ? "legacy_review_binding_required"
                : "source_resolution_required");
        }
    }

    /// <summary>DB coordinates, recovery pins and the branch, read by one <c>show-ref</c> (I-1, I-2, I-8; CARD-1432 G1).</summary>
    private Task RecheckSourceAsync(AgentTaskLanding op, CancellationToken ct)
        => RecheckSourceIdentityAndPinsAsync(op, includeBranch: true, ct);

    /// <summary>Immutable owner/coordinates and recovery pins; safe before a saved push is reconciled.</summary>
    private Task RecheckSourceIdentityAndPinsAsync(AgentTaskLanding op, CancellationToken ct)
        => RecheckSourceIdentityAndPinsAsync(op, includeBranch: false, ct);

    /// <summary>
    /// CARD-1432 G1: the recovery pins and, when asked, the source branch are read by one <c>show-ref --verify</c>
    /// instead of one process per pin plus one for the branch. The reasons keep their order: a pin missing or moved
    /// refuses <c>recovery_pin_changed</c> before the branch is judged; a branch absent from the batch is re-read
    /// alone on that refusal path only, which still tells <c>source_ref_missing</c> from <c>source_ref_error</c>;
    /// a branch that moved is <c>source_changed</c>.
    /// </summary>
    private async Task RecheckSourceIdentityAndPinsAsync(AgentTaskLanding op, bool includeBranch, CancellationToken ct)
    {
        await RequireTaskIdentityAsync(op, ct);
        var pins = new List<(string Name, string Sha)>();
        if (op.SourcePinned) pins.Add(("source", op.OriginalSourceSha));
        if (op.TargetPinned) pins.Add(("target-before", op.TargetBeforeSha));
        if (op.PreparedPinned) pins.Add(("prepared", op.RebasedSourceSha!));
        var refs = pins.Select(pin => op.RecoveryRefPrefix + "/" + pin.Name).ToList();
        if (includeBranch) refs.Add(op.SourceFullRef);
        var read = await git.ReadRefsAsync(op.RepositoryPath, refs, ct);
        foreach (var pin in pins)
            Require(read.TryGetValue(op.RecoveryRefPrefix + "/" + pin.Name, out var sha) && sha == pin.Sha, "recovery_pin_changed");
        if (!includeBranch) return;
        if (!read.TryGetValue(op.SourceFullRef, out var branchSha))
        {
            var branch = await LandOperationFactory.ReadBranchAsync(git, op.RepositoryPath, op.SourceFullRef, ct);
            Require(branch.Sha is not null, branch.Reason ?? "source_changed");
            branchSha = branch.Sha!;
        }
        Require(branchSha == ExpectedBranch(op), "source_changed");
    }

    private async Task<bool> PreparationChangedAsync(AgentTaskLanding op, LandSourceCoordinates coordinates,
        string? verificationFilter, CancellationToken ct)
    {
        var branch = await LandOperationFactory.ReadBranchAsync(git, coordinates.RepositoryPath, coordinates.SourceFullRef, ct);
        Require(branch.Reason is null, branch.Reason ?? "source_unknown");
        if (branch.Sha != ExpectedBranch(op)
            || coordinates.SourceFullRef != op.SourceFullRef
            || coordinates.TargetFullRef != op.TargetFullRef
            || !SamePath(coordinates.RepositoryPath, op.RepositoryPath)
            || verificationFilter != op.VerificationFilter)
            return true;
        return await git.DestinationAsync(coordinates.RepositoryPath, coordinates.TargetFullRef, ct) != Destination(op);
    }

    private static void RequireCoordinates(AgentTaskLanding op, LandSourceCoordinates coordinates, string common) =>
        Require(op.TaskId == coordinates.TaskId && op.SourceFullRef == coordinates.SourceFullRef
            && op.SourceDesktopWorkspaceKind == coordinates.DesktopWorkspaceKind
            && op.SourceTaskRefWorkspaceBindingId == coordinates.TaskRefWorkspaceBindingId
            && op.TargetFullRef == coordinates.TargetFullRef && SamePath(op.RepositoryPath, coordinates.RepositoryPath)
            && SamePath(op.WorktreePath, coordinates.WorktreePath) && SamePath(common, op.CommonDirectory),
            "pending_operation_coordinates_changed");

    private async Task<LandingRemoteObservation> ObserveAsync(AgentTaskLanding op, string sha, CancellationToken ct)
    {
        var observed = await git.ObserveAsync(op.RepositoryPath, Destination(op), sha, op.RecoveryRefPrefix + "/remote-observed", ct);
        Require(observed.Reason is null && observed.Sha is not null, observed.Reason ?? "remote_unknown");
        return observed;
    }

    private async Task PinAsync(AgentTaskLanding op, string name, string sha, CancellationToken ct) =>
        Require((await git.PinAsync(op.RepositoryPath, op.RecoveryRefPrefix + "/" + name, sha, ct)).Succeeded, "recovery_pin_failed");

    private async Task<LandingGitResult> MutateAsync(AgentTaskLanding op, string repository,
        IReadOnlyList<string> arguments, CancellationToken ct)
        => await OwnedAsync(op, string.Join(" ", arguments.Take(5)),
            started => git.RunOwnedAsync(repository, arguments, started, ct), ct);

    private async Task<LandingGitResult> OwnedAsync(AgentTaskLanding op, string description,
        Func<Func<int, long, CancellationToken, Task>, Task<LandingGitResult>> execute, CancellationToken ct)
    {
        op.ChildOperation = description;
        op.ChildProcessId = null;
        op.ChildProcessStartTicks = null;
        await SaveAsync(op, ct);
        var result = await execute(async (pid, ticks, token) =>
        {
            op.ChildProcessId = pid;
            op.ChildProcessStartTicks = ticks;
            await SaveAsync(op, token);
        });
        op.ChildOperation = null;
        op.ChildProcessId = null;
        op.ChildProcessStartTicks = null;
        await SaveAsync(op, ct);
        return result;
    }

    private async Task<string> CommitAsync(string repository, string revision, CancellationToken ct)
    {
        var result = await git.RunAsync(repository, ["rev-parse", "--verify", revision + "^{commit}"], ct);
        var sha = result.Output.Trim();
        Require(result.Succeeded && sha.Length is 40 or 64 && sha.All(char.IsAsciiHexDigit), "commit_lookup_failed");
        return sha;
    }

    private async Task<bool> IsAncestorAsync(string repository, string source, string target, CancellationToken ct)
    {
        try { return await git.Open(repository).IsAncestorAsync(source, target, ct); }
        catch (Antiphon.GitApi.GitCommandException) { throw new LandingRefusal("ancestry_error", null); }
    }

    private async Task<(LandingGitResult Result, string[] Files, bool Retried)> ReplayAsync(
        AgentTaskLanding op, string land, CancellationToken ct)
    {
        var target = op.TargetBeforeSha;
        var plain = await MutateAsync(op, land,
            ["-c", "rebase.autoStash=false", "-c", "rebase.updateRefs=false", "rebase", target], ct);
        var files = plain.Succeeded ? [] : await UnmergedAsync(land, ct) ?? [];
        if (plain.SkippedCherryPicks.Count == 0 || !plain.Succeeded && !DerivedImpactIndexRegen.IsOnlyIndex(files))
            return (plain, files, false);

        var reverted = await git.HasRevertedPatchAsync(land, InputSha(op), target, plain.SkippedCherryPicks,
            DerivedImpactIndexRegen.RelativePath, ct);
        if (reverted == false)
            return (plain, files, false);
        if (!plain.Succeeded)
            await AbortRebaseAsync(op, land, ct);
        Require(reverted.HasValue, "skipped_patch_history_unreadable",
            "Git objects needed to check skipped patches are missing or unreadable. Fetch the missing objects, "
            + "repair the repository, or use a Merge-role task.");
        var reset = await MutateAsync(op, land, ["reset", "--hard", InputSha(op)], ct);
        Require(reset.Succeeded, "land_worktree_reset_failed");
        var retry = await MutateAsync(op, land,
            ["-c", "rebase.autoStash=false", "-c", "rebase.updateRefs=false", "rebase", "--reapply-cherry-picks", target], ct);
        return (retry, retry.Succeeded ? [] : await UnmergedAsync(land, ct) ?? [], true);
    }

    private const int IndexRebaseRoundLimit = 32;

    private readonly record struct IndexAttempt(LandingGitResult? Continued, LandingProtocolResult? Refusal);

    private readonly record struct RegeneratedIndex(LandingProtocolResult? Refusal, string? Head);

    /// <summary>
    /// Resolves an index-only conflict by taking the target blob, then continuing or skipping.
    /// A later non-index conflict aborts and returns today's rebase_conflict with no regen detail.
    /// Null continued and null refusal means the candidate has merge commits: the caller aborts
    /// and keeps the Merge-role refusal. A thrown merge scan aborts first, then propagates.
    /// </summary>
    private async Task<IndexAttempt> TryResolveIndexOnlyAsync(AgentTaskLanding op, string land, CancellationToken ct)
    {
        bool merges;
        try
        {
            merges = await HasMergeCommitsAsync(op.RepositoryPath, op.TargetBeforeSha, InputSha(op), ct);
        }
        catch
        {
            await AbortRebaseAsync(op, land, ct);
            throw;
        }
        if (merges)
            return default;

        LandingGitResult? step = null;
        for (var round = 0; round < IndexRebaseRoundLimit; round++)
        {
            var files = await UnmergedAsync(land, ct);
            if (files is null)
            {
                await AbortRebaseAsync(op, land, ct);
                return new(null, RefuseRegeneration(op, "rebase-continue"));
            }
            if (files.Length == 0)
            {
                if (step?.Succeeded == true)
                    return new(step, null);
                await AbortRebaseAsync(op, land, ct);
                return new(null, RefuseRegeneration(op, "rebase-continue"));
            }
            if (!DerivedImpactIndexRegen.IsOnlyIndex(files))
            {
                await AbortRebaseAsync(op, land, ct);
                return new(null, RefuseRebaseConflict(op, files));
            }

            var checkout = await MutateAsync(op, land,
                ["checkout", op.TargetBeforeSha, "--", DerivedImpactIndexRegen.RelativePath], ct);
            if (!checkout.Succeeded)
            {
                await AbortRebaseAsync(op, land, ct);
                return new(null, RefuseRegeneration(op, "rebase-continue"));
            }
            var add = await MutateAsync(op, land, ["add", "--", DerivedImpactIndexRegen.RelativePath], ct);
            if (!add.Succeeded)
            {
                await AbortRebaseAsync(op, land, ct);
                return new(null, RefuseRegeneration(op, "rebase-continue"));
            }
            var quiet = await git.RunAsync(land, ["diff", "--cached", "--quiet"], ct);
            if (quiet.ExitCode is not (0 or 1))
            {
                await AbortRebaseAsync(op, land, ct);
                return new(null, RefuseRegeneration(op, "rebase-continue"));
            }
            IReadOnlyList<string> args = quiet.ExitCode == 0
                ? ["-c", "commit.gpgsign=false", "rebase", "--skip"]
                : ["-c", "core.editor=true", "-c", "sequence.editor=true", "-c", "commit.gpgsign=false", "rebase", "--continue"];
            step = await MutateAsync(op, land, args, ct);
            if (step.Succeeded)
                return new(step, null);
        }

        await AbortRebaseAsync(op, land, ct);
        return new(null, RefuseRegeneration(op, "rebase-limit"));
    }

    /// <summary>
    /// CARD-2706: a repository that tracks the index, whose landed range (target..HEAD) moves a builder input.
    /// An unreadable diff counts as stale, so the regeneration decides.
    /// </summary>
    private async Task<bool> IndexMayBeStaleAsync(AgentTaskLanding op, string land, CancellationToken ct)
    {
        if (!File.Exists(Path.Combine(land, DerivedImpactIndexRegen.RelativePath)))
            return false;
        var diff = await git.RunAsync(land,
            ["-c", "core.quotepath=false", "diff", "--name-status", "--no-renames", "-z", op.TargetBeforeSha, "HEAD"], ct);
        if (!diff.Succeeded)
            return true;
        var fields = diff.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length % 2 != 0)
            return true;
        var changes = new List<(string Status, string Path)>(fields.Length / 2);
        for (var i = 0; i < fields.Length; i += 2)
            changes.Add((fields[i], fields[i + 1]));
        return DerivedImpactIndexRegen.MakesStale(changes);
    }

    /// <summary>
    /// On the clean path (<paramref name="clean"/>) an unavailable toolchain records a Warning on the landing and keeps
    /// the rebased head: the release cut's first check and the early-warning lane catch the stale index (CARD-2723 A-1).
    /// The index-only conflict path still refuses.
    /// </summary>
    private async Task<RegeneratedIndex> RegenerateIndexAsync(AgentTaskLanding op, string land, CancellationToken ct,
        bool clean = false, Guid? requestId = null)
    {
        if (!await WorkingTreeIsCleanAsync(land, ct))
            return new(RefuseRegeneration(op, "dirty-tree"), null);

        DerivedImpactRegenResult regen;
        try
        {
            using var observer = new LandingVerifier.IndexObserver(land, op.TaskId, async (pid, ticks, token) =>
            {
                op.ChildOperation = pid.HasValue ? "index-regen" : null;
                op.ChildProcessId = pid;
                op.ChildProcessStartTicks = ticks;
                await SaveAsync(op, token);
            });
            regen = await IndexRegenerator.RegenerateAsync(land, observer, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            regen = new(false, false, "nonzero", 0);
        }
        try
        {
            logger?.LogInformation(
                "generated_artifact regenerated={Regenerated} ms={Milliseconds}",
                regen.Succeeded && regen.Changed ? "true" : "false",
                regen.Milliseconds);
        }
        catch (Exception) { }

        if (!regen.Succeeded && regen.ToolchainUnavailable && clean)
        {
            store.AddEvent(new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = op.TaskId, Type = AgentTaskEventType.Warning, At = Now(),
                LandingOperationId = op.Id, LandRequestId = requestId,
                Detail = $"Skipped regenerating {DerivedImpactIndexRegen.RelativePath} on this land "
                    + $"({DerivedImpactIndexRegen.UnavailablePrefix}{RegenWhy(regen.Reason)}): this server has no .NET SDK. "
                    + "The release cut's first check and the early-warning lane catch a stale index; regenerate it with "
                    + "scripts/antiphon regenerate-derived-impact-index on an SDK-equipped runner and land that.",
            });
            return new(null, null);
        }
        if (!regen.Succeeded)
            return new(RefuseRegeneration(op, regen.Reason, regen.ToolchainUnavailable), null);

        var records = await ReadStatusAsync(land, ct);
        if (records is null)
            return new(RefuseRegeneration(op, "dirty-tree"), null);
        if (!regen.Changed)
        {
            if (records.Count > 0)
                return new(RefuseRegeneration(op, "dirty-tree"), null);
            return new(null, null);
        }
        if (!IsIndexModification(records))
            return new(RefuseRegeneration(op, records.Count == 0 ? "not-dirty" : "dirty-tree"), null);

        var add = await MutateAsync(op, land, ["add", "--", DerivedImpactIndexRegen.RelativePath], ct);
        if (!add.Succeeded)
            return new(RefuseRegeneration(op, "commit-failed"), null);
        var committed = await MutateAsync(op, land,
            ["-c", "commit.gpgsign=false", "commit", "-m", DerivedImpactIndexRegen.CommitMessage, "--", DerivedImpactIndexRegen.RelativePath], ct);
        if (!committed.Succeeded)
            return new(RefuseRegeneration(op, "commit-failed"), null);
        if (!await WorkingTreeIsCleanAsync(land, ct))
            return new(RefuseRegeneration(op, "dirty-tree"), null);
        var names = await git.RunAsync(land,
            ["-c", "core.quotepath=false", "diff-tree", "--no-commit-id", "--name-only", "-r", "-z", "HEAD"], ct);
        var committedPaths = names.Succeeded ? names.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries) : [];
        if (!names.Succeeded || !DerivedImpactIndexRegen.IsOnlyIndex(committedPaths))
            return new(RefuseRegeneration(op, "dirty-tree"), null);
        var subject = await git.RunAsync(land, ["log", "-1", "--format=%s"], ct);
        if (!subject.Succeeded || subject.Output.Trim() != DerivedImpactIndexRegen.CommitMessage)
            return new(RefuseRegeneration(op, "commit-failed"), null);
        return new(null, await CommitAsync(land, "HEAD", ct));
    }

    private async Task AbortRebaseAsync(AgentTaskLanding op, string land, CancellationToken ct)
    {
        var abort = await MutateAsync(op, land, ["rebase", "--abort"], ct);
        if (await TryIndexLockRefusalAsync(land, ct) is { } rebaseLock)
            throw new LandingRefusal(rebaseLock.Code, rebaseLock.Detail);
        Require(abort.Succeeded, "rebase_abort_failed");
        await RecheckSourceAsync(op, ct);
    }

    private async Task<string[]?> UnmergedAsync(string land, CancellationToken ct)
    {
        var conflicts = await git.RunAsync(land, ["diff", "--name-only", "--diff-filter=U", "-z"], ct);
        if (!conflicts.Succeeded) return null;
        return conflicts.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    private async Task<bool> WorkingTreeIsCleanAsync(string land, CancellationToken ct)
    {
        var records = await ReadStatusAsync(land, ct);
        return records is { Count: 0 };
    }

    private async Task<List<(string Status, string Path)>?> ReadStatusAsync(string land, CancellationToken ct)
    {
        var status = await git.RunAsync(land,
            ["-c", "core.quotepath=false", "status", "--porcelain=v1", "-z", "--untracked-files=all"], ct);
        if (!status.Succeeded) return null;
        return ParseStatus(status.Output);
    }

    private static List<(string Status, string Path)>? ParseStatus(string raw)
    {
        if (raw.Length == 0) return [];
        if (!raw.EndsWith('\0')) return null;
        var parts = raw.Split('\0');
        if (parts.Length > 0 && parts[^1].Length == 0)
            parts = parts[..^1];
        var records = new List<(string Status, string Path)>();
        for (var i = 0; i < parts.Length; i++)
        {
            var entry = parts[i];
            if (entry.Length < 4 || entry[2] != ' ')
                return null;
            var status = entry[..2];
            var path = entry[3..];
            if (status[0] is 'R' or 'C' || status[1] is 'R' or 'C')
            {
                if (i + 1 >= parts.Length) return null;
                path = parts[++i];
            }
            records.Add((status, path));
        }
        return records;
    }

    private static bool IsIndexModification(IReadOnlyList<(string Status, string Path)> records)
    {
        if (records.Count != 1) return false;
        var (status, path) = records[0];
        if (!DerivedImpactIndexRegen.IsOnlyIndex([path])) return false;
        return status is " M" or "M " or "MM";
    }

    private LandingProtocolResult RefuseRegeneration(AgentTaskLanding op, string? why, bool toolchainUnavailable = false)
    {
        const string conflict = "rebase_conflict";
        var detail = (toolchainUnavailable ? DerivedImpactIndexRegen.UnavailablePrefix : DerivedImpactIndexRegen.FailurePrefix)
            + RegenWhy(why);
        // CARD-2723 A-4: a timeout is a plain refusal; a Merge helper's index would only meet the same regeneration.
        var timeout = DerivedImpactIndexRegen.IsTimeout(RegenWhy(why));
        op.LastReason = toolchainUnavailable || timeout ? detail : conflict;
        _state.Transition(op, LandPhase.Refused, Now());
        if (timeout)
            return new(op, detail, []);
        return new(op, conflict, [DerivedImpactIndexRegen.RelativePath])
        {
            Detail = detail,
        };
    }

    private LandingProtocolResult RefuseRebaseConflict(AgentTaskLanding op, IReadOnlyList<string> files)
    {
        op.LastReason = "rebase_conflict";
        _state.Transition(op, LandPhase.Refused, Now());
        return new(op, op.LastReason, files);
    }

    private static string RegenWhy(string? why)
    {
        var text = string.IsNullOrWhiteSpace(why) ? "nonzero" : why.Trim();
        if (text.StartsWith(DerivedImpactIndexRegen.FailurePrefix, StringComparison.Ordinal))
            text = text[DerivedImpactIndexRegen.FailurePrefix.Length..];
        if (text.Length is 0 or > 40 || text.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            return "nonzero";
        return text;
    }

    private async Task<bool> IsPublicationMergeAsync(AgentTaskLanding op, string input, CancellationToken ct)
    {
        var result = await git.RunAsync(op.RepositoryPath, ["rev-list", "--parents", "--max-count=1", input], ct);
        using var records = new StringReader(result.Output);
        var ids = (records.ReadLine() ?? "").Split(' ');
        Require(result.Succeeded && records.ReadLine() is null && ids[0] == input
            && ids.All(id => id.Length == input.Length && GitObjectId.IsFull(id)), "merge_scan_failed");
        return ids.Length == 3 && ids[1] == op.TargetBeforeSha;
    }

    private async Task<bool> HasMergeCommitsAsync(string repository, string target, string source, CancellationToken ct)
    {
        var result = await git.RunAsync(repository, ["rev-list", "--min-parents=2", "--max-count=1", $"{target}..{source}"], ct);
        Require(result.Succeeded, "merge_scan_failed");
        return result.Output.Trim().Length > 0;
    }

    // CARD-1637 D-1: conflicted paths go into AgentTaskEvents.Detail (varchar 4000) through the
    // refusal, warning and Conflicted events, so a long list is cut to its first names.
    internal const int ConflictListMaxNames = 20;
    internal const int ConflictListMaxLength = 2000;
    internal const int ConflictNameMaxLength = 200;
    internal const int MergeRoleDetailMaxLength = 3400;
    private const int ConflictListSuffixReserve = 32;

    /// <summary>At most <see cref="ConflictListMaxNames"/> names, then "... and N more"; never longer than <paramref name="maxLength"/>.</summary>
    internal static string ConflictFileSummary(IReadOnlyList<string> files, int maxLength = ConflictListMaxLength)
    {
        var shown = new List<string>();
        var length = 0;
        foreach (var file in files)
        {
            if (shown.Count == ConflictListMaxNames) break;
            var name = file.Length <= ConflictNameMaxLength ? file : ColumnText.Cut(file, ConflictNameMaxLength - 3) + "...";
            var next = length + (shown.Count > 0 ? 2 : 0) + name.Length;
            if (next > maxLength - ConflictListSuffixReserve) break;
            shown.Add(name);
            length = next;
        }
        var rest = files.Count - shown.Count;
        var text = string.Join(", ", shown);
        if (rest > 0) text += (shown.Count > 0 ? ", " : "") + $"... and {rest} more";
        // CARD-1637 D-1 r2: half a surrogate pair is not valid UTF-8, and Npgsql then throws at save.
        return ColumnText.Cut(text, Math.Max(0, maxLength));
    }

    internal const string MergeRoleReason = "merge_branch_needs_merge_role";
    internal const string MergeRoleSpawnTail = " A Merge-role child is spawned for these paths.";

    internal static string MergeRoleDetail(AgentTaskLanding op, bool containsTarget, IReadOnlyList<string> files)
    {
        var source = InputSha(op);
        var target = op.TargetFullRef.StartsWith("refs/heads/", StringComparison.Ordinal)
            ? op.TargetFullRef["refs/heads/".Length..] : op.TargetFullRef;
        var path = containsTarget
            ? $"The branch already contains {target} {op.TargetBeforeSha}, so a Merge-role task can publish the reviewed commit "
                + $"unchanged as a fast-forward: git push origin {source}:refs/heads/{target}."
            : $"Integrate it through a Merge-role task dispatched with --start-ref {op.TargetBeforeSha} that runs git merge {source} "
                + $"and pushes HEAD:refs/heads/{target} (docs/release-gates.md, Merge role).";
        string Text(string list) =>
            $"{op.SourceFullRef} carries merge commits; a plain land rebases and flattens them, and that rebase conflicted in "
            + $"{list}. {path} A rebased linear successor is a new SHA and needs a new Review before land.";
        // CARD-2448 D-1: the spawn sentence is outside the cut, so it survives an over-budget ref or SHA.
        var budget = Math.Min(ConflictListMaxLength, MergeRoleDetailMaxLength - MergeRoleSpawnTail.Length - Text("").Length);
        var detail = Text(ConflictFileSummary(files, Math.Max(budget, ConflictListSuffixReserve)));
        return ColumnText.Cut(detail, MergeRoleDetailMaxLength - MergeRoleSpawnTail.Length) + MergeRoleSpawnTail;
    }

    private async Task TransitionAsync(AgentTaskLanding op, LandPhase next, CancellationToken ct)
    {
        await using var transaction = await work.BeginAsync(ct);
        await locks.LockAsync<AgentTask>(op.TaskId, ct);
        _state.Transition(op, next, Now());
        var request = await store.FindPendingRequestAsync(op.TaskId, ct);
        if (request is not null) await store.ReloadAsync(request, ct);
        if (request is not null && next != LandPhase.Refused && (int)next > request.HighestProgress)
        {
            request.HighestProgress = (int)next;
            request.LastProgressAt = Now();
            request.LandingOperationId = op.Id;
            request.WarningAt = request.ErrorAt = null;
            LandRequestWriteProvenance.Stamp(request, "protocol-progress", clock);
        }
        await work.SaveAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task SaveAsync(AgentTaskLanding op, CancellationToken ct)
    {
        op.UpdatedAt = Now();
        op.ConcurrencyToken = Guid.NewGuid();
        await using var transaction = await work.BeginAsync(ct);
        await work.SaveAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private DateTime Now() => clock.GetUtcNow().UtcDateTime;

    /// <summary>CARD-1470: the marker before the build-slot note on <see cref="AgentTaskLanding.VerificationCommand"/>.</summary>
    internal const string BuildSlotMarker = LandingBuildSlotNote.Marker;

    /// <summary>CARD-1470: the recorded memory-floor wait or fallback of this operation's verifier, if any.</summary>
    internal static string? BuildSlotNote(string? verificationCommand) => LandingBuildSlotNote.Read(verificationCommand);

    /// <summary>
    /// CARD-1470/1467: a verifier that waited on the build-slot memory floor, or built with its
    /// fallback, records that on the land operation (saved with the verification outcome), so an
    /// operator sees why a land was slow without the server log.
    /// </summary>
    private void RecordBuildSlot(AgentTaskLanding op, LandingVerification? verification, Guid? requestId)
    {
        if (verification?.MemoryWait is not { } memory) return;
        var note = memory.Describe();
        if (BuildSlotNote(op.VerificationCommand) != note)
            op.VerificationCommand += BuildSlotMarker + note;
        try { logger?.LogInformation(
            "Landing verifier build slot task {TaskId} operation {OperationId} request {RequestId}: {BuildSlotNote}",
            op.TaskId, op.Id, requestId, note); } catch (Exception) { }
    }
    private async Task RequireNoIndexLockAsync(string checkout, CancellationToken ct)
    {
        if (await TryIndexLockRefusalAsync(checkout, ct) is { } hit)
            throw new LandingRefusal(hit.Code, hit.Detail);
    }

    private async Task<(string Code, string Detail)?> TryIndexLockRefusalAsync(string checkout, CancellationToken ct)
    {
        var observation = await git.InspectIndexLockAsync(checkout, ct);
        return GitIndexLock.Refusal(observation, GitIndexLock.StaleAfter(gitSettings?.Value.IndexLockStaleAfterSeconds),
            clock.GetUtcNow().UtcDateTime);
    }

    private static void Require(bool condition, string reason, string? detail = null)
    {
        if (!condition) throw new LandingRefusal(reason, detail);
    }

    private static void RequireVerification(LandingVerification? verification, string? rebasedSha) =>
        Require(verification?.Passed == true, verification?.FailureStep switch
            {
                "build-target" => "build_target_unresolved",
                "client-lint-infrastructure" => "client_lint_infrastructure",
                _ => "verification_failed",
            },
            verification?.Passed == true ? null : LandVerificationFailure.SavedFailure(
                verification?.ExitCode, rebasedSha, verification?.FailureOutput, LandVerificationFailure.EventDetailChars,
                verification?.ArtifactsPath));

    private async Task RememberFailureAsync(AgentTaskLanding op, LandingVerification? verification, CancellationToken ct)
    {
        if (verification is null) return;
        op.VerificationFailureStep = string.IsNullOrEmpty(verification.FailureStep) ? null
            : verification.FailureStep.Length <= 40 ? verification.FailureStep : verification.FailureStep[..40];
        var output = verification.FailureOutput;
        op.VerificationFailureOutput = string.IsNullOrEmpty(output) && verification.ExitCode is null && verification.ArtifactsPath is null
            ? null
            : LandVerificationFailure.SavedFailure(verification.ExitCode, op.RebasedSourceSha, output,
                LandVerificationFailure.StoredChars, verification.ArtifactsPath);
        op.VerificationFailingProjects = verification.FailureStep == "build"
            ? await TargetBreakAsync(op, LandVerificationFailure.ProjectList(output, op.LandWorktreePath), ct)
            : null;
    }

    /// <summary>
    /// CARD-1995 D-1: the land build compiled this candidate rebased onto the target, not the target
    /// alone. Its failing projects describe the target only when this candidate's own diff left every
    /// one of them, the projects they reference and the build inputs untouched. Otherwise, or when
    /// that cannot be read, nothing is recorded and later lands build.
    /// </summary>
    private async Task<string?> TargetBreakAsync(AgentTaskLanding op, string? projects, CancellationToken ct)
    {
        if (projects is null || !GitObjectId.IsFull(op.TargetBeforeSha) || !GitObjectId.IsFull(op.RebasedSourceSha))
            return null;
        try
        {
            return await LandVerificationFailure.DiffTouchesClosureAsync(git, op.RepositoryPath, op.TargetBeforeSha,
                op.RebasedSourceSha!, SplitProjects(projects), ct) == false ? projects : null;
        }
        catch (Exception)
        {
            // Any doubt records nothing; the verification failure itself is still reported.
            return null;
        }
    }

    private static string[] SplitProjects(string projects) =>
        projects.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// CARD-1995: a build of this target SHA failed within <see cref="LandingSettings.KnownBrokenTargetMaxAgeMinutes"/>,
    /// that failing land's own diff did not cause it (see <see cref="TargetBreakAsync"/>), no later build of the
    /// target passed or reached tests, and this diff changes none of the failing projects, their references
    /// or the build inputs. A refused land records nothing, so it never renews the record.
    /// <c>Landing:RefuseKnownBrokenTarget=false</c>, <c>Landing:ForceVerificationBuild</c> and a request's
    /// <c>ignoreKnownBrokenTarget</c> (which clears the records) all build instead.
    /// </summary>
    private async Task RefuseKnownBrokenTargetAsync(AgentTaskLanding op, CancellationToken ct)
    {
        var settings = landingSettings?.Value ?? new LandingSettings();
        if (!settings.RefuseKnownBrokenTarget || settings.ForceVerificationBuild || settings.KnownBrokenTargetMaxAgeMinutes <= 0)
            return;
        if (!GitObjectId.IsFull(op.TargetBeforeSha) || !GitObjectId.IsFull(op.RebasedSourceSha)) return;
        var cutoff = Now() - TimeSpan.FromMinutes(settings.KnownBrokenTargetMaxAgeMinutes);
        var latest = await store.FindLatestVerificationAsync(op.Id, op.TargetBeforeSha, cutoff, ct);
        if (latest?.VerificationFailureStep != "build" || string.IsNullOrWhiteSpace(latest.VerificationFailingProjects))
            return;
        bool? touches;
        try
        {
            touches = await LandVerificationFailure.DiffTouchesClosureAsync(
                git, op.RepositoryPath, op.TargetBeforeSha, op.RebasedSourceSha!, SplitProjects(latest.VerificationFailingProjects), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return;
        }
        if (touches != false) return;
        var projects = latest.VerificationFailingProjects.Length <= 300
            ? latest.VerificationFailingProjects : latest.VerificationFailingProjects[..300] + "...";
        var header = $"Target {op.TargetBeforeSha} failed its land build in {projects} " +
            $"(land operation {latest.Id:N}, task {latest.TaskId:N}, {latest.UpdatedAt:u}), and this diff changes none of " +
            "those projects, their references or the build inputs, so no build ran. The record stops refusing " +
            $"{settings.KnownBrokenTargetMaxAgeMinutes} minutes after it was written. To build anyway, land with " +
            "--ignore-known-broken-target (request body ignoreKnownBrokenTarget: true), or set Landing:RefuseKnownBrokenTarget=false. " +
            "The saved build output follows.";
        op.VerificationFailureStep = "target_build_broken";
        // Older records predate redaction. Sanitize before either tail is clipped.
        var output = DiagnosticsRedactor.RedactWithPaths(latest.VerificationFailureOutput);
        op.VerificationFailureOutput = LandVerificationFailure.WithHeader(header, output,
            LandVerificationFailure.StoredChars);
        op.VerificationFailingProjects = null;
        op.VerificationCommand = "skipped; target_build_broken";
        op.VerificationPassed = false;
        throw new LandingRefusal("target_build_broken", LandVerificationFailure.WithHeader(header,
            output, LandVerificationFailure.EventDetailChars));
    }
    private static string FullRef(string branch) => branch.StartsWith("refs/", StringComparison.Ordinal) ? branch : "refs/heads/" + branch;
    private static bool SamePath(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    private static LandSourceCoordinates Coordinates(AgentTaskLanding op) => new(op.TaskId, op.RepositoryPath,
        op.WorktreePath, op.SourceFullRef, op.TargetFullRef)
    { DesktopWorkspaceKind = op.SourceDesktopWorkspaceKind, TaskRefWorkspaceBindingId = op.SourceTaskRefWorkspaceBindingId };
    private static LandingDestination Destination(AgentTaskLanding op) => new(op.RemoteName, op.DestinationFullRef, op.RemoteFingerprint);
    private sealed class LandingRefusal(string reason, string? detail = null) : Exception(reason)
    {
        public string? Detail { get; } = detail;
    }
}

public sealed record LandingProtocolResult(AgentTaskLanding? Operation, string? Reason, IReadOnlyList<string> Conflicts)
{
    internal bool IsReapplyConflict { get; init; }
    public PreparedLandingVerification? Verification { get; init; }
    public bool Published => Operation is not null && new AgentTaskLandingState().HasPublication(Operation);
    public string? Detail { get; init; }
}
