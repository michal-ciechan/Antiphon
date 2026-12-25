using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class SessionRuntimeActionStore(AppDbContext db) : ISessionRuntimeActionStore
{
    public Task<DateTime?> GenerationAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.Where(s => s.Id == sessionId).Select(s => (DateTime?)s.StartedAt).SingleOrDefaultAsync(ct);

    public Task<long?> LatestSequenceAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId).MaxAsync(t => (long?)t.Sequence, ct);

    public Task<SessionRuntimeAction?> FindAsync(Guid sessionId, long sequence, string kind, CancellationToken ct) =>
        db.SessionRuntimeActions.SingleOrDefaultAsync(a => a.AgentSessionId == sessionId
            && a.Sequence == sequence && a.TriggerKind == kind, ct);

    public Task<RuntimeActionTask?> FindActiveTaskAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.AgentSessionId == sessionId
                && (t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Dispatched))
                .Select(t => new RuntimeActionTask(t.Id, t.Attempt)).FirstOrDefaultAsync(ct);

    public Task<List<Guid>> ReadDueSessionsAsync(DateTime now, Guid? cursor, int pageSize, CancellationToken ct)
    {
        var query = db.SessionRuntimeActions.Where(a => a.DueAt <= now);
        if (cursor is { } after) query = query.Where(a => a.AgentSessionId.CompareTo(after) > 0);
        return query.Select(a => a.AgentSessionId).Distinct().OrderBy(id => id).Take(pageSize).ToListAsync(ct);
    }

    public async Task<SessionRuntimeAction?> ReadHeadAsync(Guid sessionId, DateTime now, int queuePhase, string channelDebt, CancellationToken ct) =>
        (await SessionRuntimeActionClaimQuery.Query(db, sessionId, now, queuePhase, channelDebt)
                .ToListAsync(ct)).SingleOrDefault();

    public Task<bool> HasNewerQueueRequestAsync(Guid sessionId, SessionRuntimeAction action, int queuePhase, CancellationToken ct) =>
        db.SessionRuntimeActions.AnyAsync(a => a.AgentSessionId == sessionId
                    && a.Id != action.Id && a.Phase == queuePhase
                    && (a.TurnBoundary || a.ManualCompactBoundary
                        || (a.TranscriptEntryId == null && a.TriggerKind != "catchup"))
                    && (a.Sequence > action.Sequence || (a.Sequence == action.Sequence
                        && (a.CreatedAt > action.CreatedAt
                            || (a.TriggerKind == "status" && action.TriggerKind != "status")))), ct);

    public Task<int> RecordFailureAsync(Guid id, int attempts, DateTime due, string reason, CancellationToken ct) =>
        db.SessionRuntimeActions.Where(a => a.Id == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.Attempts, attempts)
                        .SetProperty(a => a.DueAt, due).SetProperty(a => a.FailureReason, reason), ct);

    public Task<int> DeferLaterRepliesAsync(Guid sessionId, SessionRuntimeAction action, string channelDebt, DateTime due, CancellationToken ct)
    {
        var key = action.ConversationKey;
        var lateIds = action.LateConfirmedChannelMessageIds ?? [];
        return db.SessionRuntimeActions.Where(a => a.AgentSessionId == sessionId
                        && a.TriggerKind == channelDebt && a.Sequence > action.Sequence && a.DueAt < due
                        && (key == null || a.ConversationKey == null || a.ConversationKey == key
                            || db.SessionQueuedMessages.Any(m => m.AgentSessionId == sessionId
                                && lateIds.Contains(m.Id) && m.ConversationKey != null
                                && m.ConversationKey == a.ConversationKey)
                            || (key != null && db.SessionQueuedMessages.Any(m => m.AgentSessionId == sessionId
                                && a.LateConfirmedChannelMessageIds.Contains(m.Id)
                                && m.ConversationKey == key))
                            || db.SessionQueuedMessages.Any(m => m.AgentSessionId == sessionId
                                && lateIds.Contains(m.Id) && m.ConversationKey != null
                                && db.SessionQueuedMessages.Any(n => n.AgentSessionId == sessionId
                                    && a.LateConfirmedChannelMessageIds.Contains(n.Id)
                                    && n.ConversationKey == m.ConversationKey))))
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.DueAt, due), ct);
    }

    public Task<TranscriptEntry> ReadTranscriptAsync(Guid id, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking().SingleAsync(t => t.Id == id, ct);

    public Task<bool> HasPendingRoutingAsync(SessionRuntimeAction action, int queuePhase, string channelDebt, CancellationToken ct) =>
        db.SessionRuntimeActions.AnyAsync(a => a.AgentSessionId == action.AgentSessionId
            && a.Id != action.Id && a.Phase < queuePhase && a.TriggerKind != channelDebt, ct);

    public Task ReloadAsync(SessionRuntimeAction action, CancellationToken ct) =>
        db.Entry(action).ReloadAsync(ct);

    public Task<DateTime?> ReadEarlierReplyDueAsync(SessionRuntimeAction action, string? key, string channelDebt, CancellationToken ct) =>
        db.SessionRuntimeActions.Where(a => a.AgentSessionId == action.AgentSessionId
                        && a.TriggerKind == channelDebt && a.Sequence < action.Sequence
                        && (key == null || a.ConversationKey == null || a.ConversationKey == key
                            || (key != null && db.SessionQueuedMessages.Any(m =>
                                m.AgentSessionId == action.AgentSessionId
                                && a.LateConfirmedChannelMessageIds.Contains(m.Id)
                                && m.ConversationKey == key))))
                    .MaxAsync(a => (DateTime?)a.DueAt, ct);

    public Task<bool> HasReplyDebtAsync(SessionRuntimeAction action, string channelDebt, CancellationToken ct) =>
        db.SessionRuntimeActions.AnyAsync(a => a.AgentSessionId == action.AgentSessionId
            && a.Sequence == action.Sequence && a.TriggerKind == channelDebt, ct);

    public Task<List<string?>> ReadConversationKeysAsync(Guid sessionId, Guid[] ids, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && ids.Contains(m.Id))
            .Select(m => m.ConversationKey).Distinct().ToListAsync(ct);

    public Task<DateTime?> ReadLateReplyDueAsync(SessionRuntimeAction action, string? key, string channelDebt, CancellationToken ct) =>
        db.SessionRuntimeActions.Where(a => a.AgentSessionId == action.AgentSessionId
                && a.TriggerKind == channelDebt && a.Sequence <= action.Sequence
                && (key == null || a.ConversationKey == null || a.ConversationKey == key
                    || (key != null && db.SessionQueuedMessages.Any(m =>
                        m.AgentSessionId == action.AgentSessionId
                        && a.LateConfirmedChannelMessageIds.Contains(m.Id)
                        && m.ConversationKey == key))))
            .MaxAsync(a => (DateTime?)a.DueAt, ct);

    public Task<RuntimeActionDebt?> ReadDebtAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionRuntimeActions.Where(a => a.AgentSessionId == sessionId)
                .GroupBy(a => a.AgentSessionId).Select(g => new RuntimeActionDebt(g.Count(), g.Max(a => a.Sequence)))
                .SingleOrDefaultAsync(ct);

    public void Add(SessionRuntimeAction action) =>
        db.SessionRuntimeActions.Add(action);

    public void Remove(SessionRuntimeAction action) =>
        db.SessionRuntimeActions.Remove(action);
}
