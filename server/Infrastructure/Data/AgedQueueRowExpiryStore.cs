using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AgedQueueRowExpiryStore(AppDbContext db) : IAgedQueueRowExpiryStore
{
    public Task<List<AgedQueueCandidateRow>> ListCandidatePageAsync(DateTime cutoff, Guid? cursor, CancellationToken ct)
    {
        var query = AgedQueueRowQueries.Eligible(db, cutoff, sessionId: null, ids: null, untypedOnly: false);
        if (cursor is Guid after)
        {
            query = query.Where(m => m.Id.CompareTo(after) > 0);
        }
        return query.OrderBy(m => m.Id)
            .Select(m => new AgedQueueCandidateRow(m.Id, m.AgentSessionId, m.Origin, m.DeliveryAttempts, m.CreatedAt))
            .Take(IAgedQueueRowExpiryStore.BatchSize).ToListAsync(ct);
    }
}

/// <summary>CARD-0747 aged queue rows (moved out of <c>AgedQueueRowExpiry</c>, CARD-1729 Phase 9).</summary>
public static class AgedQueueRowQueries
{
    /// <summary>
    /// The rows the aged rule may cancel. The scan passes no session and keeps typed rows so they
    /// can be counted. The write passes the session, the selected ids and <paramref name="untypedOnly"/>, and runs it again
    /// under that session's queue lock: a source retried to Queued or Working, or a land or provider-wait note published
    /// while the lock was waited for, is no longer eligible.
    /// </summary>
    public static IQueryable<SessionQueuedMessage> Eligible(
        AppDbContext db, DateTime cutoff, Guid? sessionId, List<Guid>? ids, bool untypedOnly)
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
