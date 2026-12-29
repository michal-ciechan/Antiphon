using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class TerminalRunnerSeatReleaseStore(AppDbContext db) : ITerminalRunnerSeatReleaseStore
{
    public Task<AgentTask?> FindTaskAsync(Guid? id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);

    public Task<AgentTask> ReadTaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == id, ct);

    public Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, ct);

    public Task<AgentTaskPark> ReadParkAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskParks.AsNoTracking().SingleAsync(p => p.Id == id, ct);

    public Task<AgentTaskPark?> FindParkAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskParks.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct);

    public Task<int> CountBlockedAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .CountAsync(t => t.Status == AgentTaskStatus.Blocked, ct);

    public Task<AgentTask?> FindLatestTaskAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.AgentSessionId == sessionId)
            .OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.Attempt).FirstOrDefaultAsync(ct);

    public Task<RunnerSeatRelease> ReadReleaseAsync(Guid releaseId, CancellationToken ct) =>
        db.RunnerSeatReleases.AsNoTracking().SingleAsync(r => r.Id == releaseId, ct);

    public Task<RunnerSeatRelease?> FindReleaseAsync(Guid releaseId, CancellationToken ct) =>
        db.RunnerSeatReleases.AsNoTracking().SingleOrDefaultAsync(r => r.Id == releaseId, ct);

    public Task<RunnerSeatRelease> ReadGenerationAsync(string runnerId, Guid storeId, Guid sessionId, DateTime startedAt, CancellationToken ct) =>
        db.RunnerSeatReleases.AsNoTracking().SingleAsync(r => r.RunnerId == runnerId
            && r.RunnerStoreId == storeId && r.SessionId == sessionId
            && r.AcceptedStartedAt == startedAt, ct);

    public Task<RunnerSeatRelease?> FindGenerationAsync(string runnerId, Guid storeId, Guid sessionId, DateTime startedAt, CancellationToken ct) =>
        db.RunnerSeatReleases.AsNoTracking().SingleOrDefaultAsync(r => r.RunnerId == runnerId
            && r.RunnerStoreId == storeId && r.SessionId == sessionId
            && r.AcceptedStartedAt == startedAt, ct);

    public Task<int> InsertRowlessAsync(Guid id, string runnerId, Guid sessionId, TerminalSeatObservationRequest request, DateTime now, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "RunnerSeatReleases" ("Id", "RunnerId", "RunnerStoreId", "SessionId",
                "AcceptedStartedAt", "State", "Revision", "ReasonCode", "CreatedAt", "UpdatedAt")
            VALUES ({id}, {runnerId}, {request.ExpectedRunnerStoreId}, {sessionId},
                {request.ExpectedAcceptedStartedAt}, {0}, {0L}, {"Observing"}, {now}, {now})
            ON CONFLICT ("RunnerId", "RunnerStoreId", "SessionId", "AcceptedStartedAt") DO NOTHING
            """, ct);

    public Task<int> InsertAttemptAsync(Guid id, string runnerId, Guid sessionId, TerminalSeatObservationRequest observation, AgentTask task, Guid? settlementEventId, DateTime now, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "RunnerSeatReleases" ("Id", "RunnerId", "RunnerStoreId", "SessionId",
                    "AcceptedStartedAt", "TaskId", "Attempt", "AgentId", "SettlementRevision", "SettledAt",
                    "SettlementEventId", "State", "Revision", "ReasonCode", "CreatedAt", "UpdatedAt")
                VALUES ({id}, {runnerId}, {observation.ExpectedRunnerStoreId}, {sessionId},
                    {observation.ExpectedAcceptedStartedAt}, {task.Id}, {task.Attempt}, {task.AgentId},
                    {task.ConcurrencyToken}, {task.CompletedAt}, {settlementEventId}, {0}, {0L}, {"Observing"}, {now}, {now})
                ON CONFLICT ("RunnerId", "RunnerStoreId", "SessionId", "AcceptedStartedAt") DO NOTHING
                """, ct);

    public async Task<bool> HasRowlessOwnerAsync(Guid sessionId, CancellationToken ct) =>
        await db.AgentSessions.AnyAsync(s => s.Id == sessionId, ct)
            || await db.Agents.AnyAsync(a => a.PersistentSessionId == sessionId.ToString("D"), ct)
            || await db.AgentTasks.AnyAsync(t => t.AgentSessionId == sessionId, ct);

    public Task<List<Guid>> ListAttentionIdsAsync(DateTime since, CancellationToken ct) =>
        db.RunnerSeatReleases.AsNoTracking()
            .Where(r => r.State != RunnerSeatReleaseState.Confirmed || r.ConfirmedAt == null || r.ConfirmedAt >= since)
            .OrderBy(r => r.Id).Select(r => r.Id).ToListAsync(ct);

    public Task<DateTime?> LatestBlockedAtAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Blocked)
            .MaxAsync(e => (DateTime?)e.At, ct);

    public Task<Guid?> SettlementEventAsync(AgentTask task, CancellationToken ct) =>
        task.Status == AgentTaskStatus.Blocked
        ? db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Blocked)
            .OrderByDescending(e => e.At).ThenByDescending(e => e.Id).Select(e => (Guid?)e.Id).FirstOrDefaultAsync(ct)
        : db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == task.Id && e.At == task.CompletedAt
            && (e.Type == AgentTaskEventType.Completed || e.Type == AgentTaskEventType.Failed
                || e.Type == AgentTaskEventType.Canceled || e.Type == AgentTaskEventType.Blocked))
            .OrderBy(e => e.Id).Select(e => (Guid?)e.Id).FirstOrDefaultAsync(ct);

    public Task<bool> HasPendingDeliveryAsync(Guid sessionId, CancellationToken ct) =>
        HasPendingDeliveryAsync(sessionId, null, ct);

    internal async Task<bool> HasPendingDeliveryAsync(Guid sessionId, Guid? exceptBrief, CancellationToken ct) =>
        await db.SessionQueuedMessages.AnyAsync(m => m.AgentSessionId == sessionId
            && (exceptBrief == null || m.ExecutionTaskId != exceptBrief || m.Origin != QueuedMessageOrigin.Delegation
                || m.SourceTaskId != null || m.SourceLandNotificationId != null || m.ConversationKey != null)
            && (m.Status == QueuedMessageStatus.Pending
                || ((m.Status == QueuedMessageStatus.Sent || m.DeliveryAttempts > 0)
                    && m.DeliveryVerdict != DeliveryVerdict.Delivered && m.DeliveryVerdict != DeliveryVerdict.LateConfirmed
                    && !db.AgentTaskLandNotifications.Any(n => n.Id == m.SourceLandNotificationId
                        && n.State == LandNotificationState.LegacyUnverified))), ct)
        || await db.AgentTaskLandNotifications.AnyAsync(n => n.ParentSessionId == sessionId
            && n.ConfirmedAt == null && n.State != LandNotificationState.NotRequired
            && n.State != LandNotificationState.Canceled && n.State != LandNotificationState.Confirmed
            && n.State != LandNotificationState.LegacyUnverified, ct)
        || await db.AgentTaskDispatchWarningIntents.AnyAsync(n => n.ParentSessionId == sessionId
            && n.MaterializedAt == null && n.InitialState != LandNotificationState.NotRequired, ct)
        || await db.AgentTasks.AnyAsync(t => t.AgentSessionId == sessionId && t.ReleasedSeatAnswerId != null
            && t.ReleasedSeatAnswerTargetAttempt == t.Attempt, ct);

    public Task<AgentTaskPark?> FindCurrentParkAsync(AgentTask task, Guid? blockId, CancellationToken ct) =>
        db.AgentTaskParks.AsNoTracking().SingleOrDefaultAsync(p => p.TaskId == task.Id
            && p.Attempt == task.Attempt && p.BlockEventId == blockId && p.TaskConcurrencyToken == task.ConcurrencyToken, ct);

    public Task<List<AgentTask>> ReadOtherOwnersAsync(AgentTask task, Guid sessionId, Guid[] agentIds, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id != task.Id
                && (t.AgentSessionId == sessionId
                    || (t.AgentId != null && (t.AgentId == task.AgentId || agentIds.Contains(t.AgentId.Value)))))
                .ToListAsync(ct);

    public Task<List<Agent>> ReadAgentsAsync(Guid? agentId, string sessionKey, CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(a => a.Id == agentId
            || a.PersistentSessionId == sessionKey).ToListAsync(ct);

    public Task<List<Agent>> ReadAgentsAsync(Guid? agentId, Guid? standingAgentId, string sessionKey, CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(a => a.Id == agentId
                || a.Id == standingAgentId || a.PersistentSessionId == sessionKey).ToListAsync(ct);

    public Task<int> ReserveRowlessAsync(RunnerSeatRelease release, TerminalSeatObservation observed, DateTime now, CancellationToken ct) =>
        db.RunnerSeatReleases.Where(r => r.Id == release.Id && r.Revision == release.Revision
                    && r.State == RunnerSeatReleaseState.Observing && r.ActionId == null)
                    .ExecuteUpdateAsync(u => u.SetProperty(r => r.State, RunnerSeatReleaseState.Reserved)
                        .SetProperty(r => r.Revision, r => r.Revision + 1).SetProperty(r => r.ActionId, Guid.NewGuid())
                        .SetProperty(r => r.ReasonCode, "Reserved:Rowless")
                        .SetProperty(r => r.ObservationToken, observed.Token)
                        .SetProperty(r => r.BindingIdentity, observed.Transcript.BindingIdentity)
                        .SetProperty(r => r.FileRevision, observed.Transcript.FileRevision)
                        .SetProperty(r => r.TranscriptRevision, observed.Transcript.TranscriptRevision)
                        .SetProperty(r => r.FirstStableObservedAt, now).SetProperty(r => r.LastObservedAt, now)
                        .SetProperty(r => r.UpdatedAt, now), ct);

    public Task<int> MarkSendIntentAsync(RunnerSeatRelease release, DateTime updatedAt, CancellationToken ct) =>
        db.RunnerSeatReleases.Where(r => r.Id == release.Id
                    && r.Revision == release.Revision && r.State == RunnerSeatReleaseState.Reserved
                    && r.ActionId == release.ActionId)
                    .ExecuteUpdateAsync(u => u.SetProperty(r => r.State, RunnerSeatReleaseState.Unresolved)
                        .SetProperty(r => r.Revision, r => r.Revision + 1)
                        .SetProperty(r => r.OutcomeCode, "Unresolved")
                        .SetProperty(r => r.UpdatedAt, updatedAt), ct);

    public Task<int> ReserveRetryAsync(RunnerSeatRelease release, Guid actionId, TerminalSeatObservation fresh, DateTime updatedAt, CancellationToken ct) =>
        db.RunnerSeatReleases.Where(r => r.Id == release.Id && r.Revision == release.Revision
                && r.State == RunnerSeatReleaseState.Unresolved && r.ActionId == release.ActionId)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.State, RunnerSeatReleaseState.Reserved)
                    .SetProperty(r => r.Revision, r => r.Revision + 1)
                    .SetProperty(r => r.ActionId, actionId)
                    .SetProperty(r => r.ObservationToken, fresh.Token)
                    .SetProperty(r => r.BindingIdentity, fresh.Transcript.BindingIdentity)
                    .SetProperty(r => r.FileRevision, fresh.Transcript.FileRevision)
                    .SetProperty(r => r.TranscriptRevision, fresh.Transcript.TranscriptRevision)
                    .SetProperty(r => r.OutcomeCode, (string?)null)
                    .SetProperty(r => r.UpdatedAt, updatedAt), ct);

    public Task<int> ConfirmAsync(RunnerSeatRelease release, TerminalSeatReleaseOutcome outcome, DateTime now, CancellationToken ct) =>
        db.RunnerSeatReleases.Where(r => r.Id == release.Id && r.Revision == release.Revision
            && r.ActionId == release.ActionId && r.State == RunnerSeatReleaseState.Unresolved)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.State, RunnerSeatReleaseState.Confirmed)
                .SetProperty(r => r.Revision, r => r.Revision + 1).SetProperty(r => r.OutcomeCode, outcome.ToString())
                .SetProperty(r => r.ConfirmedAt, now).SetProperty(r => r.UpdatedAt, now), ct);

    public Task<int> StopSessionAsync(RunnerSeatRelease release, DateTime now, CancellationToken ct) =>
        db.AgentSessions.Where(s => s.Id == release.SessionId && s.RunnerId == release.RunnerId
                && s.RunnerStoreId == release.RunnerStoreId && s.StartedAt == release.AcceptedStartedAt
                && (s.Status == SessionStatus.Created || s.Status == SessionStatus.Starting
                    || s.Status == SessionStatus.Running || s.Status == SessionStatus.Stopping))
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped)
                    .SetProperty(s => s.TerminationSource, s => s.TerminationSource == SessionTerminationSource.Unknown
                        ? SessionTerminationSource.SystemRequest : s.TerminationSource)
                    .SetProperty(s => s.EndedAt, now).SetProperty(s => s.LastSeenAt, now), ct);

    public Task<int> MarkParkedAsync(RunnerSeatRelease release, DateTime now, CancellationToken ct) =>
        db.AgentTaskParks.Where(p => p.Id == release.ActionId && p.RunnerSeatReleaseId == release.Id
                    && p.State == AgentTaskParkState.ReleasePending)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.State, AgentTaskParkState.Parked)
                    .SetProperty(p => p.ParkedAt, now).SetProperty(p => p.UpdatedAt, now)
                    .SetProperty(p => p.Revision, p => p.Revision + 1), ct);

    public Task<int> StopParkedAgentAsync(RunnerSeatRelease release, DateTime now, CancellationToken ct) =>
        db.Agents.Where(a => a.Id == release.AgentId && a.PersistentSessionId == release.SessionId.ToString())
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.Status, AgentStatus.Stopped)
                        .SetProperty(a => a.PoolIdleSince, (DateTime?)null)
                        .SetProperty(a => a.PoolReservedForRootTaskId, (Guid?)null).SetProperty(a => a.UpdatedAt, now), ct);

    public Task<int> MarkPendingAsync(RunnerSeatRelease release, string outcome, DateTime updatedAt, CancellationToken ct) =>
        db.RunnerSeatReleases.Where(r => r.Id == release.Id && r.Revision == release.Revision
            && r.ActionId == release.ActionId && r.State != RunnerSeatReleaseState.Confirmed)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.State, RunnerSeatReleaseState.Unresolved)
                .SetProperty(r => r.Revision, r => r.Revision + 1).SetProperty(r => r.OutcomeCode, outcome)
                .SetProperty(r => r.UpdatedAt, updatedAt), ct);

    public Task<int> RecordHoldAsync(RunnerSeatRelease expected, string reason, DateTime now, CancellationToken ct) =>
        db.RunnerSeatReleases.Where(r => r.Id == expected.Id && r.Revision == expected.Revision)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.ReasonCode, reason)
                .SetProperty(r => r.Revision, r => r.Revision + 1)
                .SetProperty(r => r.UpdatedAt, now).SetProperty(r => r.LastObservedAt, now)
                .SetProperty(r => r.FirstStableObservedAt, (DateTime?)null)
                .SetProperty(r => r.ObservationToken, (string?)null), ct);

    public Task<int> ReserveAttemptAsync(RunnerSeatRelease expected, AgentTask task, Guid actionId, TerminalSeatObservation observed, DateTime now, CancellationToken ct) =>
        db.RunnerSeatReleases.Where(r => r.Id == expected.Id && r.Revision == expected.Revision
            && db.AgentTasks.Any(t => t.Id == expected.TaskId && t.Attempt == expected.Attempt
                && t.ConcurrencyToken == expected.SettlementRevision && t.Status == task.Status
                && t.CompletedAt == expected.SettledAt && t.AgentSessionId == expected.SessionId
                && t.AgentId == task.AgentId && t.ReportEvidence == task.ReportEvidence))
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.State, RunnerSeatReleaseState.Reserved)
                .SetProperty(r => r.Revision, r => r.Revision + 1).SetProperty(r => r.ActionId, actionId)
                .SetProperty(r => r.ReasonCode, $"Reserved:{task.Status}")
                .SetProperty(r => r.ObservationToken, observed.Token)
                .SetProperty(r => r.BindingIdentity, observed.Transcript.BindingIdentity)
                .SetProperty(r => r.FileRevision, observed.Transcript.FileRevision)
                .SetProperty(r => r.TranscriptRevision, observed.Transcript.TranscriptRevision)
                .SetProperty(r => r.FirstStableObservedAt, now)
                .SetProperty(r => r.LastObservedAt, now).SetProperty(r => r.UpdatedAt, now), ct);

    public Task<int> LinkParkAsync(AgentTaskPark park, RunnerSeatRelease expected, DateTime now, CancellationToken ct) =>
        db.AgentTaskParks.Where(p => p.Id == park.Id && p.Revision == park.Revision
                    && p.State == AgentTaskParkState.Published && p.RunnerSeatReleaseId == null)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.RunnerSeatReleaseId, expected.Id)
                    .SetProperty(p => p.State, AgentTaskParkState.ReleasePending).SetProperty(p => p.ReleasePendingAt, now)
                    .SetProperty(p => p.UpdatedAt, now).SetProperty(p => p.Revision, p => p.Revision + 1), ct);

    public async Task<bool> AmbiguousOwnershipAsync(AgentTask task, CancellationToken ct)
    {
        var path = task.WorktreePath;
        var remote = task.RemoteWorktreePath;
        if (string.IsNullOrWhiteSpace(path) && string.IsNullOrWhiteSpace(remote)) return false;
        var live = db.AgentTasks.AsNoTracking().Where(t => t.Id != task.Id
            && (t.Status == AgentTaskStatus.Queued || t.Status == AgentTaskStatus.Dispatched
                || t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Blocked));
        if (task.RemoteWorkspaceSlotId is { } slot)
        {
            // CARD-0824 S1 §3.6: a reused slot path is not ownership. Only another live task holding
            // the same (slot, generation), or a slot-less row on that path, is ambiguous.
            var generation = task.RemoteWorkspaceSlotGeneration;
            var runner = task.RunnerId;
            return await live.AnyAsync(t =>
                (path != null && path != "" && (t.WorktreePath == path || t.RemoteWorktreePath == path))
                || (remote != null && remote != "" && t.WorktreePath == remote)
                || (t.RunnerId == runner && t.RemoteWorkspaceSlotId == slot && t.RemoteWorkspaceSlotGeneration == generation)
                || (remote != null && remote != "" && t.RemoteWorkspaceSlotId == null && t.RemoteWorktreePath == remote), ct);
        }

        return await live.AnyAsync(t =>
            (path != null && path != "" && (t.WorktreePath == path || t.RemoteWorktreePath == path))
            || (remote != null && remote != "" && (t.WorktreePath == remote || t.RemoteWorktreePath == remote)), ct);
    }

    public Task<bool> RequiresPublicationAsync(RunnerSeatRelease release, bool recoveryOnly, CancellationToken ct) =>
        db.AgentTasks.AnyAsync(t => t.Id == release.TaskId && t.Status == AgentTaskStatus.Blocked
            && (!recoveryOnly || db.AgentTaskParks.Any(p => p.TaskId == t.Id && p.Attempt == release.Attempt)), ct);

    public Task<RunnerSeatRelease?> FindAttemptReleaseAsync(AgentTask task, CancellationToken ct) =>
        RunnerSeatReleaseQueries.FindAttemptReleaseAsync(db, task, ct);
}
