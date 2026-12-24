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
                session.StartedAt,
                session.AgentKind,
                Since = message.WithholdCount > 0 ? message.FirstWithheldAt!.Value : message.CreatedAt,
                Withheld = message.WithholdCount > 0,
                Running = session.Status == SessionStatus.Running,
            }).ToListAsync(ct);
        if (rows.Count == 0)
            return [];

        // One read each per distinct session. A session can hold thousands of notes and this runs every tick.
        var sessions = rows.Select(r => (Guid?)r.SessionId).Distinct().ToList();
        var alerts = (await db.Alerts.AsNoTracking()
                .Where(a => sessions.Contains(a.SessionId) && a.DedupKey.StartsWith(DeafSession.AlertKeyPrefix))
                .Select(a => new { a.SessionId, a.CreatedAt }).ToListAsync(ct))
            .ToLookup(a => a.SessionId, a => a.CreatedAt);
        var keys = sessions.Select(id => id!.Value.ToString("D")).ToList();
        var agents = (await db.Agents.AsNoTracking()
                .Where(a => a.PersistentSessionId != null && keys.Contains(a.PersistentSessionId))
                .Select(a => new { a.PersistentSessionId, a.Id, a.Name }).ToListAsync(ct))
            .ToLookup(a => a.PersistentSessionId);

        var running = rows.Where(r => r.Running).Select(r => r.SessionId).Distinct().ToList();
        var working = await TranscriptWorkingStateQuery.ReadAsync(db, running, ct, "PendingNotesAged.ListAsync");
        var facts = rows.DistinctBy(r => r.SessionId).ToDictionary(r => r.SessionId, r =>
        {
            var agent = agents[r.SessionId.ToString("D")].FirstOrDefault();
            return (Idle: r.Running && r.AgentKind == AgentKind.ClaudeCode && !working.GetValueOrDefault(r.SessionId),
                Alerted: alerts[r.SessionId].Any(at => at >= r.StartedAt), agent?.Id, agent?.Name);
        });
        return rows
            .Where(r => r.Withheld || !working.GetValueOrDefault(r.SessionId))
            .Select(r =>
            {
                var (idle, alerted, agentId, agentName) = facts[r.SessionId];
                return new PendingNotesAgedRow(r.Id, r.SessionId, r.Since, idle, alerted, agentId, agentName);
            })
            .ToList();
    }

    /// <summary>An adopted-session alert stays while its session generation is still live.</summary>
    public static IQueryable<Alert> Prunable(AppDbContext db, IQueryable<Alert> alerts) =>
        alerts.Where(alert => !alert.DedupKey.StartsWith(DeafSession.AlertKeyPrefix)
            || !db.AgentSessions.Any(s => s.Id == alert.SessionId
                && s.Status != SessionStatus.Stopped && s.Status != SessionStatus.Failed
                && s.StartedAt <= alert.CreatedAt));
}
