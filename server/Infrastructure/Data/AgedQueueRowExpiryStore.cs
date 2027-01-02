using System.Linq.Expressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AgedQueueRowExpiryStore(AppDbContext db) : IAgedQueueRowExpiryStore
{
    public Task<List<AgedQueueCandidateRow>> ListCandidatePageAsync(
        AgedQueueRowRule rule, DateTime cutoff, Guid? cursor, CancellationToken ct)
    {
        if (rule == AgedQueueRowRule.SessionEnded)
        {
            var ended = AgedQueueRowQueries.OfEndedSessions(db, cutoff);
            if (cursor is Guid afterEnded)
                ended = ended.Where(m => m.Id.CompareTo(afterEnded) > 0);
            var mayCancel = ended.Where(AgedQueueRowQueries.MayCancelOfEndedSession).Select(m => m.Id);
            return ended.OrderBy(m => m.Id)
                .Select(m => new AgedQueueCandidateRow(m.Id, m.AgentSessionId, m.Origin, m.DeliveryAttempts, m.CreatedAt,
                    !mayCancel.Contains(m.Id)))
                .Take(IAgedQueueRowExpiryStore.BatchSize).ToListAsync(ct);
        }

        var query = AgedQueueRowQueries.Eligible(db, cutoff, sessionId: null, ids: null, untypedOnly: false);
        if (cursor is Guid after)
        {
            query = query.Where(m => m.Id.CompareTo(after) > 0);
        }
        return query.OrderBy(m => m.Id)
            .Select(m => new AgedQueueCandidateRow(m.Id, m.AgentSessionId, m.Origin, m.DeliveryAttempts, m.CreatedAt, false))
            .Take(IAgedQueueRowExpiryStore.BatchSize).ToListAsync(ct);
    }
}

/// <summary>CARD-0747 aged queue rows (moved out of <c>AgedQueueRowExpiry</c>, CARD-1729 Phase 9).</summary>
public static class AgedQueueRowQueries
{
    /// <summary>
    /// CARD-2941: what Antiphon itself wrote. A message from a person, a channel, a schedule or a mention is somebody's
    /// words. A rules read stays as well: the attention feed shows a canceled one as a failure of its session.
    /// </summary>
    public static readonly Expression<Func<SessionQueuedMessage, bool>> MayCancelOfEndedSession = m =>
        m.RulesRefreshKey == null
        && (m.Origin == QueuedMessageOrigin.System || m.Origin == QueuedMessageOrigin.Delegation
            || m.Origin == QueuedMessageOrigin.Check || m.Origin == QueuedMessageOrigin.Supervision);

    /// <summary>
    /// CARD-2941: every aged Pending row of a session that ended at or before the cutoff and that nothing open can bring
    /// back (<see cref="AgedQueueRowRule.SessionEnded"/>). The scan counts all of them; the write runs this again under the
    /// session's queue lock, so a session that was resumed or given work meanwhile keeps its rows.
    /// </summary>
    public static IQueryable<SessionQueuedMessage> OfEndedSessions(AppDbContext db, DateTime cutoff)
    {
        var live = db.AgentTasks.Where(t => t.Status == AgentTaskStatus.Queued || t.Status == AgentTaskStatus.Dispatched
            || t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Blocked);
        return db.SessionQueuedMessages.AsNoTracking().Where(m =>
            m.Status == QueuedMessageStatus.Pending
            && m.CreatedAt <= cutoff
            && m.CapacityWaitId == null
            && db.AgentSessions.Any(s => s.Id == m.AgentSessionId
                && (s.Status == SessionStatus.Stopped || s.Status == SessionStatus.Failed)
                && s.EndedAt != null && s.EndedAt <= cutoff && s.StandingAgentId == null)
            && !db.Agents.Any(a => a.PersistentSessionId == m.AgentSessionId.ToString())
            && !live.Any(t => t.AgentSessionId == m.AgentSessionId)
            && !live.Any(t => t.ParentSessionId == m.AgentSessionId)
            && !live.Any(t => t.Id == m.SourceTaskId)
            && !live.Any(t => t.Id == m.ExecutionTaskId)
            && !db.AgentTaskLandNotifications.Any(n => (n.Id == m.SourceLandNotificationId || n.QueueMessageId == m.Id)
                && (n.Kind == LandNotificationKind.ProviderInputWait
                    || n.State == LandNotificationState.Queued || n.State == LandNotificationState.RetryPending
                    || n.State == LandNotificationState.AwaitingReceipt
                    || n.State == LandNotificationState.DestinationUnavailable)));
    }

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
