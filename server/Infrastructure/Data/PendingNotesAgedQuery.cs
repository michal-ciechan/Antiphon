using Antiphon.Server.Application.Core;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// Never-delivered Pending notes past <c>cutoff</c>: withheld ones on a live session, and (CARD-2693)
/// never-attempted ones on a Running session that is not Working, where no flush ever charges a withhold.
/// </summary>
public static class PendingNotesAgedQuery
{
    public static async Task<List<PendingNotesAgedRow>> ListAsync(AppDbContext db, DateTime cutoff, CancellationToken ct)
    {
        var rows = await (
            from message in db.SessionQueuedMessages.AsNoTracking()
            join session in db.AgentSessions.AsNoTracking() on message.AgentSessionId equals session.Id
            where message.Status == QueuedMessageStatus.Pending
                && message.DeliveryAttempts == 0
                && session.Status != SessionStatus.Stopped
                && session.Status != SessionStatus.Failed
                && (message.WithholdCount > 0 && message.FirstWithheldAt != null && message.FirstWithheldAt < cutoff
                    || message.WithholdCount == 0 && session.Status == SessionStatus.Running && message.CreatedAt < cutoff
                        && (message.HoldUntil == null || message.HoldUntil < cutoff))
            select new
            {
                message.Id,
                SessionId = session.Id,
                Since = message.WithholdCount > 0 ? message.FirstWithheldAt!.Value : message.CreatedAt,
                Withheld = message.WithholdCount > 0,
                Running = session.Status == SessionStatus.Running,
                Alerted = db.Alerts.Any(a => a.SessionId == session.Id
                    && a.DedupKey.StartsWith(DeafSession.AlertKeyPrefix) && a.CreatedAt >= session.StartedAt),
                AgentId = db.Agents.Where(a => a.PersistentSessionId == session.Id.ToString())
                    .Select(a => (Guid?)a.Id).FirstOrDefault(),
                AgentName = db.Agents.Where(a => a.PersistentSessionId == session.Id.ToString())
                    .Select(a => a.Name).FirstOrDefault(),
            }).ToListAsync(ct);

        var running = rows.Where(r => r.Running).Select(r => r.SessionId).Distinct().ToList();
        var working = await TranscriptWorkingStateQuery.ReadAsync(db, running, ct, "PendingNotesAged.ListAsync");
        return rows
            .Where(r => r.Withheld || !working.GetValueOrDefault(r.SessionId))
            .Select(r => new PendingNotesAgedRow(r.Id, r.SessionId, r.Since,
                r.Running && !working.GetValueOrDefault(r.SessionId), r.Alerted, r.AgentId, r.AgentName))
            .ToList();
    }

    /// <summary>An adopted-session alert stays while its session generation is still live.</summary>
    public static IQueryable<Alert> Prunable(AppDbContext db, IQueryable<Alert> alerts) =>
        alerts.Where(alert => !alert.DedupKey.StartsWith(DeafSession.AlertKeyPrefix)
            || !db.AgentSessions.Any(s => s.Id == alert.SessionId
                && s.Status != SessionStatus.Stopped && s.Status != SessionStatus.Failed
                && s.StartedAt <= alert.CreatedAt));
}
