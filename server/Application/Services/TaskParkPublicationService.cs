using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Dormant S4 source policy. Short task-before-session transactions surround external I/O.
/// Publication is evidence, not permission to release, autosave, launch a child or settle a task.
/// </summary>
public sealed class TaskParkPublicationService(AppDbContext db, LocalTaskParkPublisher local,
    ISessionRunnerDirectory runners, IWorkspaceReservationJournal reservations, TimeProvider clock,
    IOptions<BlockedTaskParkingOptions> options)
{
    // Pause only at the real receipt persistence boundary; never substitutes eligibility or I/O.
    internal Func<TaskParkPublicationEvidence, CancellationToken, Task>? BeforeReceiptSaveAsync { get; init; }
    // Test witness for a source re-read. Production leaves it null, so VerifyAsync is unchanged.
    internal Func<Guid, CancellationToken, Task>? BeforeVerifyAsync { get; init; }
    /// <summary>Read source identity from the bound runner and persist the Requested intent.
    /// No publication or release occurs here, and no database lock spans the runner read.</summary>
    public async Task<TaskParkSourceIdentityResult> CaptureSourceIdentityAsync(Guid parkId, CancellationToken ct)
    {
        if (!options.Value.Enabled || !CanOwnTransaction()) return new(TaskParkSourceIdentityOutcome.Held, "park_disabled_or_busy");
        var candidate = await LoadForPreparationAsync(parkId, ct);
        if (candidate is null) return new(TaskParkSourceIdentityOutcome.Held, "park_episode_changed");
        var (task, park, baseline) = candidate;
        async Task<TaskParkSourceIdentityResult> RefuseAsync(string reason, bool unknown = false)
        {
            await HoldAsync(park, reason, ct);
            return new(unknown ? TaskParkSourceIdentityOutcome.Unknown : TaskParkSourceIdentityOutcome.Held, reason);
        }
        if (await RefusalAsync(task, park, baseline, ct) is { } refusal) return await RefuseAsync(refusal);
        var binding = await runners.GetBindingAsync(park.SessionId!.Value, ct);
        if (BindingRefusal(task, park, binding) is { } ownerRefusal) return await RefuseAsync(ownerRefusal);
        string identity;
        string endpoint;
        if (binding is SessionRunnerBinding.Remote)
        {
            WorkspaceRepositoryIdentityResult read;
            try
            {
                if (!WorkspaceRepositoryIdentityRequest.Supported((await runners.DescribeAsync(park.RunnerId, ct))?.Capabilities))
                    return await RefuseAsync("park_identity_unsupported");
                read = await runners.Resolve(park.RunnerId).ReadWorkspaceRepositoryIdentityAsync(
                    new(park.SessionId.Value, park.RemoteWorktreePath!, park.RunnerStoreId!.Value,
                        park.AcceptedStartedAt!.Value), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or HttpRequestException
                or OperationCanceledException or NotSupportedException
                or Antiphon.Server.Application.Exceptions.ServiceUnavailableException)
            { return await RefuseAsync("park_identity_unavailable", unknown: true); }
            ct.ThrowIfCancellationRequested();
            if (read.Outcome != WorkspaceRepositoryIdentityOutcome.Read || read.Identity is not { } observed)
                return await RefuseAsync(read.Reason == "identity_unsupported" ? "park_identity_unsupported" : "park_identity_unavailable",
                    read.Outcome == WorkspaceRepositoryIdentityOutcome.Unknown);
            if (observed.RunnerStoreId != park.RunnerStoreId || observed.AcceptedStartedAt != park.AcceptedStartedAt)
                return await RefuseAsync("park_runner_changed");
            if (!IsDigest(observed.RepositoryIdentity) || !IsDigest(observed.EndpointFingerprint)
                || !Antiphon.Server.Domain.GitObjectId.IsFull(observed.HeadSha) || observed.FullRef != park.FullRef)
                return await RefuseAsync("park_identity_unavailable", unknown: true);
            if (await local.AdmitRunnerEndpointAsync(baseline, observed.EndpointRepository, ct) is { } endpointRefusal)
                return await RefuseAsync(endpointRefusal, endpointRefusal == "park_inspection_unavailable");
            identity = observed.RepositoryIdentity;
            endpoint = observed.EndpointFingerprint;
        }
        else
        {
            identity = LocalTaskParkPublisher.Identity(baseline.CanonicalCommonDirectory);
            if (string.IsNullOrWhiteSpace(baseline.Remote.EndpointFingerprint) && task.Workspace != WorkspaceMode.ReadOnly)
                return await RefuseAsync("park_endpoint_unknown");
            endpoint = baseline.Remote.EndpointFingerprint ?? "no_remote_required";
        }
        // A reconnect or reassignment during read/admission cannot stamp the old response.
        if (await runners.GetBindingAsync(park.SessionId.Value, ct) != binding)
            return await RefuseAsync("park_runner_changed");
        if (park.RepositoryIdentity is not null && (park.RepositoryIdentity != identity || park.EndpointFingerprint != endpoint))
            return await RefuseAsync("park_source_intent_changed");
        var failed = await PersistIntentAsync(candidate, identity, endpoint, ct);
        return failed is null ? new(TaskParkSourceIdentityOutcome.Captured, "park_source_identity_captured")
            : new(TaskParkSourceIdentityOutcome.Held, failed);
    }

    public async Task<TaskParkPublicationResult> PrepareAsync(Guid parkId, CancellationToken ct)
    {
        if (!options.Value.Enabled || !CanOwnTransaction()) return Held("park_disabled_or_busy");
        var candidate = await LoadForPreparationAsync(parkId, ct);
        if (candidate is null) return Held("park_episode_changed");
        if (candidate.Park.RepositoryIdentity is null || candidate.Park.EndpointFingerprint is null)
        {
            var capture = await CaptureSourceIdentityAsync(parkId, ct);
            if (!capture.Captured) return new(capture.Outcome == TaskParkSourceIdentityOutcome.Unknown
                ? TaskParkPublicationOutcome.Unknown : TaskParkPublicationOutcome.Held, capture.Reason);
            candidate = await LoadForPreparationAsync(parkId, ct);
            if (candidate is null) return Held("park_episode_changed");
        }
        var (task, park, baseline) = candidate;
        if (await RefusalAsync(task, park, baseline, ct) is { } refusal) return await HoldAsync(park, refusal, ct);
        var binding = await runners.GetBindingAsync(park.SessionId!.Value, ct);
        var remote = binding is SessionRunnerBinding.Remote;
        if (BindingRefusal(task, park, binding) is { } ownerRefusal) return await HoldAsync(park, ownerRefusal, ct);
        var identity = remote ? park.RepositoryIdentity : LocalTaskParkPublisher.Identity(baseline.CanonicalCommonDirectory);
        if (string.IsNullOrWhiteSpace(identity)) return await HoldAsync(park, "park_repository_unknown", ct);
        var endpoint = remote ? park.EndpointFingerprint : baseline.Remote.EndpointFingerprint;
        if (string.IsNullOrWhiteSpace(endpoint) && task.Workspace != WorkspaceMode.ReadOnly)
            return await HoldAsync(park, "park_endpoint_unknown", ct);
        endpoint ??= "no_remote_required";
        if (park.RepositoryIdentity is not null && (park.RepositoryIdentity != identity || park.EndpointFingerprint != endpoint))
            return await HoldAsync(park, "park_source_intent_changed", ct);

        if (await PersistIntentAsync(candidate, identity, endpoint, ct) is { } failed) return Held(failed);
        park.RepositoryIdentity = identity;
        park.EndpointFingerprint = endpoint;
        park.Revision++;
        // The row is Requested with no backoff. A later hold must see that, or a Held
        // episode stamps a row that is no longer Held and stays Requested with no due time.
        park.State = AgentTaskParkState.Requested;
        park.ReasonCode = "park_publication_requested";
        park.HeldFromState = null;
        park.NextAttemptAt = null;
        var request = Request(park, remote);
        var key = WorkspaceReservationKey.For(park.WorktreePath, park.FullRef, baseline.CanonicalRepository);
        var admitted = await reservations.TryAdmitConsumerAsync(new(key, WorkspaceReservationKind.Launch,
            park.TaskId, park.SessionId), ct);
        if (!admitted.Accepted || admitted.Snapshot is null) return await HoldAsync(park, "park_workspace_reserved", ct);
        try
        {
            if (await RefusalAsync(task, park, baseline, ct) is { } finalRefusal)
                return await HoldAsync(park, finalRefusal, ct);
            var result = await InspectAsync(task, park, baseline, request, remote, null, ct);
            if (result.Evidence is null) return await HoldAsync(park, result.Reason, ct, result.Outcome);
            if (BeforeReceiptSaveAsync is not null) await BeforeReceiptSaveAsync(result.Evidence, ct);
            return await AcceptAsync(parkId, result.Evidence, ct)
                ? result : Held("park_receipt_changed");
        }
        finally
        {
            await reservations.ReleaseConsumerAsync(admitted.Snapshot.Id, admitted.Snapshot.Generation, CancellationToken.None);
        }
    }

    /// <summary>Fresh, read-only source verification of a durable receipt, for the future coordinator.</summary>
    public async Task<TaskParkPublicationResult> VerifyAsync(Guid parkId, CancellationToken ct)
    {
        if (BeforeVerifyAsync is not null) await BeforeVerifyAsync(parkId, ct);
        if (!CanOwnTransaction()) return Held("park_busy");
        var evidence = await ReadEvidenceAsync(parkId, ct);
        if (evidence is null) return Held("park_receipt_missing");
        return await AcceptAsync(parkId, evidence, ct)
            ? new(evidence.Outcome, evidence.Outcome == TaskParkPublicationOutcome.Published
                ? "park_published" : "park_no_source_changes", evidence) : Held("park_receipt_changed");
    }

    // Database-only binding check for the short reservation/send transaction. The caller
    // separately performs VerifyAsync before opening it; the runner rechecks at signal.
    internal async Task<TaskParkPublicationEvidence?> ReadEvidenceAsync(Guid parkId, CancellationToken ct)
        => (await ReadEvidenceOrRefusalAsync(parkId, ct)).Evidence;

    /// <summary>
    /// Same proof as <see cref="ReadEvidenceAsync"/>. A missing proof carries the refusal
    /// string instead of a bare null, so claim recovery can pace a transient refusal.
    /// </summary>
    internal async Task<TaskParkEvidenceRead> ReadEvidenceOrRefusalAsync(Guid parkId, CancellationToken ct)
    {
        var c = await LoadAsync(parkId, ct);
        if (c is null) return await RefuseUnloadedAsync(parkId, ct);
        if (c.Park.PublicationReceiptId is null) return TaskParkEvidenceRead.Refused("park_receipt_missing");
        if (await RefusalAsync(c.Task, c.Park, c.Baseline, ct) is { } refusal) return TaskParkEvidenceRead.Refused(refusal);
        if (c.Park.State is not (AgentTaskParkState.Published or AgentTaskParkState.ReleasePending or AgentTaskParkState.Parked))
            return TaskParkEvidenceRead.Refused("park_state_changed");
        var remote = !string.IsNullOrEmpty(c.Park.RemoteWorktreePath);
        var kind = c.Park.VerifiedRemoteSha is null ? TaskParkPublicationOutcome.NoSourceChanges : TaskParkPublicationOutcome.Published;
        var evidence = new TaskParkPublicationEvidence(c.Park.PublicationReceiptId.Value, Request(c.Park, remote),
            c.Park.SourceSha!, c.Park.VerifiedRemoteSha, true, true, kind);
        return Digest(evidence) == c.Park.PublicationReceiptDigest
            ? TaskParkEvidenceRead.Accepted(evidence) : TaskParkEvidenceRead.Refused("park_receipt_digest_mismatch");
    }

    // LoadAsync collapses a missing task, a changed episode and every other unloadable
    // coordinate into one null. Claim recovery needs the first two named separately.
    private async Task<TaskParkEvidenceRead> RefuseUnloadedAsync(Guid parkId, CancellationToken ct)
    {
        var park = await db.AgentTaskParks.AsNoTracking().SingleOrDefaultAsync(p => p.Id == parkId, ct);
        if (park is null) return TaskParkEvidenceRead.Refused("park_episode_changed");
        var task = await db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == park.TaskId, ct);
        if (task is null) return TaskParkEvidenceRead.Refused("park_task_missing");
        return TaskParkEvidenceRead.Refused(SameEpisode(task, park) ? "park_sync_episode_changed" : "park_episode_changed");
    }

    /// <summary>Never trusts a receipt against itself: compare persisted intent, verify real source,
    /// then compare the episode again under task/session locks. Tests exercise this actual CAS.</summary>
    internal async Task<bool> AcceptAsync(Guid parkId, TaskParkPublicationEvidence evidence, CancellationToken ct)
    {
        if (!CanOwnTransaction()) return false;
        var c = await LoadAsync(parkId, ct);
        if (c is null || c.Park.RepositoryIdentity is null || c.Park.EndpointFingerprint is null
            || await RefusalAsync(c.Task, c.Park, c.Baseline, ct) is not null) return false;
        var binding = await runners.GetBindingAsync(c.Park.SessionId!.Value, ct);
        if (binding is SessionRunnerBinding.Missing) return false;
        var remote = binding is SessionRunnerBinding.Remote;
        if (evidence.Request != Request(c.Park, remote) || !evidence.Clean || !evidence.DescendsFromBaseline
            || evidence.ReceiptId == Guid.Empty || evidence.Outcome is not (TaskParkPublicationOutcome.Published or TaskParkPublicationOutcome.NoSourceChanges)
            || c.Park.PublicationReceiptId is not null && Digest(evidence) != c.Park.PublicationReceiptDigest) return false;
        var fresh = await InspectAsync(c.Task, c.Park, c.Baseline, evidence.Request, remote, evidence, ct);
        if (fresh.Evidence != evidence) return false;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var current = await LockAndLoadAsync(parkId, ct);
        if (current is null || current.Park.Revision != c.Park.Revision || !SameEpisode(current.Task, current.Park)
            || Request(current.Park, remote) != evidence.Request
            || current.Task.ProgressBaselineJson != c.Task.ProgressBaselineJson
            || current.Task.CommitOnSettle != c.Task.CommitOnSettle || current.Task.SourceLandingOperationId is not null
            || await RefusalAsync(current.Task, current.Park, current.Baseline, ct) is not null) return false;
        if (current.Park.PublicationReceiptId is not null)
            return current.Park.PublicationReceiptDigest == Digest(evidence);
        if (current.Park.State != AgentTaskParkState.Requested) return false;
        var now = clock.GetUtcNow().UtcDateTime;
        // Published remote proof is desktop sync debt. NoSourceChanges has a null remote
        // SHA: the desktop baseline is already the source, so there is nothing to fast-forward.
        var syncRequired = remote && evidence.Outcome != TaskParkPublicationOutcome.NoSourceChanges;
        var changed = await db.AgentTaskParks.Where(p => p.Id == parkId && p.Revision == c.Park.Revision
                && p.State == AgentTaskParkState.Requested && p.PublicationReceiptId == null)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.PublicationReceiptId, evidence.ReceiptId)
                .SetProperty(p => p.PublicationReceiptDigest, Digest(evidence))
                .SetProperty(p => p.SourceSha, evidence.SourceSha).SetProperty(p => p.VerifiedRemoteSha, evidence.RemoteSha)
                .SetProperty(p => p.SyncState, syncRequired ? AgentTaskParkSyncState.Pending : AgentTaskParkSyncState.NotRequired)
                .SetProperty(p => p.SyncSourceSha, syncRequired ? evidence.SourceSha : null)
                .SetProperty(p => p.SyncReasonCode, syncRequired ? "park_sync_pending" : null)
                .SetProperty(p => p.SyncNextAttemptAt, syncRequired ? now : (DateTime?)null)
                .SetProperty(p => p.State, AgentTaskParkState.Published).SetProperty(p => p.ReasonCode, fresh.Reason)
                .SetProperty(p => p.PublishedAt, now).SetProperty(p => p.UpdatedAt, now)
                .SetProperty(p => p.Revision, p => p.Revision + 1), ct);
        await tx.CommitAsync(ct);
        return changed == 1;
    }

    private async Task<TaskParkPublicationResult> InspectAsync(AgentTask task, AgentTaskPark park,
        ProgressSourceBaseline baseline, WorkspaceParkRequest request, bool remote,
        TaskParkPublicationEvidence? previous, CancellationToken ct)
    {
        if (!remote) return await local.InspectAsync(request, task.Workspace, baseline.CanonicalRepository, previous, ct);
        var owner = await runners.GetBindingAsync(park.SessionId!.Value, ct);
        if (owner is not SessionRunnerBinding.Remote r || r.Owner.RunnerId != park.RunnerId
            || r.Owner.RunnerStoreId != park.RunnerStoreId || r.Owner.RunnerCwd != park.RemoteWorktreePath
            || !WorkspaceParkCommand.Supported((await runners.DescribeAsync(park.RunnerId, ct))?.Capabilities))
            return Held("park_runner_changed");
        WorkspaceParkResult result;
        try
        {
            result = await runners.Resolve(park.RunnerId).ParkWorkspaceAsync(previous is null
                ? new(park.SessionId.Value, Prepare: request) : new(park.SessionId.Value, Verify: previous.ToRunnerReceipt()), ct);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException
            or Antiphon.Server.Application.Exceptions.ServiceUnavailableException)
        { return new(TaskParkPublicationOutcome.Unknown, "park_inspection_unavailable"); }
        if (result.Outcome == WorkspaceParkOutcome.Published && result.Receipt is { HasConsistentSourceMode: true } receipt
            && receipt.SourceMode is WorkspaceParkSourceMode.Published or WorkspaceParkSourceMode.NoSourceChanges)
        {
            var mapped = TaskParkPublicationEvidence.From(receipt);
            return new(mapped.Outcome, mapped.Outcome == TaskParkPublicationOutcome.Published
                ? "park_published" : "park_no_source_changes", mapped);
        }
        return new(result.Outcome == WorkspaceParkOutcome.Unknown ? TaskParkPublicationOutcome.Unknown : TaskParkPublicationOutcome.Held,
            "park_runner_refused");
    }

    private async Task<string?> RefusalAsync(AgentTask task, AgentTaskPark park, ProgressSourceBaseline baseline, CancellationToken ct)
    {
        if (!SameEpisode(task, park)) return "park_episode_changed";
        if (task.Result is not null && task.ReplyTo == AgentTaskReplyTo.Session && task.ParentSessionId is not null
            && !await db.AgentTaskLandNotifications.AnyAsync(n => n.TaskId == task.Id
                && n.SourceEventId == park.BlockEventId && n.Kind == LandNotificationKind.TaskCompletion
                && n.ParentSessionId == task.ParentSessionId && n.ContentDigest == DelegationNoteDigest.Compute(task.Result), ct))
            return "park_handoff_missing";
        if (task.SourceLandingOperationId is not null || task.Role == AgentTaskRole.Mutation) return "park_source_landing";
        if (task.CommitOnSettle == CommitOnSettlePolicy.Never) return "park_no_commit";
        if (await CommitRecoveryObligations.LoadUnresolvedAsync(db, task.Id, ct) is { Count: > 0 }) return "park_commit_recovery";
        if (string.IsNullOrWhiteSpace(baseline.CanonicalRepository) || string.IsNullOrWhiteSpace(baseline.CanonicalCommonDirectory)
            || !Antiphon.Server.Domain.GitObjectId.IsFull(park.BaselineSha)
            || park.FullRef?.StartsWith("refs/heads/", StringComparison.Ordinal) != true
            || baseline.OwnerTaskId != task.Id || baseline.FullRef != park.FullRef || baseline.LocalSha != park.BaselineSha
            || (task.DesktopWorkspaceKind == DesktopWorkspaceKind.Checkout
                ? !WorkspaceReservationKey.PathsEqual(baseline.RegisteredCheckout ?? "", park.WorktreePath ?? "")
                : baseline.RegisteredCheckout is not null || baseline.DesktopWorkspaceKind != DesktopWorkspaceKind.RefOnly
                    || baseline.TaskRefWorkspaceBindingId != task.TaskRefWorkspaceBindingId))
            return "park_ownership_unknown";
        var key = WorkspaceReservationKey.For(park.WorktreePath, park.FullRef, baseline.CanonicalRepository);
        if ((await reservations.ReadActiveAsync(key, ct)).Any(r => r.Kind != WorkspaceReservationKind.Launch
            || r.TaskId != task.Id || r.SessionId != park.SessionId)) return "park_other_writer";
        var others = await db.AgentTasks.AsNoTracking().Where(t => t.Id != task.Id
            && t.Status != AgentTaskStatus.Succeeded && t.Status != AgentTaskStatus.Failed && t.Status != AgentTaskStatus.Canceled)
            .ToListAsync(ct);
        if (others.Any(t => t.AgentSessionId == park.SessionId || WorkspaceReservationKey.PathsEqual(
            t.WorktreePath ?? t.WorkingDirectory ?? t.RepoPath ?? "", park.WorktreePath ?? ""))) return "park_other_writer";
        var sessions = await db.AgentSessions.AsNoTracking().Where(s => s.Id != park.SessionId
            && s.Status != SessionStatus.Stopped && s.Status != SessionStatus.Failed).ToListAsync(ct);
        if (sessions.Any(s => WorkspaceReservationKey.PathsEqual(s.Cwd, park.WorktreePath ?? "")
            || park.RemoteWorktreePath is not null && s.RunnerId == park.RunnerId
                && s.RunnerCwd == park.RemoteWorktreePath)) return "park_other_writer";
        return null;
    }

    private sealed record Candidate(AgentTask Task, AgentTaskPark Park, ProgressSourceBaseline Baseline);

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static string? BindingRefusal(AgentTask task, AgentTaskPark park, SessionRunnerBinding binding) => binding switch
    {
        SessionRunnerBinding.Missing => "park_runner_unknown",
        SessionRunnerBinding.Remote r when task.Workspace == WorkspaceMode.Worktree
            && r.Owner.RunnerId == park.RunnerId && r.Owner.RunnerStoreId == park.RunnerStoreId
            && r.Owner.RunnerCwd == park.RemoteWorktreePath => null,
        SessionRunnerBinding.Local when string.IsNullOrEmpty(park.RemoteWorktreePath) => null,
        _ => "park_runner_changed"
    };

    // This durable intent precedes the first Git/wire mutation, and survives lost ACKs.
    private async Task<string?> PersistIntentAsync(Candidate candidate, string identity, string endpoint, CancellationToken ct)
    {
        var (task, park, _) = candidate;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var current = await LockAndLoadAsync(park.Id, ct);
        if (current is null || current.Park.Revision != park.Revision || !SameEpisode(current.Task, current.Park))
            return "park_episode_changed";
        if (current.Task.ProgressBaselineJson != task.ProgressBaselineJson
            || await RefusalAsync(current.Task, current.Park, current.Baseline, ct) is not null)
            return "park_policy_changed";
        if (current.Park.State == AgentTaskParkState.Published) return "park_already_published";
        if (current.Park.State is not (AgentTaskParkState.Requested or AgentTaskParkState.Held)
            || current.Park.PublicationReceiptId is not null) return "park_state_changed";
        if (current.Park.RepositoryIdentity is not null
            && (current.Park.RepositoryIdentity != identity || current.Park.EndpointFingerprint != endpoint))
            return "park_source_intent_changed";
        var now = clock.GetUtcNow().UtcDateTime;
        var changed = await db.AgentTaskParks.Where(p => p.Id == park.Id && p.Revision == park.Revision)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.RepositoryIdentity, identity)
                .SetProperty(p => p.EndpointFingerprint, endpoint)
                .SetProperty(p => p.State, AgentTaskParkState.Requested)
                .SetProperty(p => p.HeldFromState, (AgentTaskParkState?)null)
                .SetProperty(p => p.ReasonCode, "park_publication_requested")
                .SetProperty(p => p.NextAttemptAt, (DateTime?)null)
                .SetProperty(p => p.UpdatedAt, now)
                .SetProperty(p => p.Revision, p => p.Revision + 1), ct);
        if (changed != 1) return "park_episode_changed";
        await tx.CommitAsync(ct);
        return null;
    }

    // Read-only: proof verification, receipt reads and locked CAS reloads never write here.
    private async Task<Candidate?> LoadAsync(Guid id, CancellationToken ct) =>
        await LoadAsync(await db.AgentTaskParks.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct), ct);

    // CARD-1143: preparation only. The park snapshot already read is retained, so an
    // unloadable episode on a due Held row records park_episode_changed with the ordinary
    // Held backoff and no further SELECT. Nothing is released, retired or reclassified.
    private async Task<Candidate?> LoadForPreparationAsync(Guid id, CancellationToken ct)
    {
        var park = await db.AgentTaskParks.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct);
        var candidate = await LoadAsync(park, ct);
        if (candidate is null && park is { State: AgentTaskParkState.Held })
            await new BlockedTaskParkingService(db, clock, options)
                .StampUnloadedHeldAttemptAsync(park.Id, park.Revision, park.NextAttemptAt, ct);
        return candidate;
    }

    private async Task<Candidate?> LoadAsync(AgentTaskPark? park, CancellationToken ct)
    {
        if (park is null || park.AgentId is null || park.SessionId is null || park.RunnerStoreId is null
            || park.AcceptedStartedAt is null || park.RunnerId is null || park.ReportDigest is null) return null;
        var task = await db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == park.TaskId, ct);
        var baseline = TaskProgressJson.TryReadBaseline(task?.ProgressBaselineJson);
        if (task is null || baseline is null
            || (task.DesktopWorkspaceKind == DesktopWorkspaceKind.Checkout ? baseline.SchemaVersion != 1 : baseline.SchemaVersion != 2)
            || !await SettlementSyncWorkspaceSnapshot.MatchesParkAsync(new TaskWorkspaceContextResolver(db), task, park, resumed: false, ct)) return null;
        var session = await db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == park.SessionId, ct);
        var block = await db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == park.TaskId && e.Type == AgentTaskEventType.Blocked)
            .OrderByDescending(e => e.At).ThenByDescending(e => e.Id).Select(e => e.Id).FirstOrDefaultAsync(ct);
        return session is not null && session.RunnerId == park.RunnerId && session.RunnerStoreId == park.RunnerStoreId
            && session.StartedAt == park.AcceptedStartedAt
            && (park.RemoteWorktreePath is null || session.RunnerCwd == park.RemoteWorktreePath)
            && block == park.BlockEventId && SameEpisode(task, park)
            && await BlockedTaskParkingService.HandoffDigestAsync(db, task, park.TranscriptSequence, ct) == park.ReportDigest
            ? new(task, park, baseline.Primary) : null;
    }

    private async Task<Candidate?> LockAndLoadAsync(Guid id, CancellationToken ct)
    {
        var park = await db.AgentTaskParks.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct);
        if (park is null) return null;
        await db.Database.ExecuteSqlInterpolatedAsync($"""SELECT "Id" FROM "AgentTasks" WHERE "Id" = {park.TaskId} FOR UPDATE""", ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""SELECT "Id" FROM "AgentSessions" WHERE "Id" = {park.SessionId} FOR UPDATE""", ct);
        return await LoadAsync(id, ct);
    }

    private async Task<TaskParkPublicationResult> HoldAsync(AgentTaskPark park, string reason, CancellationToken ct,
        TaskParkPublicationOutcome outcome = TaskParkPublicationOutcome.Held)
    {
        var backoff = BlockedTaskParkingService.HeldBackoff(options.Value, clock, reason);
        var parks = new BlockedTaskParkingService(db, clock, options);
        if (park.State == AgentTaskParkState.Held)
            await parks.StampHeldAttemptAsync(park.Id, park.Revision, backoff, reason, ct);
        else
            await parks.PersistStateAsync(park.Id, park.Revision, park.State, AgentTaskParkState.Held, reason, ct, backoff);
        return new(outcome, reason);
    }

    private static bool SameEpisode(AgentTask t, AgentTaskPark p) => t.Status == AgentTaskStatus.Blocked
        && t.Attempt == p.Attempt && t.ConcurrencyToken == p.TaskConcurrencyToken && t.AgentId == p.AgentId
        && t.AgentSessionId == p.SessionId && t.RunnerId == p.RunnerId && t.Workspace == p.Workspace
        && t.WorktreeId == p.WorktreeId && (t.WorktreePath ?? t.WorkingDirectory ?? t.RepoPath) == p.WorktreePath
        && t.RemoteWorktreePath == p.RemoteWorktreePath && t.ResultFilePath == p.ReportReference
        && (t.WorktreeBranch is null || "refs/heads/" + t.WorktreeBranch == p.FullRef)
        && (t.WorktreeBaseSha is null || t.WorktreeBaseSha == p.BaselineSha);
    private static WorkspaceParkRequest Request(AgentTaskPark p, bool remote) => new(
        (remote ? p.RemoteWorktreePath : p.WorktreePath)!, new(p.Id, p.Id, p.TaskId, p.Attempt, p.BlockEventId,
            p.AgentId!.Value, p.RunnerId!, p.RunnerStoreId!.Value, p.SessionId!.Value, p.AcceptedStartedAt!.Value,
            p.TaskConcurrencyToken, p.ReportDigest!, p.RepositoryIdentity!, p.EndpointFingerprint!, p.FullRef!, p.BaselineSha!));
    private static string Digest(TaskParkPublicationEvidence evidence) => BlockedTaskParkingService.Digest(JsonSerializer.Serialize(evidence))!;
    private bool CanOwnTransaction() => db.Database.CurrentTransaction is null
        && System.Transactions.Transaction.Current is null && !db.ChangeTracker.HasChanges();
    private static TaskParkPublicationResult Held(string reason) => new(TaskParkPublicationOutcome.Held, reason);
}

/// <summary>Digest-bound park proof, or the refusal that withheld it.</summary>
internal readonly record struct TaskParkEvidenceRead(TaskParkPublicationEvidence? Evidence, string? Refusal)
{
    public static TaskParkEvidenceRead Accepted(TaskParkPublicationEvidence evidence) => new(evidence, null);
    public static TaskParkEvidenceRead Refused(string reason) => new(null, reason);
}
