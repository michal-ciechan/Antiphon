using System.Linq.Expressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed partial class SessionMessageQueueStore
{
    // MidTurnInterruptPolicy.ConversationKeyPrefix. Duplicated so this store does not name that type.
    private const string RefinementKeyPrefix = "refine:";
    private const string OptionalWorkExpiredReason = "Optional work expired before execution.";

    public Task<SessionSpillContext?> FindSessionSpillContextAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId)
            .Select(s => new SessionSpillContext(s.Cwd, s.AgentKind, s.RunnerCwd))
            .FirstOrDefaultAsync(ct);

    public Task<string?> FindRunnerCwdAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => s.RunnerCwd).FirstOrDefaultAsync(ct);

    public Task<SessionCwds?> FindSessionCwdsAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId)
            .Select(s => new SessionCwds(s.Cwd, s.RunnerCwd)).FirstOrDefaultAsync(ct);

    public Task<AgentSession> RequireSessionUntrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId, ct);

    public Task<AgentKind?> FindSessionKindOrNullAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId)
            .Select(s => (AgentKind?)s.AgentKind).FirstOrDefaultAsync(ct);

    public Task<bool> SessionIsRunningAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().AnyAsync(s => s.Id == sessionId && s.Status == SessionStatus.Running, ct);

    public Task<SessionGenerationKind> RequireSessionGenerationKindAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId)
            .Select(s => new SessionGenerationKind(s.StartedAt, s.AgentKind)).FirstAsync(ct);

    public Task<DateTime> RequireSessionStartedAtAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.Where(s => s.Id == sessionId).Select(s => s.StartedAt).SingleAsync(ct);

    public Task<long?> MaxTranscriptSequenceAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId).MaxAsync(t => (long?)t.Sequence, ct);

    public Task<bool> HasManualCompactReceiptAsync(
        Guid sessionId, DateTime generation, long floor, DateTime since, CancellationToken ct) =>
        db.AgentSessions.AnyAsync(s => s.Id == sessionId && s.StartedAt == generation
            && db.TranscriptEntries.Any(t => t.AgentSessionId == sessionId
                && t.Sequence > floor && t.Timestamp >= since
                && t.Kind == TranscriptKinds.CompactBoundary && t.Text != null
                && t.Text.Contains(TranscriptKinds.ManualCompactMarker)), ct);

    public Task<bool> PendingSystemActionExistsAsync(Guid sessionId, string runtimeActionKey, CancellationToken ct) =>
        db.SessionQueuedMessages.AnyAsync(m => m.AgentSessionId == sessionId
            && m.Origin == QueuedMessageOrigin.System && m.RuntimeActionKey == runtimeActionKey
            && m.Status == QueuedMessageStatus.Pending, ct);

    public Task<AgentTaskEvent?> FindTaskInputEventAsync(
        Guid eventId, Guid taskId, Guid sessionId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking().SingleOrDefaultAsync(
            e => e.Id == eventId && e.AgentTaskId == taskId && e.AgentSessionId == sessionId
                && e.InputBody != null
                && (e.Type == AgentTaskEventType.Refined || e.Type == AgentTaskEventType.Replied), ct);

    public Task<AgentTask?> FindTaskOnSessionUntrackedAsync(Guid taskId, Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId && t.AgentSessionId == sessionId, ct);

    public Task<AgentSession?> FindSessionWithRunnerUntrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId && s.RunnerId != null, ct);

    public Task<bool> TaskWarningContainsAsync(Guid taskId, string warningKey, CancellationToken ct) =>
        db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == taskId
            && e.Type == AgentTaskEventType.Warning && e.Detail.Contains(warningKey), ct);

    public Task<TaskSupervisionNotice> RequireSupervisionNoticeAsync(Guid id, CancellationToken ct) =>
        db.TaskSupervisionNotices.SingleAsync(n => n.Id == id, ct);

    public Task<SessionQueuedMessage?> FindQueuedBySupervisionUntrackedAsync(Guid noticeId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .SingleOrDefaultAsync(m => m.SourceTaskSupervisionNoticeId == noticeId, ct);

    public Task<SessionQueuedMessage?> FindQueuedByIdUntrackedAsync(Guid id, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().SingleOrDefaultAsync(m => m.Id == id, ct);

    public Task<SessionQueuedMessage?> FindQueuedByLandNotificationUntrackedAsync(Guid id, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .SingleOrDefaultAsync(m => m.SourceLandNotificationId == id, ct);

    public Task<SessionQueuedMessage?> FindQueuedByInboundUntrackedAsync(Guid id, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .SingleOrDefaultAsync(m => m.SourceChannelInboundId == id, ct);

    public Task<DateTime?> FindDelegationNoteQueuedAtAsync(
        Guid sessionId, Guid sourceTaskId, string contentDigest, bool completion, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.SourceTaskId == sourceTaskId && m.AgentSessionId == sessionId
                && (!completion || !db.AgentTasks.Any(t => t.Id == sourceTaskId && t.CompletedAt > m.CreatedAt))
                && m.SourceLandNotificationId == null
                && m.ContentDigest == contentDigest
                && m.Origin == QueuedMessageOrigin.Delegation)
            .OrderBy(m => m.CreatedAt)
            .Select(m => (DateTime?)m.CreatedAt)
            .FirstOrDefaultAsync(ct);

    public Task<bool> DelegationStampCoversAsync(
        Guid sessionId, Guid sourceTaskId, string contentDigest, bool completion, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().AnyAsync(
            t => t.Id == sourceTaskId && t.ParentSessionId == sessionId && t.CompletionNoteDigest == contentDigest
                && (!completion || t.CompletedAt == null || t.CompletionNoteQueuedAt >= t.CompletedAt), ct);

    public Task<SessionQueuedMessage?> FindByCapacityKeyAsync(string key, CancellationToken ct) =>
        db.SessionQueuedMessages.FirstOrDefaultAsync(m => m.CapacityRecoveryActionKey == key, ct);

    public Task<bool> RuntimeActionKeyExistsAsync(Guid sessionId, string key, CancellationToken ct) =>
        db.SessionQueuedMessages.AnyAsync(m => m.AgentSessionId == sessionId && m.RuntimeActionKey == key, ct);

    public Task<ReviewThread> RequireReviewThreadAsync(Guid id, CancellationToken ct) =>
        db.ReviewThreads.SingleAsync(t => t.Id == id, ct);

    public Task<List<ChannelInbound>> ListChannelInboundsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        db.ChannelInbounds.Where(i => ids.Contains(i.Id)).ToListAsync(ct);

    public Task<SessionQueuedMessage?> FindMessageTrackedAsync(Guid messageId, Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.FirstOrDefaultAsync(m => m.Id == messageId && m.AgentSessionId == sessionId, ct);

    public Task<QueuedMessageStatus?> FindMessageStatusAsync(Guid id, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().Where(m => m.Id == id)
            .Select(m => (QueuedMessageStatus?)m.Status).FirstOrDefaultAsync(ct);

    public Task<bool> AnyPendingAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.AnyAsync(
            m => m.AgentSessionId == sessionId && m.Status == QueuedMessageStatus.Pending, ct);

    public Task<int> CountPendingAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().CountAsync(
            m => m.AgentSessionId == sessionId && m.Status == QueuedMessageStatus.Pending, ct);

    public Task<List<SessionQueuedMessage>> ListPendingTrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sessionId && m.Status == QueuedMessageStatus.Pending)
            .ToListAsync(ct);

    public Task<List<SchedulePendingRef>> ListPendingByScheduleAsync(Guid sourceScheduleId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.SourceScheduleId == sourceScheduleId && m.Status == QueuedMessageStatus.Pending)
            .Select(m => new SchedulePendingRef(m.AgentSessionId, m.Id))
            .ToListAsync(ct);

    public Task<List<Guid>> ListAgedEligibleIdsAsync(
        AgedQueueRowRule rule, DateTime cutoff, Guid sessionId, IReadOnlyList<Guid> ids, CancellationToken ct) =>
        AgedEligible(rule, cutoff, sessionId, ids.ToList()).Select(m => m.Id).ToListAsync(ct);

    public Task<int> CancelAgedEligibleAsync(
        AgedQueueRowRule rule, DateTime cutoff, Guid sessionId, IReadOnlyList<Guid> ids, DateTime now, CancellationToken ct) =>
        CancelAsync(AgedEligible(rule, cutoff, sessionId, ids.ToList()), now, ct);

    public Task<List<Guid>> ListNowCanceledAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => ids.Contains(m.Id) && m.Status == QueuedMessageStatus.Canceled)
            .Select(m => m.Id).ToListAsync(ct);

    public Task<List<SessionQueuedMessage>> ListPendingSupervisionCompactsAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sessionId
                && m.Status == QueuedMessageStatus.Pending
                && m.Origin == QueuedMessageOrigin.Supervision
                && m.SourceTaskSupervisionNoticeId == null)
            .ToListAsync(ct);

    public Task<SessionRuntimeAction> RequireRuntimeActionAsync(Guid id, CancellationToken ct) =>
        db.SessionRuntimeActions.SingleAsync(a => a.Id == id, ct);

    public Task<bool> HasEarlierRuntimeActionAsync(
        Guid sessionId, Guid actionId, int queuePhase, string channelReplyDebt, CancellationToken ct) =>
        db.SessionRuntimeActions.AnyAsync(a => a.AgentSessionId == sessionId
            && a.Id != actionId && a.Phase < queuePhase
            && a.TriggerKind != channelReplyDebt, ct);

    public Task<List<Guid>> ListDistinctSessionIdsAsync(
        Expression<Func<SessionQueuedMessage, bool>> predicate, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().Where(predicate)
            .Select(m => m.AgentSessionId).Distinct().ToListAsync(ct);

    public Task<List<Guid>> ListDistinctSessionIdsAmongAsync(
        IReadOnlyCollection<Guid> sessionIds, Expression<Func<SessionQueuedMessage, bool>> predicate, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => sessionIds.Contains(m.AgentSessionId))
            .Where(predicate)
            .Select(m => m.AgentSessionId).Distinct().ToListAsync(ct);

    public Task<List<string>> ListAlwaysOnPersistentSessionIdsAsync(IReadOnlyCollection<string> keys, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.AlwaysOn && a.PersistentSessionId != null && keys.Contains(a.PersistentSessionId))
            .Select(a => a.PersistentSessionId!)
            .ToListAsync(ct);

    public Task<List<RunningSessionBinding>> ListRunningBindingsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => ids.Contains(s.Id) && s.Status == SessionStatus.Running)
            .Select(s => new RunningSessionBinding(s.Id, s.RunnerId))
            .ToListAsync(ct);

    public Task<List<Guid>> ListComposerlessUnknownSessionIdsAsync(CancellationToken ct) =>
        ComposerlessUnknownAttempts().Select(m => m.AgentSessionId).Distinct().ToListAsync(ct);

    public Task<List<SessionQueuedMessage>> ListComposerlessUnknownAsync(Guid sessionId, CancellationToken ct) =>
        ComposerlessUnknownAttempts().Where(m => m.AgentSessionId == sessionId)
            .OrderBy(m => m.Sequence).ToListAsync(ct);

    public Task<bool> AnyOutstandingSentRefinementAsync(Guid sessionId, CancellationToken ct) =>
        OutstandingSentRefinements(sessionId).AsNoTracking().AnyAsync(ct);

    public Task<List<SessionQueuedMessage>> ListOutstandingSentRefinementsAsync(Guid sessionId, CancellationToken ct) =>
        OutstandingSentRefinements(sessionId).ToListAsync(ct);

    public Task<Guid?> FindMessageSessionIdAsync(Guid messageId, CancellationToken ct) =>
        db.SessionQueuedMessages.Where(m => m.Id == messageId)
            .Select(m => (Guid?)m.AgentSessionId).FirstOrDefaultAsync(ct);

    public Task SetLocalStatementTimeoutAsync(string milliseconds, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT set_config('statement_timeout', {milliseconds}, true)", ct);

    public async Task<AgentTask?> LockAgentTaskForUpdateAsync(Guid taskId, CancellationToken ct) =>
        await db.AgentTasks.FromSqlInterpolated(
            $"""SELECT * FROM "AgentTasks" WHERE "Id" = {taskId} FOR UPDATE""")
            .SingleOrDefaultAsync(ct);

    public async Task<SessionQueuedMessage?> LockQueuedMessageForUpdateAsync(Guid messageId, CancellationToken ct) =>
        await db.SessionQueuedMessages.FromSqlInterpolated(
            $"""SELECT * FROM "SessionQueuedMessages" WHERE "Id" = {messageId} FOR UPDATE""")
            .SingleOrDefaultAsync(ct);

    public Task<int> ApplyDistilledBodyAsync(Guid messageId, string body, DateTime deadline, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "SessionQueuedMessages" SET "Body" = {body}, "HoldUntil" = NULL WHERE "Id" = {messageId} AND clock_timestamp() < {deadline}""",
            ct);

    internal static Task<DateTime?> NextCompletionHoldAsync(AppDbContext db, Guid session, DateTime now, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == session && m.Status == QueuedMessageStatus.Pending
                && m.DeliveryAttempts == 0 && m.SourceTaskId != null && m.ContentDigest != null
                && m.HoldUntil > now)
            .MinAsync(m => m.HoldUntil, ct);

    public Task<bool> IsProfiledCompletionObligationAsync(Guid notificationId, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AsNoTracking().AnyAsync(n => n.Id == notificationId
            && n.Kind == LandNotificationKind.TaskCompletion && n.CompletionSnapshotJson != null, ct);

    public Task<List<SessionQueuedMessage>> ListCanceledTypingAsync(Guid sessionId, DateTime generation, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && m.Status == QueuedMessageStatus.Canceled
                && (m.DeliveryAttempts > 0 || m.LastDeliveryStartedAt != null) && m.SentAt == null)
            .Where(m => m.LastDeliveryGeneration == generation
                || (m.LastDeliveryGeneration == null
                    && (m.LastDeliveryStartedAt == null || m.LastDeliveryStartedAt >= generation)))
            .ToListAsync(ct);

    public Task<bool> AnyUserPromptAboveAsync(Guid sessionId, long floor, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking().AnyAsync(t => t.AgentSessionId == sessionId
            && t.Kind == TranscriptKinds.UserPrompt && t.Sequence > floor, ct);

    public Task<bool> AnyUserPromptAtOrAfterAsync(Guid sessionId, DateTime confirmFrom, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking().AnyAsync(t => t.AgentSessionId == sessionId
            && t.Kind == TranscriptKinds.UserPrompt && t.Timestamp != null && t.Timestamp >= confirmFrom, ct);

    public Task<List<TaskStatusRow>> ListTaskStatusesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => ids.Contains(t.Id))
            .Select(t => new TaskStatusRow(t.Id, t.Status)).ToListAsync(ct);

    public Task<int> CancelDispatchedOptionalWorkAsync(
        Guid taskId, DateTime completedAt, Guid concurrencyToken, CancellationToken ct) =>
        db.AgentTasks.Where(AgentTaskRoles.OptionalWork)
            .Where(t => t.Id == taskId && t.Status == AgentTaskStatus.Dispatched)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Canceled)
                .SetProperty(t => t.CompletedAt, completedAt)
                .SetProperty(t => t.FailureReason, OptionalWorkExpiredReason)
                .SetProperty(t => t.ConcurrencyToken, concurrencyToken), ct);

    public Task<List<QuotaTaskRow>> ListSessionQuotaTasksAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.AgentSessionId == sessionId)
            .Select(t => new QuotaTaskRow(t.Id, t.Status, t.FailureCode)).ToListAsync(ct);

    public Task<string?> LatestRecoveryReasonAsync(Guid sessionId, CancellationToken ct) =>
        db.ApiErrorRecoveries.AsNoTracking().Where(r => r.AgentSessionId == sessionId)
            .OrderByDescending(r => r.StubSequence).Select(r => r.ResolvedReason).FirstOrDefaultAsync(ct);

    public Task<List<SessionQueuedMessage>> ListFreshUnverdictedSentAsync(
        Guid sessionId, DateTime freshFloor, CancellationToken ct) =>
        db.SessionQueuedMessages.Where(m => m.AgentSessionId == sessionId
            && m.Status == QueuedMessageStatus.Sent && m.DeliveryVerdict == null
            && m.LastDeliveryStartedAt > freshFloor).OrderBy(m => m.Sequence).ToListAsync(ct);

    public Task<List<SessionQueuedMessage>> ListDeliverablePendingAsync(
        Guid sessionId, bool rulesClosed, CancellationToken ct) =>
        db.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sessionId && m.Status == QueuedMessageStatus.Pending)
            .Where(m => !rulesClosed || (m.RulesRefreshKey != null && m.RulesCoveredByMessageId == null
                && m.RulesAcknowledgedAt == null && m.RulesFailure == null))
            .OrderByDescending(m => m.RulesRefreshKey != null).ThenBy(m => m.Sequence)
            .ToListAsync(ct);

    public async Task<List<SessionQueuedMessage>> ListTrackedForSessionAsync(
        Guid sessionId, Expression<Func<SessionQueuedMessage, bool>> predicate, bool orderBySequence, CancellationToken ct)
    {
        // The hot probes match nothing. Read ids first so a miss does not detoast Body.
        var ids = db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId).Where(predicate);
        if (orderBySequence)
            ids = ids.OrderBy(m => m.Sequence);
        var idList = await ids.Select(m => m.Id).ToListAsync(ct);
        if (idList.Count == 0)
            return [];

        var rows = await db.SessionQueuedMessages.Where(m => idList.Contains(m.Id)).ToListAsync(ct);
        if (!orderBySequence || rows.Count < 2)
            return rows;
        var position = new Dictionary<Guid, int>(idList.Count);
        for (var i = 0; i < idList.Count; i++)
            position[idList[i]] = i;
        rows.Sort((left, right) => position[left.Id].CompareTo(position[right.Id]));
        return rows;
    }

    public Task<bool> IsLegacyCheckNoteAsync(Guid notificationId, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AsNoTracking().AnyAsync(
            n => n.Id == notificationId && n.Kind == LandNotificationKind.LegacyCheckNote, ct);

    public Task<bool> IsUnfrozenCompletionObligationAsync(Guid notificationId, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AsNoTracking().AnyAsync(n => n.Id == notificationId
            && n.Kind == LandNotificationKind.TaskCompletion && n.CompletionSnapshotJson != null
            && n.CompletionDeliveryJson == null, ct);

    public Task<TaskParentRow?> FindTaskParentAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id == taskId)
            .Select(t => new TaskParentRow(t.ParentSessionId, t.RootTaskId)).FirstOrDefaultAsync(ct);

    public Task<bool> HasObsoleteEndsAsync(Guid[] notificationIds, CancellationToken ct) =>
        ObsoleteEnds(db.AgentTasks, notificationIds).AnyAsync(ct);

    public async Task<List<AgentTaskLandNotification>?> LockObsoleteEndsAsync(Guid sessionId, Guid[] rowIds,
        Guid[] taskIds, Guid[] notificationIds, CancellationToken ct)
    {
        // Keep the task revisions stable through the queue's first attempt commit. Lock
        // batched siblings in id order. Only these task ids enter the locking subquery.
        var locked = db.AgentTasks.FromSqlInterpolated(
            $"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = ANY({taskIds}) ORDER BY \"Id\" FOR UPDATE");
        var obsolete = await ObsoleteEnds(locked, notificationIds).ToListAsync(ct);
        // The local queue gate cannot serialize different servers. Read the pending rows
        // again after acquiring the task locks, without reusing the tracked selection.
        var owned = await db.SessionQueuedMessages.FromSqlInterpolated(
                $"""SELECT * FROM "SessionQueuedMessages" WHERE "Id" = ANY({rowIds}) ORDER BY "Id" FOR UPDATE""")
            .CountAsync(m => m.AgentSessionId == sessionId && m.Status == QueuedMessageStatus.Pending
                && m.DeliveryAttempts == 0, ct);
        return owned == rowIds.Length ? obsolete : null;
    }

    private IQueryable<AgentTaskLandNotification> ObsoleteEnds(IQueryable<AgentTask> tasks, Guid[] notificationIds)
    {
        var current = LandNotificationStore.CurrentEnds(db, tasks)
            .Where(e => notificationIds.Contains(e.NotificationId)).Select(e => e.NotificationId);
        return db.AgentTaskLandNotifications.Where(n => notificationIds.Contains(n.Id) && !n.IsLegacy
                && (n.Kind == LandNotificationKind.DeliveryFailure
                    || n.Kind == LandNotificationKind.TaskCompletion && n.CompletionSnapshotJson != null)
                && !current.Contains(n.Id));
    }

    public Task<List<AgentTaskLandNotification>> ListCompletionNotificationsAsync(
        IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AsNoTracking()
            .Where(n => ids.Contains(n.Id) && n.Kind == LandNotificationKind.TaskCompletion && n.CompletionSnapshotJson != null)
            .ToListAsync(ct);

    public Task<int> SetCompletionDeliveryIfNullAsync(Guid notificationId, string json, CancellationToken ct) =>
        db.AgentTaskLandNotifications
            .Where(n => n.Id == notificationId && n.CompletionDeliveryJson == null)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.CompletionDeliveryJson, json), ct);

    public async Task<List<string?>> ListUserPromptTextsAsync(
        Guid sessionId, long? afterSequence, DateTime? timestampFrom, CancellationToken ct)
    {
        var receipts = db.TranscriptEntries.AsNoTracking()
            .Where(e => e.AgentSessionId == sessionId && e.Kind == TranscriptKinds.UserPrompt);
        if (afterSequence is { } baseline)
            receipts = receipts.Where(e => e.Sequence > baseline);
        else if (timestampFrom is { } from)
            receipts = receipts.Where(e => e.Timestamp != null && e.Timestamp >= from);
        return await receipts.OrderBy(e => e.Sequence).Select(e => e.Text).ToListAsync(ct);
    }

    public void UnionLateConfirmedChannelIds(Guid sessionId, IEnumerable<Guid> ids)
    {
        foreach (var action in db.SessionRuntimeActions.Local.Where(a => a.AgentSessionId == sessionId))
            action.LateConfirmedChannelMessageIds = action.LateConfirmedChannelMessageIds.Union(ids).ToArray();
    }

    public Task<bool> HasIncidentSinceAsync(
        Guid sessionId, string failureReason, DateTime since, CancellationToken ct, DateTime? until = null) =>
        db.AgentIncidents.AnyAsync(i => i.SessionId == sessionId
            && i.FailureReason == failureReason && i.CreatedAt >= since && (until == null || i.CreatedAt <= until), ct);

    public Task<bool> HasAlertSinceAsync(string dedupKey, DateTime since, CancellationToken ct) =>
        db.Alerts.AnyAsync(a => a.DedupKey == dedupKey && a.CreatedAt >= since, ct);

    public Task<AgentSession?> FindSessionTrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<AgentTask?> FindLatestDispatchedTaskAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.Where(t => t.AgentSessionId == sessionId && t.Status == AgentTaskStatus.Dispatched)
            .OrderByDescending(t => t.DispatchedAt).FirstOrDefaultAsync(ct);

    public Task<bool> AgentExistsAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AnyAsync(a => a.Id == agentId, ct);

    public Task<List<AuditRecord>> ListPendingDeliveryReportsAsync(DeliveryReportPosition? after, int limit, CancellationToken ct)
    {
        var pending = db.AuditRecords.AsNoTracking().Where(a => a.EventType == AuditEventType.QueueDeliveryPendingReport);
        if (after is not null)
            pending = pending.Where(a => a.CreatedAt > after.CreatedAt
                || a.CreatedAt == after.CreatedAt && a.Id.CompareTo(after.Id) > 0);
        return pending.OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).Take(limit).ToListAsync(ct);
    }

    public Task<bool> HasIncidentKindAsync(Guid sessionId, AgentIncidentKind kind, CancellationToken ct) =>
        db.AgentIncidents.AnyAsync(i => i.SessionId == sessionId && i.Kind == kind, ct);

    public Task<DateTime?> LatestIncidentCreatedAtAsync(Guid sessionId, AgentIncidentKind kind, CancellationToken ct) =>
        db.AgentIncidents.Where(i => i.SessionId == sessionId && i.Kind == kind)
            .OrderByDescending(i => i.CreatedAt).Select(i => (DateTime?)i.CreatedAt).FirstOrDefaultAsync(ct);

    public Task<bool> AgentHasChatChannelAsync(Guid agentId, CancellationToken ct) =>
        db.ChatChannels.AnyAsync(c => c.AgentId == agentId, ct);

    public Task<List<string>> ListIncidentFailureReasonsAsync(
        Guid? agentId, Guid sessionId, AgentIncidentKind kind, CancellationToken ct) =>
        db.AgentIncidents.Where(i => (agentId != null ? i.AgentId == agentId : i.SessionId == sessionId)
                && i.Kind == kind && i.FailureReason != null)
            .Select(i => i.FailureReason!).ToListAsync(ct);

    public Task<bool> HasIncidentKindSinceAsync(
        Guid sessionId, AgentIncidentKind kind, DateTime since, CancellationToken ct) =>
        db.AgentIncidents.AnyAsync(i => i.SessionId == sessionId && i.Kind == kind && i.CreatedAt >= since, ct);

    public Task<bool> AnyRulesRefreshAmongAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        db.SessionQueuedMessages.AnyAsync(m => ids.Contains(m.Id) && m.RulesRefreshKey != null, ct);

    public Task<string?> FindSpecialistPolicyByBodyAsync(Guid sessionId, string body, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && m.Body == body && m.SpecialistInputPolicyJson != null)
            .Select(m => m.SpecialistInputPolicyJson).FirstOrDefaultAsync(ct);

    public Task<bool> BodyHasSpecialistPolicyAsync(Guid sessionId, string body, CancellationToken ct) =>
        db.SessionQueuedMessages.AnyAsync(m => m.AgentSessionId == sessionId
            && m.Body == body && m.SpecialistInputPolicyJson != null, ct);

    public Task<bool> BodyIsChannelAsync(Guid sessionId, string body, CancellationToken ct) =>
        db.SessionQueuedMessages.AnyAsync(m => m.AgentSessionId == sessionId
            && m.Body == body && m.Origin == QueuedMessageOrigin.Channel, ct);

    public Task<List<TranscriptCandidateRow>> ListConfirmCandidatesAsync(
        Guid sessionId, long afterSequence, bool userPromptOnly, CancellationToken ct) =>
        ConfirmCandidates(sessionId, userPromptOnly)
            .Where(t => t.Sequence > afterSequence)
            .OrderBy(t => t.Sequence)
            .Select(t => new TranscriptCandidateRow(t.Text, t.Kind))
            .ToListAsync(ct);

    public Task<List<TranscriptCandidateRow>> ListUnobservableConfirmCandidatesAsync(
        Guid sessionId, DateTime confirmFrom, bool userPromptOnly, CancellationToken ct) =>
        ConfirmCandidates(sessionId, userPromptOnly)
            .Where(t => t.Timestamp != null && t.Timestamp >= confirmFrom)
            .OrderBy(t => t.Sequence)
            .Select(t => new TranscriptCandidateRow(t.Text, t.Kind))
            .ToListAsync(ct);

    public Task<RunnerTaskLaunch?> FindTaskLaunchAsync(Guid taskId, Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.Where(task => task.Id == taskId && task.AgentSessionId == sessionId)
            .Select(task => new RunnerTaskLaunch(task.Id, task.Attempt)).SingleOrDefaultAsync(ct);

    public async Task<DeliveryTargetRow> FindDeliveryTargetAsync(Guid sessionId, Guid taskId, CancellationToken ct)
    {
        var target = await db.AgentSessions.AsNoTracking()
            .Where(session => session.Id == sessionId)
            .Select(session => (DateTime?)session.StartedAt)
            .DefaultIfEmpty()
            .Select(generation => new DeliveryTargetRow(
                generation,
                db.AgentTasks.Where(task => task.Id == taskId && task.AgentSessionId == sessionId)
                    .Select(task => (int?)task.Attempt)
                    .FirstOrDefault()))
            .SingleAsync(ct);
        return target;
    }

    public Task<CapacityRecoveryWait?> FindCapacityWaitAsync(Guid id, CancellationToken ct) =>
        db.CapacityRecoveryWaits.FirstOrDefaultAsync(w => w.Id == id, ct);

    public Task<CapacityRecoveryWait?> FindOpenCapacityWaitAsync(Guid sessionId, CancellationToken ct) =>
        db.CapacityRecoveryWaits.FirstOrDefaultAsync(
            w => w.SessionId == sessionId
                && w.State != CapacityRecoveryWaitState.Progressed
                && w.State != CapacityRecoveryWaitState.Canceled
                && w.State != CapacityRecoveryWaitState.Superseded
                && w.State != CapacityRecoveryWaitState.Exhausted, ct);

    public Task<CapacityRecoveryProviderState?> FindProviderStateAsync(AgentKind kind, CancellationToken ct) =>
        db.Set<CapacityRecoveryProviderState>().FirstOrDefaultAsync(s => s.Kind == kind, ct);

    public Task<List<CapacityRecoveryWait>> ListActiveWaitsByActionKeysAsync(
        IReadOnlyCollection<string> actionKeys, CancellationToken ct) =>
        db.CapacityRecoveryWaits.AsNoTracking()
            .Where(w => actionKeys.Contains(w.ActionKey)
                && w.State != CapacityRecoveryWaitState.Exhausted
                && w.State != CapacityRecoveryWaitState.Canceled)
            .ToListAsync(ct);

    public Task<List<QueuedMessageDto>> ListQueueCandidatesAsync(
        Guid sessionId, long since, int take, int maxAttempts, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && m.Sequence > since && (m.Status == QueuedMessageStatus.Pending
                || m.Status == QueuedMessageStatus.Sent && m.DeliveryVerdict == null && m.DeliveryAttempts > 0))
            .OrderBy(m => m.Sequence)
            .Take(take)
            .Select(m => new QueuedMessageDto(
                m.Id,
                m.Sequence,
                m.Body,
                m.Status.ToString(),
                m.CreatedAt,
                m.DeliveryAttempts,
                m.Origin.ToString(),
                m.Status == QueuedMessageStatus.Pending && m.DeliveryAttempts >= maxAttempts,
                m.NoteHeader,
                false,
                m.Status == QueuedMessageStatus.Pending && (m.LastWithholdReason == ISessionMessageQueueStore.InboxFileUnwritable
                    || m.LastWithholdReason != null && m.LastWithholdReason.StartsWith(ISessionMessageQueueStore.RecursiveInboxFile))
                    ? m.LastWithholdReason : null,
                m.Status == QueuedMessageStatus.Sent,
                m.LastDeliveryStartedAt,
                (string?)null))
            .ToListAsync(ct);

    public Task<List<ParkedRow>> ListParkedRowsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().Where(m => ids.Contains(m.Id))
            .Select(m => new ParkedRow(m.Id, m.AgentSessionId, m.DeliveryVerdict, m.AgentSession.Status)).ToListAsync(ct);

    public Task<List<PromptRow>> ListPromptsAfterAsync(Guid sessionId, long afterSequence, int take, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.UserPrompt && t.Sequence > afterSequence)
            .OrderBy(t => t.Sequence).Take(take).Select(t => new PromptRow(t.Sequence, t.Text, t.Timestamp)).ToListAsync(ct);

    public Task<List<string>> ListOtherBodiesAsync(Guid sessionId, Guid exceptId, string firstWord, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && m.Id != exceptId && m.Body.TrimStart().StartsWith(firstWord))
            .Select(m => m.Body).ToListAsync(ct);

    public Task<FinishedSessionLabel?> FindFinishedLabelAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId)
            .Select(s => new FinishedSessionLabel(
                s.CardId,
                s.Card != null ? (Guid?)s.Card.BoardId : null,
                s.Card != null ? s.Card.Identifier : null))
            .FirstOrDefaultAsync(ct);

    private IQueryable<TranscriptEntry> ConfirmCandidates(Guid sessionId, bool userPromptOnly) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && (t.Kind == TranscriptKinds.UserPrompt
                    || t.Kind == TranscriptKinds.QueuedUserPrompt
                    || (t.Kind == TranscriptKinds.ToolResult
                        && (t.ToolName == GrokQuestionTool.AskUserQuestionName
                            || (t.Text != null && t.Text.StartsWith(GrokQuestionTool.CompletedAnswerPrefix)))))
                && (!userPromptOnly || t.Kind == TranscriptKinds.UserPrompt));

    private IQueryable<SessionQueuedMessage> OutstandingSentRefinements(Guid sessionId) =>
        db.SessionQueuedMessages.Where(m => m.AgentSessionId == sessionId
            && m.Status == QueuedMessageStatus.Sent
            && m.DeliveryVerdict == null
            && m.ConversationKey != null && (m.ConversationKey.StartsWith(RefinementKeyPrefix)
                || m.ConversationKey.StartsWith("task-input:") && m.AgentSession.AgentKind == AgentKind.ClaudeCode));

    private IQueryable<SessionQueuedMessage> ComposerlessUnknownAttempts() =>
        db.SessionQueuedMessages.Where(m => m.Status == QueuedMessageStatus.Sent
            && m.DeliveryVerdict == null && m.DeliveryAttempts > 0
            && m.MaintenanceKind == RemoteControlMaintenanceKind.None
            && db.AgentSessions.Any(s => s.Id == m.AgentSessionId && s.Status == SessionStatus.Running
                && s.AgentKind != AgentKind.ClaudeCode && s.AgentKind != AgentKind.Codex));

    private IQueryable<SessionQueuedMessage> AgedEligible(AgedQueueRowRule rule, DateTime cutoff, Guid sessionId, List<Guid> ids) =>
        rule == AgedQueueRowRule.SessionEnded
            ? AgedQueueRowQueries.OfEndedSessions(db, cutoff).Where(AgedQueueRowQueries.MayCancelOfEndedSession)
                .Where(m => m.DeliveryAttempts == 0 && m.AgentSessionId == sessionId && ids.Contains(m.Id))
            : AgedEligible(cutoff, sessionId, ids, untypedOnly: true);

    /// <summary>Copy of <see cref="AgedQueueRowQueries.Eligible"/>. The aged cancel re-runs it under the lock.</summary>
    private IQueryable<SessionQueuedMessage> AgedEligible(
        DateTime cutoff, Guid? sessionId, List<Guid>? ids, bool untypedOnly)
    {
        var query = db.SessionQueuedMessages.AsNoTracking().Where(m =>
            m.Status == QueuedMessageStatus.Pending
            && m.CreatedAt <= cutoff
            && (m.Origin == QueuedMessageOrigin.Delegation || m.Origin == QueuedMessageOrigin.Check)
            && m.SourceTaskId != null
            && m.CapacityWaitId == null
            && db.AgentTasks.Any(t => t.Id == m.SourceTaskId
                && (t.Status == AgentTaskStatus.Succeeded || t.Status == AgentTaskStatus.Failed
                    || t.Status == AgentTaskStatus.Canceled))
            && !db.AgentTaskLandNotifications.Any(n => (n.Id == m.SourceLandNotificationId || n.QueueMessageId == m.Id)
                && (n.Kind == LandNotificationKind.ProviderInputWait
                    || (n.State != LandNotificationState.Confirmed && n.State != LandNotificationState.NotRequired
                        && n.State != LandNotificationState.LegacyUnverified && n.State != LandNotificationState.Canceled))));
        if (untypedOnly)
            query = query.Where(m => m.DeliveryAttempts == 0);
        if (sessionId is Guid session)
            query = query.Where(m => m.AgentSessionId == session);
        if (ids is { Count: 0 })
            return query.Where(_ => false);
        if (ids is not null)
            query = query.Where(m => ids.Contains(m.Id));
        return query;
    }
}
