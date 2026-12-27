using Antiphon.GitApi;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>CARD-0488 D-3/D-4, CARD-0688 D-2: observe the remote source against the branch ref and create the
/// schema-3 operation. Only explicit reviewed recovery inspects or aligns the task worktree.</summary>
public sealed class AgentTaskLandSourceResolver(
    IAgentTaskLandSourceStore store, IAgentTaskLandRequestStore requestStore, IUnitOfWork work, IRowLocks locks,
    ILandingGit git, IRepositoryMutationLease leases, TimeProvider clock,
    IOptions<GitSettings>? gitSettings = null, ILandWorkspace? landWorkspace = null,
    LandDeliveryBoundary? boundary = null)
{
    public sealed record Result(AgentTaskLanding? Operation, string? Reason, bool CreatedOperation,
        bool StaleRequest = false, LandInspectionDiagnostic? Diagnostic = null, string? Detail = null)
    {
        public static Result Stale() => new(null, null, false, StaleRequest: true);
        public static Result Refused(string reason, LandInspectionDiagnostic? diagnostic = null, string? detail = null)
            => new(null, reason, false, Diagnostic: diagnostic, Detail: detail);
    }

    // Manual callers and DI both pass ports over the resolver's scoped context for the checkpoint.
    private readonly AgentTaskLandRequestWriter _writer = new(requestStore, work, locks, clock);
    private readonly LandDeliveryBoundary _boundary = boundary ?? new LandDeliveryBoundary();

    public async Task<Result> ResolveAsync(AgentTask task, AgentTaskLandRequest request, RepositoryLease lease,
        CancellationToken ct)
    {
        await store.ReloadAsync(request, ct);
        if (!request.IsPending || task.CurrentLandRequestId != request.Id)
            return Result.Stale();
        var baseline = LandSourceCheckpointBaseline.From(request, task);
        if (request.SchemaVersion is not 1 and not 2)
            return await RefuseAsync(task, request, baseline, "landing_schema_unsupported", null, null, null, ct);
        if (request.SchemaVersion != 2 || !GitObjectId.IsFull(request.ExpectedSourceSha))
            return await RefuseAsync(task, request, baseline, "legacy_review_binding_required", null, null, null, ct);

        if (task.RepoPath is null || task.WorktreePath is null || task.WorktreeBranch is null)
            return await RefuseAsync(task, request, baseline, "source_coordinates_missing", null, null, null, ct);
        TaskWorkspaceContext context;
        try { context = await new TaskWorkspaceContextResolver(store.WorkspaceContexts, work, locks).ResolveAsync(task, ct); }
        catch (Antiphon.Server.Application.Exceptions.ConflictException ex)
        { return await RefuseAsync(task, request, baseline, ex.Code!, null, null, null, ct); }
        var coordinates = new LandSourceCoordinates(task.Id, task.RepoPath, WindowsSlotCheckout.LandSourcePath(task)!,
            FullRef(task.WorktreeBranch), FullRef(task.MergeTargetRef ?? "master"))
        { DesktopWorkspaceKind = context.Kind, TaskRefWorkspaceBindingId = context.BindingId };
        if (context.Kind == DesktopWorkspaceKind.RefOnly && RefOnlyLandRecovery.IsUnsupported(request))
            return await RefuseAsync(task, request, baseline, "ref_only_land_recovery_unsupported", null, null, null, ct);
        if (context.Kind == DesktopWorkspaceKind.RefOnly && context.PreparationState != TaskRefWorkspacePreparationState.Published)
            return await RefuseAsync(task, request, baseline, "ref_only_preparation_incomplete", null, null, null, ct);
        if (!LandRequestSourceIdentity.Matches(request, coordinates))
            return await RefuseAsync(task, request, baseline, "request_coordinates_changed", null, null, null, ct);

        var common = await git.CommonDirectoryAsync(coordinates.RepositoryPath, ct);
        try { TaskWorkspaceContextResolver.RequireRepositoryIdentity(context, common); }
        catch (Antiphon.Server.Application.Exceptions.ConflictException ex)
        { return await RefuseAsync(task, request, baseline, ex.Code!, null, null, null, ct); }
        if (!leases.Owns(lease, common))
            return await RefuseAsync(task, request, baseline, "repository_lease_required", null, null, null, ct);
        if (context.Kind == DesktopWorkspaceKind.RefOnly
            && (await git.LiveRegistrationsAsync(coordinates.RepositoryPath, ct)).Any(r => r.Branch == coordinates.SourceFullRef))
            return await RefuseAsync(task, request, baseline, "ref_only_source_registered", null, null, null, ct);

        if (request.SourceAdvanceChildOperation is not null)
        {
            var resumableReset = request.RecoveryMode != LandRecoveryMode.None
                && request.SourceAdvanceChildOperation == "source-adopt-reset";
            if (request.SourceAdvanceChildProcessId is null || request.SourceAdvanceChildStartTicks is null)
            {
                if (request.SourceResolutionState != LandSourceResolutionState.AdvanceStarted)
                    return await RefuseAsync(task, request, baseline, "interrupted_process_requires_inspection",
                        request.LocalBeforeSha, request.RemoteSourceSha, request.ExpectedSourceSha, ct);
                if (!resumableReset) request.SourceAdvanceChildOperation = null;
            }
            else
            {
                var alive = await git.IsProcessAliveAsync(request.SourceAdvanceChildProcessId.Value,
                    request.SourceAdvanceChildStartTicks.Value, ct);
                if (alive != false)
                    return await RefuseAsync(task, request, baseline, "interrupted_process_requires_inspection",
                        request.LocalBeforeSha, request.RemoteSourceSha, request.ExpectedSourceSha, ct);
                if (!resumableReset) request.SourceAdvanceChildOperation = null;
                request.SourceAdvanceChildProcessId = null;
                request.SourceAdvanceChildStartTicks = null;
            }
            if (await CheckpointAsync(task, request, baseline, ct) is { } stop) return stop;
            baseline = LandSourceCheckpointBaseline.From(request, task);
        }

        // CARD-0688 D-7: schema 3 never journals a source fast-forward. A request left mid-advance by the
        // old protocol re-runs -Land, once its orphaned child (if any) was proven gone above.
        if (request.SourceResolutionState == LandSourceResolutionState.AdvanceStarted
            && request.RecoveryMode == LandRecoveryMode.None)
            return await RefuseAsync(task, request, baseline, "landing_schema_superseded",
                request.LocalBeforeSha, request.RemoteSourceSha, request.ExpectedSourceSha, ct);

        if (request.RecoveryMode != LandRecoveryMode.None && request.RecoveryAdoptedAt is null)
        {
            var recovery = await RecoverSourceAsync(task, request, coordinates, baseline, ct);
            if (recovery is not null) return recovery;
            baseline = LandSourceCheckpointBaseline.From(request, task);
        }

        var expected = request.ExpectedSourceSha!;
        if (request.SourceResolutionState == LandSourceResolutionState.Resolved
            && request.ResolvedSourceSha == expected)
        {
            var existing = task.ActiveLandingId is Guid id
                ? await store.FindResolvedLandingAsync(id, task, ct)
                : null;
            if (existing is not null && !new AgentTaskLandingState().IsTargetRaceRefusal(existing))
                return new(existing, null, false);
            return await CreateOperationAsync(task, request, coordinates, common, lease, baseline, ct);
        }

        // CARD-0688 D-2: the source is the branch ref; the task worktree is not read here.
        var branch = await LandOperationFactory.ReadBranchAsync(git, coordinates.RepositoryPath, coordinates.SourceFullRef, ct);
        if (branch.Reason is not null)
            return await RefuseAsync(task, request, baseline, branch.Reason, null, null, null, ct);
        var local = branch.Sha!;

        var prefix = $"refs/antiphon/land/{task.Id:N}/{request.Id:N}/source-observed";
        // Authoritative observation: the fetch pins the reviewed objects locally, even for a Behind branch.
        var observed = await git.ObserveSourceAsync(coordinates.RepositoryPath, coordinates.SourceFullRef, prefix, ct);
        if (!observed.Accepted)
            return await RefuseAsync(task, request, baseline, observed.Reason ?? "source_remote_unreadable",
                local, observed.Sha, null, ct);

        var lr = await ClassifyAsync(coordinates.RepositoryPath, local, observed.Sha!, ct);
        if (lr.Relationship is LandSourceRelationship.Unavailable or LandSourceRelationship.Unknown)
            return await RefuseAsync(task, request, baseline, lr.Reason ?? "source_remote_ancestry_error",
                local, observed.Sha, null, ct);

        var predecessorOp = task.ActiveLandingId is Guid activeId
            ? await store.FindPredecessorLandingAsync(activeId, task, ct)
            : null;
        // D-7: read-only acceptance of a branch a schema-2 rebase moved; schema 3 never creates this state.
        var derivation = LandOperationFactory.IsLegacyDerivation(predecessorOp, local, expected);

        LandSourceRelationship relationship;
        if (derivation)
        {
            var originToRemote = await ClassifyAsync(coordinates.RepositoryPath, expected, observed.Sha!, ct);
            if (originToRemote.Relationship is LandSourceRelationship.Unavailable or LandSourceRelationship.Unknown)
                return await RefuseAsync(task, request, baseline, originToRemote.Reason ?? "source_remote_ancestry_error",
                    local, observed.Sha, null, ct);
            if (originToRemote.Relationship is LandSourceRelationship.Diverged or LandSourceRelationship.Behind)
                return await RefuseObservedAsync(task, request, baseline, local, observed, originToRemote,
                    originToRemote.Relationship == LandSourceRelationship.Diverged
                        ? "source_remote_diverged" : "reviewed_source_mismatch", ct, observed.Sha);
            relationship = LandSourceRelationship.LocalAhead;
        }
        else if (lr.Relationship == LandSourceRelationship.Diverged)
            return await RefuseObservedAsync(task, request, baseline, local, observed, lr, "source_remote_diverged", ct);
        else if (lr.Relationship == LandSourceRelationship.Behind)
        {
            // CARD-0688 D-2: Behind lands from the observed remote SHA. No fast-forward of the task worktree.
            if (expected != observed.Sha)
                return await RefuseObservedAsync(task, request, baseline, local, observed, lr,
                    "reviewed_source_mismatch", ct, observed.Sha);
            relationship = LandSourceRelationship.Behind;
        }
        else
        {
            if (expected != local)
                return await RefuseObservedAsync(task, request, baseline, local, observed, lr,
                    "reviewed_source_mismatch", ct, local);
            relationship = lr.Relationship == LandSourceRelationship.Equal
                ? LandSourceRelationship.Equal : LandSourceRelationship.LocalAhead;
        }

        request.LocalBeforeSha = local;
        request.RemoteSourceSha = observed.Sha;
        request.RemoteSourceRef = coordinates.SourceFullRef;
        request.RemoteSourceFingerprint = observed.Fingerprint;
        request.SourceObservationRef = observed.ObservationRef;
        request.SourceObservedAt = clock.GetUtcNow().UtcDateTime;
        request.CandidateSourceSha = expected;
        request.SourceRelationship = relationship;
        request.SourceCommonDirectory = common;
        request.SourceWorktreePath = coordinates.WorktreePath;
        request.SourceGitDirectory = context.Kind == DesktopWorkspaceKind.RefOnly || WindowsSlotCheckout.IsReleased(coordinates.WorktreePath) ? null
            : Path.Combine(common, "worktrees", Path.GetFileName(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(coordinates.WorktreePath))));
        request.SourceResolutionState = LandSourceResolutionState.Observed;
        if (await CheckpointAsync(task, request, baseline, ct) is { } observedStop) return observedStop;
        baseline = LandSourceCheckpointBaseline.From(request, task);

        // D-8: the post-checkpoint recheck is the one-round-trip ls-remote; the fetch above stays authoritative.
        var afterObserved = await RecheckRemoteAsync(coordinates.RepositoryPath, coordinates.SourceFullRef, observed, ct);
        if (afterObserved is not null)
            return await RefuseAsync(task, request, baseline, afterObserved, local, request.RemoteSourceSha,
                expected, ct);

        request.ResolvedSourceSha = expected;
        request.SourceResolutionState = LandSourceResolutionState.Resolved;
        if (await CheckpointAsync(task, request, baseline, ct) is { } resolvedFinalStop) return resolvedFinalStop;
        baseline = LandSourceCheckpointBaseline.From(request, task);
        return await CreateOperationAsync(task, request, coordinates, common, lease, baseline, ct);
    }

    private async Task<Result> CreateOperationAsync(AgentTask task, AgentTaskLandRequest request,
        LandSourceCoordinates coordinates, string common, RepositoryLease lease, LandSourceCheckpointBaseline baseline,
        CancellationToken ct)
    {
        AgentTaskLanding? previous = null;
        if (task.ActiveLandingId is Guid existingId)
        {
            previous = await store.GetPreviousLandingAsync(existingId, ct);
            if (previous.Active && previous.Phase != LandPhase.Refused
                && !new AgentTaskLandingState().HasPublication(previous))
                return new(previous, null, false);
        }
        if (landWorkspace is null)
            return await RefuseAsync(task, request, baseline, "land_worktree_root_unavailable", request.LocalBeforeSha,
                request.RemoteSourceSha, request.CandidateSourceSha, ct);
        var created = await LandOperationFactory.CreateAsync(git, landWorkspace, clock.GetUtcNow().UtcDateTime,
            task, request, coordinates, common, previous, ct);
        if (created.Operation is null)
            return await RefuseAsync(task, request, baseline, created.Reason!, request.LocalBeforeSha,
                request.RemoteSourceSha, request.CandidateSourceSha, ct, created.Diagnostic, created.Detail);

        var attached = await _writer.AttachOperationAsync(task, request, baseline, created.Operation, previous, ct);
        _ = lease;
        if (attached != LandSourceCheckpointDisposition.Applied) return Result.Stale();
        return new(created.Operation, null, true);
    }

    private async Task<Result?> RecoverSourceAsync(AgentTask task, AgentTaskLandRequest request,
        LandSourceCoordinates coordinates, LandSourceCheckpointBaseline baseline, CancellationToken ct)
    {
        var expected = request.ExpectedSourceSha!;
        var repository = coordinates.RepositoryPath;
        var source = request.RecoverySourceTaskId is Guid sourceId
            ? await store.FindRecoverySourceAsync(sourceId, ct) : null;
        if (source is null || !LandApproval.IsRecoverySource(task, source, request.RecoveryMode)
            || FullRef(source.WorktreeBranch!) != request.RecoverySourceFullRef
            || !LandApproval.RecoverySourceSettled(source)
            || request.ReviewEvidenceId is null)
            return await RefuseAsync(task, request, baseline, "recovery_source_invalid", null, null, expected, ct);
        if (source.Id != task.Id && await store.SourceHasPendingRequestAsync(source, ct))
            return await RefuseAsync(task, request, baseline, "adopt_source_landing", null, null, expected, ct);
        try
        {
            await LandApproval.LoadRecoveryEvidenceAsync(store.Approvals, request.ReviewEvidenceId.Value, expected, source, ct,
                request.RecoveryMode == LandRecoveryMode.AdoptReviewedSource
                    ? LandApproval.EvidenceIdentity.AdoptionSource : LandApproval.EvidenceIdentity.RecoveryOwner);
        }
        catch (Antiphon.Server.Application.Exceptions.ConflictException ex)
        {
            return await RefuseAsync(task, request, baseline, ex.Code ?? "recovery_review_invalid",
                null, null, expected, ct, detail: ex.Message);
        }
        if (source.RepoPath is null || !SamePath(await git.CommonDirectoryAsync(source.RepoPath, ct),
                await git.CommonDirectoryAsync(repository, ct)))
            return await RefuseAsync(task, request, baseline, "adopt_source_foreign_repository",
                null, null, expected, ct);

        var sourceObserved = await git.ObserveSourceAsync(repository, request.RecoverySourceFullRef!,
            $"refs/antiphon/land/{task.Id:N}/{request.Id:N}/recover-source-observed", ct);
        if (!sourceObserved.Accepted || sourceObserved.Sha != expected)
            return await RefuseAsync(task, request, baseline,
                sourceObserved.Reason ?? "recovery_source_not_remote_tip", null, sourceObserved.Sha, expected, ct);
        if (request.RecoverySourceFingerprint is not null
            && request.RecoverySourceFingerprint != sourceObserved.Fingerprint)
            return await RefuseAsync(task, request, baseline, "source_remote_endpoint_changed",
                null, sourceObserved.Sha, expected, ct);
        var ownerObserved = request.RecoveryMode == LandRecoveryMode.OwnerReviewedSource
            ? sourceObserved
            : await git.ObserveSourceAsync(repository, coordinates.SourceFullRef,
                $"refs/antiphon/land/{task.Id:N}/{request.Id:N}/recover-owner-observed", ct);
        if (!ownerObserved.Accepted && ownerObserved.Reason != "source_remote_missing")
            return await RefuseAsync(task, request, baseline,
                ownerObserved.Reason ?? "source_remote_unreadable", null, ownerObserved.Sha, expected, ct);
        if (ownerObserved.Fingerprint != sourceObserved.Fingerprint)
            return await RefuseAsync(task, request, baseline, "source_remote_endpoint_changed",
                null, ownerObserved.Sha, expected, ct);
        // A helper's first AdvanceStarted checkpoint records the owner remote, including absence.
        // A resumed push may already have created the ref at the reviewed tip.
        var remoteRecorded = request.RecoveryOwnerRemoteBeforeSha is not null
            || source.Role == AgentTaskRole.Merge && request.SourceResolutionState == LandSourceResolutionState.AdvanceStarted;
        var beforeRemote = remoteRecorded ? request.RecoveryOwnerRemoteBeforeSha : ownerObserved.Sha;
        if (ownerObserved.Sha != beforeRemote && ownerObserved.Sha != expected)
            return await RefuseAsync(task, request, baseline, "adopt_source_remote_changed",
                null, ownerObserved.Sha, expected, ct);

        async Task StartedAsync(int pid, long ticks, CancellationToken startedCt)
        {
            request.SourceAdvanceChildProcessId = pid;
            request.SourceAdvanceChildStartTicks = ticks;
            LandRequestWriteProvenance.Stamp(request, "source-child-start", clock);
            await work.SaveAsync(startedCt);
        }
        // The Review and pushed source above bind expected. A detached match already has local == expected,
        // so it cannot enter the ref move and reset below. Reset witnesses still require an attached branch.
        var inspected = await git.InspectReviewedSourceAsync(coordinates, expected, ct);
        var interruptedReset = !inspected.Accepted && inspected.Reason == "source_dirty";
        LandRecoveryWitness? witness = null;
        if (interruptedReset)
        {
            var identity = await git.InspectAsync(coordinates, LandInspectionScope.IdentityOnly, ct);
            // A dirty checkout at the old head is an ordinary source_dirty refusal.
            // Only HEAD already moved to S can be an interrupted adoption.
            if (!identity.Accepted || identity.Snapshot!.HeadSha != expected)
                return await RefuseAsync(task, request, baseline, "source_dirty",
                    identity.Snapshot?.HeadSha, ownerObserved.Sha, expected, ct);
            var sameRequest = request.SourceAdvanceChildOperation == "source-adopt-reset"
                && GitObjectId.IsFull(request.RecoveryLocalBeforeSha);
            if (!sameRequest)
            {
                witness = await LandRecoveryWitnessFinder.FindAsync(store.Witnesses, git, request, coordinates,
                    await git.CommonDirectoryAsync(repository, ct), expected, sourceObserved.Fingerprint!, ct);
                if (witness is null)
                    return await RefuseAsync(task, request, baseline, "source_dirty",
                        expected, ownerObserved.Sha, expected, ct, detail: "recovery_checkout_unproven");
                if (witness.Reason is not null)
                    return await RefuseAsync(task, request, baseline, witness.Reason,
                        expected, ownerObserved.Sha, expected, ct);
            }
        }
        else if (!inspected.Accepted)
            return await RefuseAsync(task, request, baseline, inspected.Reason ?? "source_identity_unreadable",
                null, ownerObserved.Sha, expected, ct, inspected.Diagnostic);

        // A target-start resolver carries the owner's work in its finished tip, not its starting history.
        // Prove that once, before even a resumed reset. A moved HEAD cannot prove its own adoption.
        string? provenAncestor = null;
        if (source.Role == AgentTaskRole.Merge)
        {
            var beforeLocal = witness?.LocalBeforeSha ?? request.RecoveryLocalBeforeSha ?? inspected.Snapshot?.HeadSha;
            var prior = beforeRemote ?? beforeLocal;
            if (request.SupersedesRequestId is Guid priorId)
            {
                var previous = await store.FindSupersededRequestAsync(priorId, ct);
                prior = previous?.TaskId == task.Id ? previous.ExpectedSourceSha : null;
            }
            var start = source.WorktreeBaseSha;
            if (!GitObjectId.IsFull(start) || start != request.RecoveryStartBaseSha
                || GitObjectId.TryNormalize(source.WorktreeBaseRequestedRef, out var requested) && requested != start
                || !GitObjectId.IsFull(prior))
                return await RefuseAsync(task, request, baseline, "adopt_source_lineage",
                    beforeLocal, ownerObserved.Sha, expected, ct);
            if (prior != start)
            {
                var contains = prior == expected ? true : await AncestryAsync(repository, prior!, expected, ct);
                if (contains is not true)
                    return await RefuseAsync(task, request, baseline,
                        contains is null ? "adopt_source_lineage_unreadable" : "adopt_source_lineage",
                        beforeLocal, ownerObserved.Sha, expected, ct);
                provenAncestor = prior;
            }
        }

        if (interruptedReset)
        {
            if (witness is not null)
            {
                if (witness.LocalBeforeSha != provenAncestor
                    && await AncestryAsync(repository, witness.LocalBeforeSha, expected, ct) is not true)
                    return await RefuseAsync(task, request, baseline, "source_dirty",
                        expected, ownerObserved.Sha, expected, ct, detail: "recovery_checkout_unproven");
                if (witness.LocalBeforeSha == beforeRemote) provenAncestor = beforeRemote;
                request.RecoveryLocalBeforeSha = witness.LocalBeforeSha;
                if (source.Role == AgentTaskRole.Merge) request.RecoveryOwnerRemoteBeforeSha = beforeRemote;
                request.RecoveryWitnessRequestId = witness.RequestId;
                request.RecoverySourceFingerprint = sourceObserved.Fingerprint;
                var recoveryPinPrefix = $"refs/antiphon/land/{task.Id:N}/{request.Id:N}/adopt";
                if (!(await git.PinAsync(repository, $"{recoveryPinPrefix}/local-before", witness.LocalBeforeSha, ct)).Succeeded
                    || !(await git.PinAsync(repository, $"{recoveryPinPrefix}/source", expected, ct)).Succeeded)
                    return await RefuseAsync(task, request, baseline, "adopt_source_pin_failed",
                        expected, ownerObserved.Sha, expected, ct);
                request.SourceResolutionState = LandSourceResolutionState.AdvanceStarted;
                request.SourceAdvanceChildOperation = "source-adopt-reset";
                if (await CheckpointAsync(task, request, baseline, ct) is { } intentStop) return intentStop;
                baseline = LandSourceCheckpointBaseline.From(request, task);
            }
            var proof = await git.InspectRecoveryCheckoutAsync(coordinates,
                request.RecoveryLocalBeforeSha!, expected, ct);
            if (!proof.Accepted)
                return await RefuseAsync(task, request, baseline,
                    proof.Reason == "adopt_local_changed" ? "adopt_local_changed" : "source_dirty",
                    expected, ownerObserved.Sha, expected, ct, detail: proof.Reason);
            var authority = await RecheckRecoveryAuthorityAsync(request, source, sourceObserved, ct);
            if (authority is not null)
                return await RefuseAsync(task, request, baseline, authority.Value.Code,
                    expected, ownerObserved.Sha, expected, ct, detail: authority.Value.Detail);
            if (ownerObserved.Sha is not null)
            {
                var remote = await git.RecheckSourceRemoteAsync(repository, coordinates.SourceFullRef,
                    ownerObserved.Sha, ownerObserved.Fingerprint!, ct);
                if (!remote.Accepted || remote.Sha != ownerObserved.Sha)
                    return await RefuseAsync(task, request, baseline, "adopt_source_remote_changed",
                        expected, remote.Sha, expected, ct);
            }
            proof = await git.InspectRecoveryCheckoutAsync(coordinates, request.RecoveryLocalBeforeSha!, expected, ct);
            if (!proof.Accepted)
                return await RefuseAsync(task, request, baseline,
                    proof.Reason == "adopt_local_changed" ? "adopt_local_changed" : "source_dirty",
                    expected, ownerObserved.Sha, expected, ct, detail: proof.Reason);
            var resetResume = await git.RunAsync(coordinates.WorktreePath, ["reset", "--hard", expected], ct);
            if (!resetResume.Succeeded)
                return await RefuseAsync(task, request, baseline, "adopt_local_reset_failed",
                    expected, ownerObserved.Sha, expected, ct);
            inspected = await git.InspectAsync(coordinates, LandInspectionScope.IdentityAndStatus, ct);
            if (!inspected.Accepted || inspected.Snapshot?.HeadSha != expected)
                return await RefuseAsync(task, request, baseline,
                    inspected.Reason == "status_untrusted" ? "status_untrusted" : "adopt_local_changed",
                    inspected.Snapshot?.HeadSha, ownerObserved.Sha, expected, ct, inspected.Diagnostic);
            request.SourceAdvanceChildProcessId = null;
            request.SourceAdvanceChildStartTicks = null;
        }
        var local = inspected.Snapshot!.HeadSha;
        if (request.RecoveryLocalBeforeSha is not null && local != request.RecoveryLocalBeforeSha && local != expected)
            return await RefuseAsync(task, request, baseline, "adopt_local_cas_changed",
                local, ownerObserved.Sha, expected, ct);

        if (request.RecoveryMode == LandRecoveryMode.AdoptReviewedSource && source.Role == AgentTaskRole.Code)
        {
            if (!GitObjectId.IsFull(source.WorktreeBaseSha))
                return await RefuseAsync(task, request, baseline, "adopt_source_lineage", local,
                    ownerObserved.Sha, expected, ct);
            var candidates = new List<string>();
            if (GitObjectId.IsFull(ownerObserved.Sha)) candidates.Add(ownerObserved.Sha!);
            if (GitObjectId.IsFull(request.RecoveryOwnerRemoteBeforeSha))
                candidates.Add(request.RecoveryOwnerRemoteBeforeSha!);
            candidates.Add(local);
            if (GitObjectId.IsFull(request.RecoveryLocalBeforeSha))
                candidates.Add(request.RecoveryLocalBeforeSha!);
            if (request.SupersedesRequestId is Guid oldId)
            {
                var old = await store.FindSupersededRequestAsync(oldId, ct);
                if (old is not null && GitObjectId.IsFull(old.ExpectedSourceSha))
                    candidates.Add(old.ExpectedSourceSha!);
            }
            var lineage = false;
            foreach (var candidate in candidates.Distinct(StringComparer.Ordinal))
            {
                if (candidate == source.WorktreeBaseSha) { lineage = true; break; }
                var ancestor = await AncestryAsync(repository, candidate, source.WorktreeBaseSha!, ct);
                if (ancestor is true) { lineage = true; break; }
                if (ancestor is null)
                    return await RefuseAsync(task, request, baseline, "adopt_source_lineage_unreadable",
                        local, ownerObserved.Sha, expected, ct);
            }
            if (!lineage)
                return await RefuseAsync(task, request, baseline, "adopt_source_lineage",
                    local, ownerObserved.Sha, expected, ct);
        }

        if (request.RecoveryMode == LandRecoveryMode.AdoptReviewedSource && beforeRemote is not null)
        {
            var patches = await git.RunAsync(repository, ["cherry", expected, beforeRemote], ct);
            if (!patches.Succeeded)
                return await RefuseAsync(task, request, baseline, "adopt_source_patch_evidence_unreadable",
                    local, beforeRemote, expected, ct);
            var uncontained = patches.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .Where(line => line.StartsWith("+ ", StringComparison.Ordinal))
                .Select(line => line[2..].Split(' ', StringSplitOptions.RemoveEmptyEntries)[0])
                .ToArray();
            request.RecoveryPatchesContained = uncontained.Length == 0;
            request.RecoveryUncontainedPatches = string.Join(",", uncontained);
        }
        var pinPrefix = $"refs/antiphon/land/{task.Id:N}/{request.Id:N}/adopt";
        foreach (var (name, sha) in new[] { ("local-before", request.RecoveryLocalBeforeSha ?? local), ("source", expected),
                     ("remote-before", beforeRemote) })
        {
            if (sha is null) continue;
            var pin = await git.PinAsync(repository, $"{pinPrefix}/{name}", sha, ct);
            if (!pin.Succeeded)
                return await RefuseAsync(task, request, baseline, "adopt_source_pin_failed",
                    local, ownerObserved.Sha, expected, ct);
        }
        request.RecoverySourceFingerprint ??= sourceObserved.Fingerprint;
        request.RecoveryLocalBeforeSha ??= local;
        request.RecoveryOwnerRemoteBeforeSha ??= beforeRemote;
        request.SourceResolutionState = LandSourceResolutionState.AdvanceStarted;
        if (await CheckpointAsync(task, request, baseline, ct) is { } stale) return stale;
        baseline = LandSourceCheckpointBaseline.From(request, task);
        if (local != expected)
        {
            var authority = await RecheckRecoveryAuthorityAsync(request, source, sourceObserved, ct);
            if (authority is not null)
                return await RefuseAsync(task, request, baseline, authority.Value.Code,
                    local, ownerObserved.Sha, expected, ct, detail: authority.Value.Detail);
            if (ownerObserved.Sha is not null)
            {
                var recheck = await git.RecheckSourceRemoteAsync(repository, coordinates.SourceFullRef,
                    ownerObserved.Sha, ownerObserved.Fingerprint!, ct);
                if (!recheck.Accepted || recheck.Sha != ownerObserved.Sha)
                    return await RefuseAsync(task, request, baseline, "adopt_source_remote_changed",
                        local, recheck.Sha, expected, ct);
            }
            request.SourceAdvanceChildOperation = "source-adopt-reset";
            if (await CheckpointAsync(task, request, baseline, ct) is { } resetStop) return resetStop;
            baseline = LandSourceCheckpointBaseline.From(request, task);
            await _boundary.ReachedAsync("source-adopt-before-ref-move", task.Id, request.Id, ct);
            var resetAuthority = await RecheckRecoveryAuthorityAsync(request, source, sourceObserved, ct);
            if (resetAuthority is not null)
                return await RefuseAsync(task, request, baseline, resetAuthority.Value.Code,
                    local, ownerObserved.Sha, expected, ct, detail: resetAuthority.Value.Detail);
            if (ownerObserved.Sha is not null)
            {
                var resetRemote = await git.RecheckSourceRemoteAsync(repository, coordinates.SourceFullRef,
                    ownerObserved.Sha, ownerObserved.Fingerprint!, ct);
                if (!resetRemote.Accepted || resetRemote.Sha != ownerObserved.Sha)
                    return await RefuseAsync(task, request, baseline, "adopt_source_remote_changed",
                        local, resetRemote.Sha, expected, ct);
            }
            // Preserve the ordinary adoption rule: identity and Git-visible status at L
            // must still be clean. Ignored files are not dirty in that rule. Refuse
            // before moving the branch, since a refusal after CAS leaves a half-reset.
            var beforeMove = await git.InspectAsync(coordinates, LandInspectionScope.IdentityAndStatus, ct);
            if (!beforeMove.Accepted || beforeMove.Snapshot?.HeadSha != local)
                return await RefuseAsync(task, request, baseline,
                    beforeMove.Accepted ? "adopt_local_changed" : beforeMove.Reason ?? "source_identity_unreadable",
                    beforeMove.Snapshot?.HeadSha, ownerObserved.Sha, expected, ct);
            var moved = await git.RunAsync(repository,
                ["update-ref", "--no-deref", coordinates.SourceFullRef, expected, local], ct);
            if (!moved.Succeeded)
                return await RefuseAsync(task, request, baseline, "adopt_local_cas_rejected",
                    local, ownerObserved.Sha, expected, ct);
            await _boundary.ReachedAsync("source-adopt-ref-moved-before-reset", task.Id, request.Id, ct);
            // CAS moved HEAD to S, but the index and bytes are still at L. Re-prove
            // only identity here, without a successful-path save or a dirty check.
            var beforeReset = await git.InspectAsync(coordinates, LandInspectionScope.IdentityOnly, ct);
            var resetIdentity = beforeReset.Snapshot;
            var moveIdentity = beforeMove.Snapshot!;
            if (!beforeReset.Accepted || resetIdentity is null
                || resetIdentity.HeadSha != expected || resetIdentity.BranchSha != expected
                || !SamePath(resetIdentity.CommonDirectory, moveIdentity.CommonDirectory)
                || !SamePath(resetIdentity.RegisteredPath, moveIdentity.RegisteredPath)
                || !SamePath(resetIdentity.GitDirectory, moveIdentity.GitDirectory)
                || resetIdentity.SymbolicHead != moveIdentity.SymbolicHead)
                return await RefuseAsync(task, request, baseline, "adopt_local_changed",
                    resetIdentity?.HeadSha, ownerObserved.Sha, expected, ct, beforeReset.Diagnostic);
            var reset = await git.RunAsync(coordinates.WorktreePath, ["reset", "--hard", expected], ct);
            if (!reset.Succeeded)
                return await RefuseAsync(task, request, baseline, "adopt_local_reset_failed",
                    local, ownerObserved.Sha, expected, ct);
            var afterLocal = await git.InspectAsync(coordinates, LandInspectionScope.IdentityAndStatus, ct);
            if (!afterLocal.Accepted || afterLocal.Snapshot!.HeadSha != expected)
                return await RefuseAsync(task, request, baseline,
                    afterLocal.Reason == "status_untrusted" ? "status_untrusted" : "adopt_local_changed",
                    afterLocal.Snapshot?.HeadSha, ownerObserved.Sha, expected, ct, afterLocal.Diagnostic);
            request.SourceAdvanceChildOperation = null;
            request.SourceAdvanceChildProcessId = null;
            request.SourceAdvanceChildStartTicks = null;
            if (await CheckpointAsync(task, request, baseline, ct) is { } advancedStop) return advancedStop;
            baseline = LandSourceCheckpointBaseline.From(request, task);
        }
        if (request.SourceAdvanceChildOperation == "source-adopt-reset")
        {
            request.SourceAdvanceChildOperation = null;
            request.SourceAdvanceChildProcessId = null;
            request.SourceAdvanceChildStartTicks = null;
            if (await CheckpointAsync(task, request, baseline, ct) is { } resetFinalStop) return resetFinalStop;
            baseline = LandSourceCheckpointBaseline.From(request, task);
        }

        if (ownerObserved.Sha != expected)
        {
            var authority = await RecheckRecoveryAuthorityAsync(request, source, sourceObserved, ct);
            if (authority is not null)
                return await RefuseAsync(task, request, baseline, authority.Value.Code,
                    local, ownerObserved.Sha, expected, ct, detail: authority.Value.Detail);
            if (ownerObserved.Sha is not null)
            {
                var recheck = await git.RecheckSourceRemoteAsync(repository, coordinates.SourceFullRef,
                    ownerObserved.Sha, ownerObserved.Fingerprint!, ct);
                if (!recheck.Accepted || recheck.Sha != ownerObserved.Sha)
                    return await RefuseAsync(task, request, baseline, "adopt_source_remote_changed",
                        local, recheck.Sha, expected, ct);
            }
            request.SourceAdvanceChildOperation = "source-adopt-push";
            if (await CheckpointAsync(task, request, baseline, ct) is { } pushStop) return pushStop;
            baseline = LandSourceCheckpointBaseline.From(request, task);
            var pushed = await git.PushSourceOwnedAsync(repository, coordinates.SourceFullRef, expected,
                ownerObserved.Sha, ownerObserved.Fingerprint!, StartedAsync, ct);
            baseline = LandSourceCheckpointBaseline.From(request, task);
            if (!pushed.Succeeded)
                return await RefuseAsync(task, request, baseline, "adopt_source_push_rejected",
                    local, ownerObserved.Sha, expected, ct);
            request.SourceAdvanceChildOperation = null;
            request.SourceAdvanceChildProcessId = null;
            request.SourceAdvanceChildStartTicks = null;
            if (await CheckpointAsync(task, request, baseline, ct) is { } pushedStop) return pushedStop;
            baseline = LandSourceCheckpointBaseline.From(request, task);
        }
        var finalRemote = await git.RecheckSourceRemoteAsync(repository, coordinates.SourceFullRef,
            expected, ownerObserved.Fingerprint!, ct);
        if (!finalRemote.Accepted || finalRemote.Sha != expected)
            return await RefuseAsync(task, request, baseline, "adopt_source_push_unconfirmed",
                local, finalRemote.Sha, expected, ct);
        if (request.RecoveryMode == LandRecoveryMode.OwnerReviewedSource)
            request.RecoveryRelationship = "OwnerRemote";
        else if (beforeRemote is null)
            request.RecoveryRelationship = "NewOwnerRef";
        else
        {
            var ancestry = beforeRemote == provenAncestor ? true : await AncestryAsync(repository, beforeRemote, expected, ct);
            if (ancestry is null)
                return await RefuseAsync(task, request, baseline, "adopt_source_ancestry_unreadable",
                    local, finalRemote.Sha, expected, ct);
            request.RecoveryRelationship = ancestry.Value ? "Descendant" : "Rewritten";
        }
        request.RecoveryOwnerRemoteAfterSha = expected;
        request.RecoveryAdoptedAt = clock.GetUtcNow().UtcDateTime;
        request.SourceResolutionState = LandSourceResolutionState.None;
        if (await CheckpointAsync(task, request, baseline, ct) is { } finalStop) return finalStop;
        return null;
    }

    private async Task<(string Code, string? Detail)?> RecheckRecoveryAuthorityAsync(AgentTaskLandRequest request, AgentTask source,
        LandingSourceObservation observed, CancellationToken ct)
    {
        var committed = await store.FindCommittedRequestAsync(request, ct);
        var owner = await store.FindRequestOwnerAsync(request, ct);
        if (committed is null || owner is null || !committed.IsPending
            || owner.CurrentLandRequestId != request.Id
            || !LandApproval.RecoveryStatusEligible(owner.Status)
            || committed.ExpectedSourceSha != request.ExpectedSourceSha
            || committed.ReviewEvidenceId != request.ReviewEvidenceId
            || committed.RecoveryMode != request.RecoveryMode
            || committed.RecoverySourceTaskId != request.RecoverySourceTaskId
            || committed.RecoveryLocalBeforeSha != request.RecoveryLocalBeforeSha
            || committed.SourceAdvanceChildOperation != request.SourceAdvanceChildOperation)
            return ("adopt_authority_changed", null);
        if (request.SourceAdvanceChildOperation == "source-adopt-reset" && request.RecoveryLocalBeforeSha is { } local)
        {
            var prefix = $"refs/antiphon/land/{request.TaskId:N}/{request.Id:N}/adopt";
            var localPin = await git.RunAsync(request.RepositoryPathSnapshot!,
                ["show-ref", "--verify", "--hash", $"{prefix}/local-before"], ct);
            var sourcePin = await git.RunAsync(request.RepositoryPathSnapshot!,
                ["show-ref", "--verify", "--hash", $"{prefix}/source"], ct);
            if (!localPin.Succeeded || localPin.Output.Trim() != local
                || !sourcePin.Succeeded || sourcePin.Output.Trim() != request.ExpectedSourceSha)
                return ("adopt_source_pin_changed", null);
        }
        try
        {
            await LandApproval.LoadRecoveryEvidenceAsync(store.Approvals, request.ReviewEvidenceId!.Value,
                request.ExpectedSourceSha!, source, ct,
                request.RecoveryMode == LandRecoveryMode.AdoptReviewedSource
                    ? LandApproval.EvidenceIdentity.AdoptionSource : LandApproval.EvidenceIdentity.RecoveryOwner);
        }
        catch (Antiphon.Server.Application.Exceptions.ConflictException ex)
        {
            return (ex.Code ?? "recovery_review_invalid", ex.Message);
        }
        var remote = await git.RecheckSourceRemoteAsync(request.RepositoryPathSnapshot!,
            request.RecoverySourceFullRef!, request.ExpectedSourceSha!, observed.Fingerprint!, ct);
        return remote.Accepted && remote.Sha == request.ExpectedSourceSha
            ? null : (remote.Reason ?? "recovery_source_changed", null);
    }

    private async Task<LandingSourceGraph> ClassifyAsync(string repository, string local, string remote, CancellationToken ct)
    {
        if (local == remote) return new(LandSourceRelationship.Equal, null);
        if (await AncestryAsync(repository, local, remote, ct) is not { } localIsAncestor)
            return new(LandSourceRelationship.Unavailable, "source_remote_ancestry_error");
        if (await AncestryAsync(repository, remote, local, ct) is not { } remoteIsAncestor)
            return new(LandSourceRelationship.Unavailable, "source_remote_ancestry_error");
        if (localIsAncestor) return new(LandSourceRelationship.Behind, null);
        if (remoteIsAncestor) return new(LandSourceRelationship.LocalAhead, null);
        return new(LandSourceRelationship.Diverged, "source_remote_diverged");
    }

    /// <summary>Whether <paramref name="ancestor"/> is an ancestor of <paramref name="descendant"/>; null when git cannot say.</summary>
    private async Task<bool?> AncestryAsync(string repository, string ancestor, string descendant, CancellationToken ct)
    {
        try { return await git.Open(repository).IsAncestorAsync(ancestor, descendant, ct); }
        catch (GitCommandException) { return null; }
    }

    private async Task<Result> RefuseObservedAsync(AgentTask task, AgentTaskLandRequest request,
        LandSourceCheckpointBaseline baseline, string local, LandingSourceObservation observed,
        LandingSourceGraph graph, string reason, CancellationToken ct, string? candidate = null)
    {
        request.LocalBeforeSha = local;
        request.RemoteSourceSha = observed.Sha;
        request.RemoteSourceFingerprint = observed.Fingerprint;
        request.SourceObservationRef = observed.ObservationRef;
        request.SourceObservedAt = clock.GetUtcNow().UtcDateTime;
        request.SourceRelationship = graph.Relationship;
        request.CandidateSourceSha = candidate;
        request.SourceRefusalReason = reason;
        return await PersistRefusalAsync(task, request, baseline, reason, ct);
    }

    private async Task<Result> RefuseAsync(AgentTask task, AgentTaskLandRequest request,
        LandSourceCheckpointBaseline baseline, string reason, string? local, string? remote,
        string? candidate, CancellationToken ct, LandInspectionDiagnostic? diagnostic = null, string? detail = null)
    {
        request.SourceRefusalReason = reason;
        request.LocalBeforeSha = local;
        request.RemoteSourceSha = remote;
        request.CandidateSourceSha = candidate;
        if (diagnostic is not null) LandFailureDiagnostic.ApplyInspection(request, diagnostic);
        return await PersistRefusalAsync(task, request, baseline, reason, ct, diagnostic, detail);
    }

    private async Task<Result> PersistRefusalAsync(AgentTask task, AgentTaskLandRequest request,
        LandSourceCheckpointBaseline baseline, string reason, CancellationToken ct,
        LandInspectionDiagnostic? diagnostic = null, string? detail = null)
    {
        var applied = await _writer.ApplyAsync(task, request, baseline, LandSourceCheckpointPatch.From(request), ct);
        if (applied.Disposition == LandSourceCheckpointDisposition.StaleRequest) return Result.Stale();
        if (applied.Disposition == LandSourceCheckpointDisposition.SourceStateChanged)
            throw new LandSourceResolutionConflictException();
        return Result.Refused(reason, diagnostic, reason == "status_untrusted"
            ? "Git status wrote to stderr; worktree cleanliness could not be verified."
            : detail);
    }

    private async Task<Result?> CheckpointAsync(AgentTask task, AgentTaskLandRequest request,
        LandSourceCheckpointBaseline baseline, CancellationToken ct)
    {
        var applied = await _writer.ApplyAsync(task, request, baseline, LandSourceCheckpointPatch.From(request), ct);
        if (applied.Disposition == LandSourceCheckpointDisposition.Applied) return null;
        if (applied.Disposition == LandSourceCheckpointDisposition.StaleRequest) return Result.Stale();
        throw new LandSourceResolutionConflictException();
    }

    private async Task<string?> RecheckRemoteAsync(string repository, string sourceFullRef,
        LandingSourceObservation accepted, CancellationToken ct)
    {
        var recheck = await git.RecheckSourceRemoteAsync(repository, sourceFullRef, accepted.Sha!, accepted.Fingerprint!, ct);
        if (!recheck.Accepted) return recheck.Reason ?? "source_remote_unreadable";
        return recheck.Sha == accepted.Sha && recheck.Fingerprint == accepted.Fingerprint ? null : "source_remote_changed";
    }

    private static string FullRef(string branch) =>
        branch.StartsWith("refs/", StringComparison.Ordinal) ? branch : "refs/heads/" + branch;
    private static bool SamePath(string left, string right) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
