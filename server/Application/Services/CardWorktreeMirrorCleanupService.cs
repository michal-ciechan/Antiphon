using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Files;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

// Callable S7/S8 coordinator. Program and the residue sweep do not compose it
// (C1032_RecoveryInertServerComposition).
public sealed class CardWorktreeMirrorCleanupService(ICardWorktreeMirrorCleanupStore store, IUnitOfWork work,
    ISessionRunnerDirectory runners,
    ILandingGit git, CardDoneArtifactPreservation artifacts, WorkspaceUseAdmission admission, TimeProvider clock,
    IOptions<WorktreeResidueSettings> settings, ICompletedCardWorkspaceClient? testClient = null,
    IOptions<PhoneHomeRunnerSettings>? phoneHome = null)
{
    internal Func<CancellationToken, Task>? BeforeIntentAsync { get; set; }
    internal Func<CancellationToken, Task>? AfterIntentAsync { get; set; }

    // C1032_RecoveryCrashHandoffs: delay persisted as NextAttemptAt after a transport loss.
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);

    public Task<CompletedCardWorkspaceRemovalResponse> TryAsync(Guid endpointId, Guid? runId, CancellationToken ct) =>
        TryScheduledAsync(endpointId, runId, null, ct);

    internal async Task<CompletedCardWorkspaceRemovalResponse> TryScheduledAsync(Guid endpointId, Guid? runId,
        Func<CancellationToken, Task<string?>>? accept, CancellationToken ct)
    {
        var endpoint = await store.GetEndpointAsync(endpointId, ct);
        if (runId is Guid run && accept is null)
            return Hold(await store.FindPreviewAsync(run, ct) == true ? "preview" : "admission_required");
        if (CardWorktreeCleanupPolicy.DestructiveAdmissionRefusal(settings.Value, endpoint.Target.Cleanup.DoneAt, preview: false) is { } policy)
            return Hold(policy);
        if (endpoint.State == CardWorktreeCleanupEndpointState.Complete)
            return Hold("already_complete");
        // UTC scheduling fact; a fresh coordinator sends nothing before it (C1032_RecoveryCrashHandoffs).
        if (endpoint.NextAttemptAt is { } due && due > clock.GetUtcNow().UtcDateTime) return Hold("retry_not_due");
        // A replay can write retry state even when client resolution fails.
        var issued = endpoint.OperationId.HasValue;
        await using var replayClaim = issued ? await store.TryClaimSendAsync(endpoint, ct) : null;
        if (issued && replayClaim is null) return Hold("endpoint_already_claimed");
        if (endpoint.MirrorBinding is not { } row || endpoint.RunnerId is null || endpoint.RunnerStoreId is null)
            return await RefuseAsync(endpoint, "mirror_binding_required", ct);
        if (runners.GetLiveStoreId(endpoint.RunnerId)?.ToString("D") != endpoint.RunnerStoreId)
            return await RefuseAsync(endpoint, "runner_store_mismatch", ct);
        ICompletedCardWorkspaceClient? client;
        try { client = testClient ?? runners.Resolve(endpoint.RunnerId) as ICompletedCardWorkspaceClient; }
        catch (Exception ex) when (TransportLoss(ex) is { } lost) { return await RetryAsync(endpoint, lost, ct); }
        if (client is null) return await RefuseAsync(endpoint, PhoneHomeProblemTypes.UnsupportedOperation, ct);
        if (issued)
        {
            var replay = ReadCommand(endpoint);
            if (replay is null) return Hold("immutable_request_unreadable");
            if (accept is not null && await accept(ct) is { } blocked) return Hold(blocked);
            return await SendAsync(endpoint, replay, client, ct);
        }
        var task = await store.GetTaskAsync(endpoint.Target.TaskId, ct);
        if (await EligibilityAsync(task, endpoint, row, ct) is { } eligibilityReason) return await RefuseAsync(endpoint, eligibilityReason, ct);
        if (accept is not null && await accept(ct) is { } withheld) return Hold(withheld);
        var binding = Binding(row);
        CompletedCardWorkspaceInspectionResponse inspection;
        try { inspection = await client.InspectCompletedCardWorkspaceAsync(new(1, binding), ct); }
        catch (Exception ex) when (TransportLoss(ex) is { } lost) { return await RetryAsync(endpoint, lost, ct); }
        if (inspection.Reason is not null && inspection.Reason != "evidence_requires_admission")
            return await RefuseAsync(endpoint, inspection.Reason, ct);
        if (inspection.SourceFullRef != binding.SourceFullRef || !Oid(inspection.HeadSha))
            return await RefuseAsync(endpoint, "source_changed", ct);
        // Inspection supplies names, not remote report bytes. Hold recognized task
        // reports here; the recipient repeats the hold on fresh no-follow inventories.
        if (inspection.IgnoredContent.Any(e => CompletedCardWorkspaceReport.IsTaskReportPath(e.Path)))
            return await RefuseAsync(endpoint, "artifact_unpreserved", ct);
        var targetRef = WorkspaceReservationKey.NormalizeRef(task.MergeTargetRef ?? "master");
        var destination = await git.DestinationAsync(endpoint.Target.RepositoryPath, targetRef, ct);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(binding.RepositoryIdentity)));
        if (destination.Fingerprint != fingerprint) return await RefuseAsync(endpoint, "preservation_destination_mismatch", ct);
        var publication = await PublicationAsync(task, endpoint, row, inspection.HeadSha, destination.Fingerprint, ct);
        var preserved = publication?.RebasedSourceSha ?? inspection.HeadSha;
        var observed = await git.ObserveAsync(endpoint.Target.RepositoryPath, destination, preserved,
            $"refs/antiphon/land/{task.Id:N}/{Guid.NewGuid():N}/mirror-observed", ct);
        if (!observed.ContainsSource || observed.Reason is not null || !Oid(observed.Sha))
            return await RefuseAsync(endpoint, observed.Reason ?? "unlanded_work", ct);
        var roots = await store.ListArtifactRootPathsAsync(endpoint.Target.CleanupId, ct);
        var artifact = await artifacts.VerifyMirrorAsync(task, CardDoneArtifactRoots.Expand(roots), ct);
        if (!artifact.Preserved) return await RefuseAsync(endpoint, "artifact_unpreserved", ct);
        var rebased = publication?.RebasedSourceSha is { } p && p != inspection.HeadSha;
        if (rebased && (phoneHome?.Value is not { Enabled: true } auth || auth.AllowedRunnerId != binding.RunnerId
            || string.IsNullOrWhiteSpace(auth.SharedSecret))) return await RefuseAsync(endpoint, "landing_authority_unavailable", ct);
        var proof = new CompletedCardWorkspaceProof(inspection.HeadSha, binding.RepositoryIdentity, targetRef,
            observed.Sha!, rebased ? "Rebased" : "Contained", publication?.Id.ToString("D") ?? "observed:" + observed.Sha,
            preserved, rebased ? preserved : null);
        var command = new CompletedCardWorkspaceCommand(1, endpoint.Target.Cleanup.CardId, endpoint.Target.Cleanup.DoneRevisionId,
            endpoint.TargetId, endpoint.Id, Guid.NewGuid(), "CardDone", binding, proof,
            CardDoneArtifactPreservation.Digest(task.Result), artifact.Digest, CardDoneArtifactPreservation.Digest("runner-protected-minima-v1"),
            artifact.Pointers, []);
        if (rebased) command = CompletedCardWorkspaceLandingAuthority.Sign(command, publication!.Id, phoneHome!.Value.SharedSecret);
        if (BeforeIntentAsync is not null) await BeforeIntentAsync(ct);

        // Take row locks before the shared admission lock, in the same order as Create and
        // desktop cleanup. Inspection, artifact reads and outbound socket work are outside.
        using (var admissionLock = store.MeasureAdmissionLock())
        await using (var tx = await work.BeginAsync(ct, joinExisting: false))
        {
            await store.LockCardAsync(command.CardId, ct);
            var freshEndpoint = await store.LockEndpointAsync(endpoint.Id, ct);
            // Only a visit that started with an issued command may replay it.
            if (freshEndpoint.OperationId is not null || freshEndpoint.ConcurrencyToken != endpoint.ConcurrencyToken)
            {
                await store.ReloadEndpointAsync(endpoint, ct);
                return Hold("endpoint_already_claimed");
            }
            var fresh = await store.LockTaskAsync(task.Id, ct);
            try
            {
                await admissionLock.AcquireAsync(ct);
            }
            catch (WorkspaceAdmissionBusyException)
            {
                return Hold(WorkspaceAdmissionBusyException.ProblemCode);
            }
            var freshBinding = await store.GetBindingAsync(row.Id, ct);
            var reason = await EligibilityAsync(fresh, endpoint, freshBinding, ct);
            if (reason is null && (fresh.Result != task.Result || fresh.ResultFilePath != task.ResultFilePath
                || fresh.DeliverablePath != task.DeliverablePath || fresh.DeliverablePdfPath != task.DeliverablePdfPath
                || fresh.DeliverableBundleDir != task.DeliverableBundleDir)) reason = "artifact_changed";
            if (reason is null && Binding(freshBinding) != binding) reason = "stale_mirror_binding";
            if (reason is null && fresh.ConcurrencyToken != task.ConcurrencyToken) reason = "task_snapshot_changed";
            var currentPublication = await PublicationAsync(fresh, endpoint, freshBinding, inspection.HeadSha, destination.Fingerprint, ct);
            if (reason is null && JsonSerializer.Serialize(currentPublication) != JsonSerializer.Serialize(publication)) reason = "publication_identity_changed";
            if (reason is not null)
            {
                await tx.RollbackAsync(ct);
                admissionLock.Released();
                return await RefuseAsync(endpoint, reason, ct);
            }
            endpoint.OperationId = command.OperationId;
            endpoint.ImmutableRequest = JsonSerializer.SerializeToUtf8Bytes(command, PhoneHomeFraming.Json);
            endpoint.RequestDigest = CompletedCardWorkspaceContract.CanonicalDigest(Encoding.UTF8.GetString(endpoint.ImmutableRequest));
            endpoint.SourceSha = inspection.HeadSha; endpoint.ReportDigest = command.ReportDigest;
            endpoint.IntentAt = clock.GetUtcNow().UtcDateTime; endpoint.State = CardWorktreeCleanupEndpointState.IntentRecorded;
            endpoint.Reason = null; endpoint.UpdatedAt = endpoint.IntentAt.Value; endpoint.ConcurrencyToken = Guid.NewGuid();
            store.AddReservation(new WorkspaceUseReservation
            {
                Id = Guid.NewGuid(), CanonicalPath = binding.WorktreePath, SourceFullRef = binding.SourceFullRef,
                CommonDirectory = binding.CommonDirectory, TaskId = task.Id, Kind = WorkspaceReservationKind.HistoricalFence,
                Active = true, CreatedAt = endpoint.IntentAt.Value
            });
            await work.SaveAsync(ct); await tx.CommitAsync(ct);
        }
        if (AfterIntentAsync is not null) await AfterIntentAsync(ct);
        await using var claim = await store.TryClaimSendAsync(endpoint, ct);
        if (claim is null) return Hold("endpoint_already_claimed");
        return await SendAsync(endpoint, command, client, ct);
    }

    private async Task<string?> EligibilityAsync(AgentTask task, CardWorktreeCleanupEndpoint endpoint,
        TaskWorktreeMirrorBinding binding, CancellationToken ct)
    {
        var card = await store.GetCardAsync(endpoint.Target.Cleanup.CardId, ct);
        var revision = await store.LatestDoneRevisionIdAsync(card.Id, ct);
        if (card.Status != CardStatus.Done || revision != endpoint.Target.Cleanup.DoneRevisionId) return "done_generation_revoked";
        if (task.Status is not (AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled)) return "terminal_required";
        if (CardWorktreeCleanupPolicy.SettlingRefusal(task.CompletedAt, clock.GetUtcNow().UtcDateTime, settings.Value.MinSettledMinutes) is not null) return "settling";
        if (task.CardId != card.Id || task.Attempt != endpoint.Target.TaskAttempt || binding.TaskId != task.Id
            || binding.Attempt != task.Attempt || endpoint.SourceFullRef != binding.SourceFullRef
            || WorkspaceReservationKey.NormalizeRef(task.WorktreeBranch) != binding.SourceFullRef
            || !WorkspaceReservationKey.PathsEqual(task.RepoPath ?? "", endpoint.Target.RepositoryPath)
            || !WorkspaceReservationKey.PathsEqual(task.WorktreePath ?? "", endpoint.Target.WorktreePath)) return "task_snapshot_changed";
        if (task.SourceLandingOperationId is not null || task.RepairSourceTaskId is not null || task.Role == AgentTaskRole.Mutation
            || task.Workspace != WorkspaceMode.Worktree || endpoint.Target.ExclusionReason is not null) return "ordinary_owner_required";
        if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly
            && task.RemoteWorkspaceSlotId is not null && task.RemoteWorkspaceSlotReleasedAt is null) return "slot_managed";
        if (binding.BindingId == Guid.Empty || binding.PreparationId == Guid.Empty || binding.RunnerStoreId != endpoint.RunnerStoreId
            || binding.RunnerId != endpoint.RunnerId || binding.WorktreePath != endpoint.WorktreePath
            || binding.CommonDirectory != endpoint.CommonDirectory || binding.GitDirectory != endpoint.GitDirectory
            || binding.RepositoryIdentity != endpoint.RepositoryPath) return "stale_mirror_binding";
        if (await store.HasPendingLandRequestAsync(task.Id, ct)) return "recovery_debt";
        if (await store.HasActiveLandingAsync(task.Id, ct)
            && (task.ActiveLandingId is null || !await store.HasConfirmedPublicationAsync(task.ActiveLandingId.Value, ct))) return "recovery_debt";
        if (task.AgentId is not null) return "process_ownership_unknown";
        if (await admission.HasLiveTaskConsumerAsync(binding.WorktreePath, binding.SourceFullRef, task.Id, ct)
            || await admission.HasLiveSessionOwnerAsync(binding.WorktreePath, ct)) return "live_owner";
        var reservations = await store.ListActiveReservationsAsync(ct);
        if (reservations.Any(r => admission.Overlaps(r.CanonicalPath, binding.WorktreePath)
            || r.CommonDirectory == binding.CommonDirectory && WorkspaceReservationKey.NormalizeRef(r.SourceFullRef) == binding.SourceFullRef)) return "live_owner";
        return null;
    }

    private async Task<AgentTaskLanding?> PublicationAsync(AgentTask task, CardWorktreeCleanupEndpoint endpoint,
        TaskWorktreeMirrorBinding binding, string head, string fingerprint, CancellationToken ct)
    {
        if (task.Status != AgentTaskStatus.Succeeded || task.ActiveLandingId is not Guid id) return null;
        var publications = await store.ListActiveLandingsAsync(task.Id, ct);
        if (publications.Count != 1) return null;
        var op = publications[0];
        // No mapping is inferred from a caller SHA, equal path or task-branch push. An ambiguous
        // historical attempt stays unproved: publication must be at or after binding and terminal execution.
        return op.Id == id && new AgentTaskLandingState().HasPublication(op)
            && op.CreatedAt >= binding.CreatedAt && task.CompletedAt is { } completed && op.CreatedAt >= completed
            && op.SourceFullRef == binding.SourceFullRef && op.TargetFullRef == WorkspaceReservationKey.NormalizeRef(task.MergeTargetRef ?? "master")
            && op.RemoteFingerprint == fingerprint && op.OriginalSourceSha == head
            && WorkspaceReservationKey.PathsEqual(op.RepositoryPath, endpoint.Target.RepositoryPath)
            && WorkspaceReservationKey.PathsEqual(op.WorktreePath, endpoint.Target.WorktreePath)
            && op.RebasedSourceSha == op.VerifiedSourceSha && Oid(op.RebasedSourceSha)
            ? op : null;
    }

    private async Task<CompletedCardWorkspaceRemovalResponse> SendAsync(CardWorktreeCleanupEndpoint endpoint,
        CompletedCardWorkspaceCommand command, ICompletedCardWorkspaceClient client, CancellationToken ct)
    {
        if (endpoint.RunnerStoreId != command.Binding.RunnerStoreId || endpoint.RunnerId != command.Binding.RunnerId
            || runners.GetLiveStoreId(command.Binding.RunnerId)?.ToString("D") != command.Binding.RunnerStoreId) return Hold("runner_store_mismatch");
        var owner = await store.FindTaskAsync(command.Binding.TaskId, ct);
        if (owner?.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly
            && owner.RemoteWorkspaceSlotId is not null && owner.RemoteWorkspaceSlotReleasedAt is null) return Hold("slot_managed");
        CompletedCardWorkspaceRemovalResponse response;
        endpoint.Attempts++;
        // A loss before or after send keeps the persisted operation and request bytes for replay
        // (C1017_LostAckReusesOperation, C1032_RecoveryCrashHandoffs).
        try { response = await client.RemoveCompletedCardWorkspaceAsync(command, ct); }
        catch (Exception ex) when (TransportLoss(ex) is { } lost) { return await RetryAsync(endpoint, lost, ct); }
        if (!response.Complete) return await RefuseAsync(endpoint, response.Reason ?? "receipt_mismatch", ct);
        var b = command.Binding;
        var expected = new CompletedCardWorkspaceReceipt(command.SchemaVersion, command.CardId, command.DoneRevisionId,
            command.TargetId, command.EndpointId, command.OperationId, b.TaskId, b.Attempt, b.BindingId, b.PreparationId,
            b.RunnerId, b.RunnerStoreId, b.RepositoryIdentity, b.CommonDirectory, b.GitDirectory, b.WorktreePath,
            b.SourceFullRef, b.CreationBaselineSha, command.Proof.ExpectedHeadSha,
            CompletedCardWorkspaceContract.CanonicalDigest(JsonSerializer.Serialize(command.Proof, PhoneHomeFraming.Json)),
            command.ArtifactProofDigest, command.DisposalPolicyDigest, command.Disposition,
            b.WorktreePath + ".cleanup-" + command.OperationId.ToString("N"), command.OperationId.ToString("D") + ":" + endpoint.RequestDigest, true, true);
        if (response.Reason is not null || response.Receipt != expected) return await RefuseAsync(endpoint, "receipt_mismatch", ct);
        endpoint.ImportedReceipt = JsonSerializer.SerializeToUtf8Bytes(response.Receipt, PhoneHomeFraming.Json);
        endpoint.DirectoryRemoved = true; endpoint.RegistrationRemoved = true; endpoint.BranchRemoved = false;
        endpoint.State = CardWorktreeCleanupEndpointState.Complete; endpoint.Reason = null;
        endpoint.Retryable = false; endpoint.NextAttemptAt = null;
        endpoint.UpdatedAt = clock.GetUtcNow().UtcDateTime; endpoint.ConcurrencyToken = Guid.NewGuid();
        await work.SaveAsync(ct);
        return response;
    }

    private async Task<CompletedCardWorkspaceRemovalResponse> RefuseAsync(CardWorktreeCleanupEndpoint endpoint, string reason, CancellationToken ct)
    {
        endpoint.State = reason == "done_generation_revoked" && endpoint.OperationId is null
            ? CardWorktreeCleanupEndpointState.Revoked : CardWorktreeCleanupEndpointState.Refused;
        endpoint.Reason = reason; endpoint.Retryable = false; endpoint.NextAttemptAt = null;
        endpoint.UpdatedAt = clock.GetUtcNow().UtcDateTime; endpoint.ConcurrencyToken = Guid.NewGuid();
        await work.SaveAsync(ct); return Hold(reason);
    }
    // State, operation and request bytes are unchanged: only retry metadata and the reason move.
    private async Task<CompletedCardWorkspaceRemovalResponse> RetryAsync(CardWorktreeCleanupEndpoint endpoint, string reason, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        endpoint.Retryable = true; endpoint.NextAttemptAt = now + RetryDelay; endpoint.Reason = reason;
        endpoint.UpdatedAt = now; endpoint.ConcurrencyToken = Guid.NewGuid();
        await work.SaveAsync(ct); return Hold(reason);
    }
    // Only typed transport loss is retryable; any other exception propagates unchanged.
    private static string? TransportLoss(Exception ex) => ex switch
    {
        PhoneHomeTransportException transport => transport.Code,
        ServiceUnavailableException unavailable => unavailable.Code ?? PhoneHomeProblemTypes.Unavailable,
        _ => null,
    };
    private static CompletedCardWorkspaceRemovalResponse Hold(string reason) => new(false, reason, null);
    private static bool Oid(string? value) => value?.Length is 40 or 64 && value.All(char.IsAsciiHexDigit);
    private static CompletedCardWorkspaceBinding Binding(TaskWorktreeMirrorBinding b) => new(b.TaskId, b.Attempt, b.BindingId,
        b.PreparationId, b.RunnerId, b.RunnerStoreId, b.RepositoryIdentity, b.CommonDirectory, b.GitDirectory,
        b.WorktreePath, b.SourceFullRef, b.CreationBaselineSha);
    private static CompletedCardWorkspaceCommand? ReadCommand(CardWorktreeCleanupEndpoint endpoint)
    {
        try
        {
            if (endpoint.ImmutableRequest is null) return null;
            var json = Encoding.UTF8.GetString(endpoint.ImmutableRequest);
            if (!CompletedCardWorkspaceContract.Validate(json).IsValid || CompletedCardWorkspaceContract.CanonicalDigest(json) != endpoint.RequestDigest) return null;
            var command = JsonSerializer.Deserialize<CompletedCardWorkspaceCommand>(json, PhoneHomeFraming.Json);
            return command?.OperationId == endpoint.OperationId && command.EndpointId == endpoint.Id
                && command.TargetId == endpoint.TargetId ? command : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }
}
