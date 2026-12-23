using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Files;
using Antiphon.Server.Infrastructure.Git;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>CardDone admission into the existing typed retirement executor.</summary>
public sealed class CardWorktreeCleanupExecutor(ICardWorktreeExecutorStore store, IUnitOfWork unitOfWork,
    ISetBasedWriter writer, ITaskWorkspaceContextReader workspaces, ILandingGit git,
    CardDoneArtifactPreservation artifacts, TaskWorktreeRetirementService retirement,
    WorkspaceUseAdmission admission, TimeProvider clock, IOptions<WorktreeResidueSettings> settings,
    IOptions<GitSettings> gitSettings, AgentTaskLandService land)
{
    internal Func<CancellationToken, Task>? BeforeIntentAsync { get; set; }
    internal Func<CancellationToken, Task>? AfterIntentAsync { get; set; }
    internal Func<CancellationToken, Task>? BeforeOutcomeAsync { get; set; }
    internal Func<string, Guid, CancellationToken, Task>? DesktopBoundaryAsync { get; set; }

    public Task<WorktreeRemoval> TryAsync(Guid endpointId, Guid? runId, CancellationToken ct) =>
        TryScheduledAsync(endpointId, runId, null, ct);

    internal async Task<WorktreeRemoval> TryScheduledAsync(Guid endpointId, Guid? runId,
        Func<CancellationToken, Task<string?>>? accept, CancellationToken ct)
    {
        var endpoint = await store.GetEndpointAsync(endpointId, ct);
        if (runId is Guid run && accept is null)
            return new(false, false, false, await store.FindPreviewAsync(run, ct) == true ? "preview" : "admission_required");
        var entry = endpoint.OperationId is null ? "card-admission" : "card-replay";
        if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("before:" + entry, endpoint.Target.TaskId, ct);
        var owner = await store.GetTaskAsync(endpoint.Target.TaskId, ct);
        if (endpoint.OperationId is null && await DesktopWorkspaceCleanup.DecideAsync(workspaces, owner, ct) is { } initialDesktop)
            return await RecordDesktopDecisionAsync(endpoint, initialDesktop, ct);
        if (endpoint.OperationId is not null && await DesktopWorkspaceCleanup.DecideAsync(workspaces, owner, ct) is { } replayDesktop)
            return await RecordDesktopDecisionAsync(endpoint, replayDesktop, ct);
        if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("unsafe:" + entry, endpoint.Target.TaskId, ct);
        if (endpoint.State == CardWorktreeCleanupEndpointState.Complete)
            return new(endpoint.RegistrationRemoved == true, endpoint.DirectoryRemoved == true, endpoint.BranchRemoved == true, null);
        // D-2: Execute, preview and cohort bind every destructive entry, including an already admitted replay.
        var policyReason = CardWorktreeCleanupPolicy.DestructiveAdmissionRefusal(settings.Value, endpoint.Target.Cleanup.DoneAt, preview: false);
        if (policyReason is not null)
        {
            if (endpoint.OperationId is not null)
                return new(false, false, false, policyReason);
            return await RefuseAsync(endpoint, policyReason, ct);
        }
        var task = owner;
        if (endpoint.OperationId is null && await EligibilityAsync(task, endpoint, ct) is { } refusal)
            return await RefuseAsync(endpoint, refusal, ct);
        if (endpoint.Target.LandingOperationId is not null && endpoint.OperationId is Guid requestId
            && await land.ExistingCleanupRequestAsync(requestId, ct) is { } existing)
            return new(false, false, false, existing);
        if (accept is not null && await accept(ct) is { } withheld)
            return new(false, false, false, withheld);
        if (endpoint.OperationId is not null && endpoint.Target.RetirementId is Guid prior)
            return await ExecuteAsync(endpoint, await store.GetRetirementAsync(prior, ct), runId, ct);
        if (endpoint.OperationId is not null && endpoint.Target.LandingOperationId is not null)
            return await QueuePublicationAsync(endpoint, runId, ct);

        var publication = await ConfirmedPublicationAsync(task, endpoint, ct);
        var source = new LandSourceCoordinates(task.Id, endpoint.RepositoryPath, endpoint.WorktreePath,
            endpoint.SourceFullRef, WorkspaceReservationKey.NormalizeRef(task.MergeTargetRef ?? "master"));
        var inspected = await git.InspectAsync(source, LandInspectionScope.Full, ct);
        if (!inspected.Accepted) return await RefuseAsync(endpoint, inspected.Reason ?? "source_changed", ct);
        var snapshot = inspected.Snapshot!;
        var destination = await git.DestinationAsync(source.RepositoryPath, source.TargetFullRef, ct);
        var retirementId = Guid.NewGuid();
        if (publication is not null && (snapshot.HeadSha != publication.ExpectedDeletionSha
            || !WorkspaceReservationKey.PathsEqual(snapshot.CommonDirectory, publication.CommonDirectory)
            || !WorkspaceReservationKey.PathsEqual(snapshot.GitDirectory, publication.GitDirectory)
            || destination != new LandingDestination(publication.RemoteName, publication.DestinationFullRef, publication.RemoteFingerprint)))
            return await RefuseAsync(endpoint, "publication_identity_changed", ct);
        var observed = publication is null
            ? await git.ObserveRetirementAsync(source.RepositoryPath, destination, snapshot.HeadSha, retirementId, "cleanup-observed", ct)
            : await git.ObserveAsync(source.RepositoryPath, destination, publication.VerifiedSourceSha!,
                publication.RecoveryRefPrefix + "/cleanup-observed", ct);
        if (observed.Reason is not null || !observed.ContainsSource)
            return await RefuseAsync(endpoint, observed.Reason ?? "unlanded_work", ct);
        var roots = Infrastructure.Data.CardDoneArtifactRoots.Expand(
            await store.ListArtifactRootPathsAsync(endpoint.Target.CleanupId, ct));
        var priorRelease = await store.FindActiveRetirementAsync(task.Id, task.Attempt, ct);
        var missingReviewed = publication is null && priorRelease?.MissingReportReviewed == true;
        var recordedReportPath = task.ResultFilePath;
        var reason = await artifacts.EnsureAsync(task, roots, missingReviewed, ct);
        if (reason is not null) return await RefuseAsync(endpoint, reason, ct);
        var digest = CardDoneArtifactPreservation.Digest(task.Result);
        if (BeforeIntentAsync is not null) await BeforeIntentAsync(ct);
        if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("before:card-intent", task.Id, ct);

        // Take row locks before the shared admission lock. Create can hold the card row
        // while admitting a consumer, so this order also prevents a cross-connection cycle.
        // Git inspection and artifact preservation finished above.
        using (var admissionLock = store.MeasureAdmissionLock())
        await using (var tx = await unitOfWork.BeginAsync(ct, joinExisting: false))
        {
            var card = await store.LockCardAsync(endpoint.Target.Cleanup.CardId, ct);
            // The card lock serializes competing issuers. A losing inspector must
            // neither start a second command nor overwrite the winner's receipt.
            await store.ReloadEndpointAsync(endpoint, ct);
            if (endpoint.OperationId is not null)
                return new(false, false, false, "endpoint_already_claimed");
            var currentGeneration = await store.LatestDoneRevisionIdAsync(card.Id, ct);
            var fresh = await store.LockTaskAsync(task.Id, ct);
            if (await DesktopWorkspaceCleanup.DecideAsync(workspaces, fresh, ct) is { } intentDesktop)
            {
                await tx.RollbackAsync(ct);
                await tx.DisposeAsync();
                return await RecordDesktopDecisionAsync(endpoint, intentDesktop, ct);
            }
            if (DesktopBoundaryAsync is not null) await DesktopBoundaryAsync("unsafe:card-intent", task.Id, ct);
            try
            {
                await admissionLock.AcquireAsync(ct);
            }
            catch (WorkspaceAdmissionBusyException)
            {
                return new(false, false, false, WorkspaceAdmissionBusyException.ProblemCode);
            }
            reason = !DoneAuthorizes(card) || currentGeneration != endpoint.Target.Cleanup.DoneRevisionId
                ? "done_generation_revoked"
                : fresh.Attempt != task.Attempt || fresh.Status != task.Status
                    || fresh.ConcurrencyToken != task.ConcurrencyToken
                    || !CoordinatesMatch(fresh, endpoint) ? "task_snapshot_changed"
                : CardDoneArtifactPreservation.Digest(fresh.Result) != digest ? "report_changed"
                : fresh.ResultFilePath != recordedReportPath || fresh.DeliverablePath != task.DeliverablePath
                    || fresh.DeliverablePdfPath != task.DeliverablePdfPath || fresh.DeliverableBundleDir != task.DeliverableBundleDir
                    ? "artifact_changed"
                : CardWorktreeCleanupService.ClassifyOwnership(fresh, endpoint.WorktreePath, endpoint.SourceFullRef, ManagedRoot());
            if (reason is null)
            {
                reason = await EligibilityAsync(fresh, endpoint, ct);
                if (reason is null && (await ConfirmedPublicationAsync(fresh, endpoint, ct))?.Id != publication?.Id)
                    reason = "publication_identity_changed";
            }
            if (reason is not null)
            {
                await tx.RollbackAsync(ct);
                admissionLock.Released();
                return await RefuseAsync(endpoint, reason, ct);
            }
            if (priorRelease is not null)
            {
                if (priorRelease.CommandIntentId is not null)
                {
                    await tx.RollbackAsync(ct);
                    admissionLock.Released();
                    return await RefuseAsync(endpoint, "retirement_in_progress", ct);
                }
                await writer.UpdateAsync<TaskWorktreeRetirement>(r => r.Id == priorRelease.Id,
                    [ColumnValue<TaskWorktreeRetirement>.Of(r => r.Active, false)], ct);
            }
            var now = clock.GetUtcNow().UtcDateTime;
            var operationId = Guid.NewGuid();
            var attemptId = Guid.NewGuid();
            TaskWorktreeRetirement? row = null;
            if (publication is null)
            {
                row = new TaskWorktreeRetirement
                {
                    Id = retirementId, TaskId = task.Id, TaskAttempt = task.Attempt, TerminalStatus = task.Status,
                    TaskCompletedAt = task.CompletedAt!.Value, ReportDigest = digest, MissingReportReviewed = missingReviewed,
                    ReleasedTaskRevision = task.ConcurrencyToken, CallerIdentity = "card-done",
                    ReleaseReason = "Done generation " + currentGeneration, ReleasedAt = now,
                    RepositoryPath = source.RepositoryPath, WorktreePath = source.WorktreePath,
                    CommonDirectory = snapshot.CommonDirectory, GitDirectory = snapshot.GitDirectory,
                    SourceFullRef = source.SourceFullRef, SourceSha = snapshot.HeadSha, TargetFullRef = source.TargetFullRef,
                    RemoteName = destination.RemoteName, DestinationFullRef = destination.FullRef,
                    RemoteFingerprint = destination.Fingerprint, ObservedTargetSha = observed.Sha,
                    ResultPreservationPath = task.ResultFilePath, ClaimedAt = now, ClaimAttemptId = attemptId,
                    CommandIntentId = operationId, CommandStartedAt = now, State = WorktreeRetirementState.CommandStarted,
                    UpdatedAt = now
                };
                store.AddRetirement(row);
                store.AddAttempt(new TaskWorktreeRetirementAttempt
                {
                    Id = attemptId, RetirementId = row.Id, SweepRunId = runId, AttemptNumber = 1,
                    CreatedAt = now, StartedAt = now, NotBefore = now, ReleasedTaskRevision = task.ConcurrencyToken,
                    CommandIntentId = operationId, CommandIntentAt = now
                });
            }
            store.AddReservation(new WorkspaceUseReservation
            {
                Id = Guid.NewGuid(), Generation = 1, CanonicalPath = source.WorktreePath,
                SourceFullRef = source.SourceFullRef, CommonDirectory = source.RepositoryPath,
                TaskId = task.Id, RetirementId = row?.Id,
                Kind = publication is null ? WorkspaceReservationKind.Retirement : WorkspaceReservationKind.HistoricalFence,
                Active = true, CreatedAt = now
            });
            endpoint.Target.RetirementId = row?.Id;
            endpoint.Target.LandingOperationId = publication?.Id;
            endpoint.SourceSha = snapshot.HeadSha;
            endpoint.CommonDirectory = snapshot.CommonDirectory;
            endpoint.GitDirectory = snapshot.GitDirectory;
            endpoint.ReportDigest = digest;
            endpoint.OperationId = operationId;
            endpoint.RequestDigest = CardDoneArtifactPreservation.Digest(endpoint.Id + "\n" + snapshot.HeadSha + "\n" + digest);
            endpoint.IntentAt = now;
            endpoint.State = CardWorktreeCleanupEndpointState.IntentRecorded;
            endpoint.Attempts++;
            endpoint.UpdatedAt = now;
            endpoint.ConcurrencyToken = Guid.NewGuid();
            await writer.UpdateAsync<AgentTask>(t => t.Id == task.Id,
                [ColumnValue<AgentTask>.Of(t => t.ResultFilePath, task.ResultFilePath)], ct);
            await unitOfWork.SaveAsync(ct);
            await tx.CommitAsync(ct);
        }
        if (AfterIntentAsync is not null) await AfterIntentAsync(ct);
        if (publication is not null) return await QueuePublicationAsync(endpoint, runId, ct);
        return await ExecuteAsync(endpoint, await store.GetRetirementAsync(retirementId, ct), runId, ct);
    }

    private async Task<string?> EligibilityAsync(AgentTask task, CardWorktreeCleanupEndpoint endpoint, CancellationToken ct)
    {
        var card = await store.GetCardAsync(endpoint.Target.Cleanup.CardId, ct);
        if (!DoneAuthorizes(card)) return "done_required";
        if (task.Status is not (AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled)) return "terminal_required";
        if (CardWorktreeCleanupPolicy.SettlingRefusal(task.CompletedAt, clock.GetUtcNow().UtcDateTime, settings.Value.MinSettledMinutes) is not null)
            return "settling";
        if (task.CardId != card.Id || task.Attempt != endpoint.Target.TaskAttempt || !CoordinatesMatch(task, endpoint)) return "task_snapshot_changed";
        var ownership = CardWorktreeCleanupService.ClassifyOwnership(task, endpoint.WorktreePath, endpoint.SourceFullRef, ManagedRoot());
        if (ownership is not null) return ownership;
        if (await store.HasPendingLandRequestAsync(task.Id, ct)) return "recovery_debt";
        if (await store.HasActiveLandingAsync(task.Id, ct))
        {
            var publication = await ConfirmedPublicationAsync(task, endpoint, ct);
            if (publication is null) return "recovery_debt";
            if (publication.Cleanup == LandCleanupStatus.Abandoned) return "cleanup_abandoned";
        }
        if (await HasActiveConsumerAsync(task, endpoint, ct)) return "live_owner";
        // An ended DB row alone does not certify that a bound process is gone.
        if (task.AgentId is not null) return "process_ownership_unknown";
        var owners = await store.ListOtherTaskCoordinatesAsync(task.Id, ct);
        if (owners.Any(t => WorkspaceReservationKey.PathsEqual(t.WorktreePath ?? "", endpoint.WorktreePath)
            || WorkspaceReservationKey.NormalizeRef(t.WorktreeBranch) == endpoint.SourceFullRef)) return "identity_ambiguous";
        return null;
    }

    private async Task<AgentTaskLanding?> ConfirmedPublicationAsync(AgentTask task, CardWorktreeCleanupEndpoint endpoint, CancellationToken ct)
    {
        if (task.ActiveLandingId is not Guid id || task.Status != AgentTaskStatus.Succeeded
            || task.Role == AgentTaskRole.Mutation || task.SourceLandingOperationId is not null || task.RepairSourceTaskId is not null)
            return null;
        var op = await store.FindLandingAsync(id, task.Id, ct);
        return op is not null && op.Active && new AgentTaskLandingState().HasPublication(op)
            && op.Cleanup != LandCleanupStatus.Complete && op.ExpectedDeletionSha is not null
            && op.SourceFullRef == endpoint.SourceFullRef && op.TargetFullRef == WorkspaceReservationKey.NormalizeRef(task.MergeTargetRef ?? "master")
            && WorkspaceReservationKey.PathsEqual(op.RepositoryPath, endpoint.RepositoryPath)
            && WorkspaceReservationKey.PathsEqual(op.WorktreePath, endpoint.WorktreePath) ? op : null;
    }

    private async Task<WorktreeRemoval> QueuePublicationAsync(CardWorktreeCleanupEndpoint endpoint, Guid? runId, CancellationToken ct)
    {
        var request = await land.RequestCardDoneCleanupRetryAsync(endpoint.Id, runId, ct);
        await store.ReloadEndpointAsync(endpoint, ct);
        return new(endpoint.RegistrationRemoved == true, endpoint.DirectoryRemoved == true, endpoint.BranchRemoved == true,
            runId is null && endpoint.State == CardWorktreeCleanupEndpointState.Complete ? null
                : request.Status == "queued" ? "publication_cleanup_queued" : request.Status);
    }

    private async Task<bool> HasActiveConsumerAsync(AgentTask task, CardWorktreeCleanupEndpoint endpoint, CancellationToken ct)
    {
        if (await admission.HasLiveTaskConsumerAsync(endpoint.WorktreePath, endpoint.SourceFullRef, task.Id, ct)
            || await admission.HasLiveSessionOwnerAsync(endpoint.WorktreePath, ct)) return true;
        var key = WorkspaceReservationKey.For(endpoint.WorktreePath, endpoint.SourceFullRef, endpoint.RepositoryPath);
        var reservations = await store.ListActiveReservationsAsync(ct);
        return reservations.Any(r => WorkspaceReservationKey.Same(r.CanonicalPath, r.SourceFullRef, r.CommonDirectory, key));
    }

    private async Task<WorktreeRemoval> ExecuteAsync(CardWorktreeCleanupEndpoint endpoint, TaskWorktreeRetirement row, Guid? runId, CancellationToken ct)
    {
        WorktreeRemoval result;
        try
        {
            result = await retirement.TryRetireCardDoneAsync(row, endpoint.Id, runId, ct);
        }
        catch (WorkspaceAdmissionBusyException)
        {
            return new(false, false, false, WorkspaceAdmissionBusyException.ProblemCode);
        }
        if (BeforeOutcomeAsync is not null) await BeforeOutcomeAsync(ct);
        if (result.DesktopCleanupDisposition == DesktopCleanupDisposition.NotRequired)
            return await RecordDesktopDecisionAsync(endpoint, result, ct);
        endpoint.DirectoryRemoved = result.DirectoryGone;
        endpoint.RegistrationRemoved = result.Unregistered;
        endpoint.BranchRemoved = result.BranchDeleted;
        endpoint.State = result.IsClean ? CardWorktreeCleanupEndpointState.Complete
            : result.DirectoryGone || result.Unregistered || result.BranchDeleted ? CardWorktreeCleanupEndpointState.Partial
            : CardWorktreeCleanupEndpointState.Refused;
        endpoint.Reason = result.Residue;
        endpoint.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        endpoint.ConcurrencyToken = Guid.NewGuid();
        await unitOfWork.SaveAsync(ct);
        return result;
    }

    private async Task<WorktreeRemoval> RecordDesktopDecisionAsync(CardWorktreeCleanupEndpoint endpoint,
        WorktreeRemoval decision, CancellationToken ct)
    {
        if (decision.DesktopCleanupDisposition != DesktopCleanupDisposition.NotRequired)
            return await RefuseAsync(endpoint, decision.Residue!, ct);
        if (endpoint.State == CardWorktreeCleanupEndpointState.Complete) return decision; // Preserve a historical receipt.
        endpoint.Target.DesktopWorkspaceKind = decision.DesktopWorkspaceKind;
        endpoint.Target.TaskRefWorkspaceBindingId = decision.TaskRefWorkspaceBindingId;
        endpoint.Target.DesktopCleanupDisposition = DesktopCleanupDisposition.NotRequired;
        endpoint.State = CardWorktreeCleanupEndpointState.NotRequired;
        endpoint.DirectoryRemoved = endpoint.RegistrationRemoved = endpoint.BranchRemoved = false;
        endpoint.Reason = DesktopWorkspaceCleanup.NotRequiredReason;
        endpoint.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        endpoint.ConcurrencyToken = Guid.NewGuid();
        await unitOfWork.SaveAsync(ct);
        return decision;
    }

    private async Task<WorktreeRemoval> RefuseAsync(CardWorktreeCleanupEndpoint endpoint, string reason, CancellationToken ct)
    {
        endpoint.State = reason == "done_generation_revoked" ? CardWorktreeCleanupEndpointState.Revoked : CardWorktreeCleanupEndpointState.Refused;
        endpoint.Reason = reason;
        endpoint.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        endpoint.ConcurrencyToken = Guid.NewGuid();
        await unitOfWork.SaveAsync(ct);
        return new(false, false, false, reason);
    }

    private static bool CoordinatesMatch(AgentTask task, CardWorktreeCleanupEndpoint endpoint) =>
        WorkspaceReservationKey.PathsEqual(task.RepoPath ?? "", endpoint.RepositoryPath)
        && WorkspaceReservationKey.PathsEqual(task.WorktreePath ?? "", endpoint.WorktreePath)
        && WorkspaceReservationKey.NormalizeRef(task.WorktreeBranch) == endpoint.SourceFullRef;

    internal string ManagedRoot() => WorktreeRoots.Resolve(gitSettings.Value);

    private static bool DoneAuthorizes(Card card) => card.Status == CardStatus.Done;
}
