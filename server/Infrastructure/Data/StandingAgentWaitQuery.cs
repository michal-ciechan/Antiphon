using Antiphon.Server.Application.Core;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>Shared by attention, the supervisor and the pre-delivery check. No goals, prompts or reports.</summary>
internal static class StandingAgentWaitQuery
{
    public static async Task<List<StandingAgentWait>> ListAsync(AppDbContext db, CancellationToken ct) =>
        (await ReadAsync(db, null, ct)).Current;

    public static async Task<(List<StandingAgentWait> Current, HashSet<Guid> Deferred)> ReadAsync(
        AppDbContext db, Guid? agentId, CancellationToken ct)
    {
        var tasks = await (
            from t in db.AgentTasks.AsNoTracking()
            join a in db.Agents on t.AgentId equals a.Id
            where !a.IsPoolDelegate && (agentId == null || a.Id == agentId)
                && (t.Status == AgentTaskStatus.Queued || t.Status == AgentTaskStatus.Dispatched
                    || t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Blocked)
            select new { t.Id, t.Attempt, t.Title, t.CardId, t.Status, t.AgentSessionId, t.DispatchedAt,
                Parent = t.ReplyTo == AgentTaskReplyTo.Session ? t.ParentSessionId : null,
                AgentId = a.Id, a.Name, a.AlwaysOn, a.PersistentSessionId }).ToListAsync(ct);
        var candidates = tasks.Where(t => t.Status is AgentTaskStatus.Queued or AgentTaskStatus.Dispatched).ToList();
        if (candidates.Count == 0) return ([], []);

        var queued = candidates.Where(t => t.Status == AgentTaskStatus.Queued).Select(t => t.Id).ToArray();
        var holds = (await db.AgentTaskEvents.AsNoTracking()
            .Where(e => queued.Contains(e.AgentTaskId)
                && (e.Type == AgentTaskEventType.Held || e.Type == AgentTaskEventType.Dispatched))
            .Select(e => new { e.AgentTaskId, e.Id, e.Type, e.At, e.Detail }).ToListAsync(ct))
            .ToLookup(e => e.AgentTaskId);
        var sessionIds = candidates.Select(t => Guid.TryParse(t.PersistentSessionId, out var id) ? id : Guid.Empty)
            .Distinct().ToArray();
        var live = await db.AgentSessions.AsNoTracking().Where(s => sessionIds.Contains(s.Id)
                && (s.Status == SessionStatus.Starting || s.Status == SessionStatus.Running))
            .Select(s => new { s.Id, s.StartedAt }).ToDictionaryAsync(s => s.Id, ct);
        var occupants = tasks.Where(t => t.Status != AgentTaskStatus.Queued)
            .OrderByDescending(t => t.DispatchedAt).ToLookup(t => (t.AgentId, t.AgentSessionId));
        var agentIds = candidates.Select(t => t.AgentId).Distinct().ToArray();
        var states = await db.AgentSupervisionStates.AsNoTracking()
            .Where(s => agentIds.Contains(s.AgentId)).ToDictionaryAsync(s => s.AgentId, ct);
        var pending = (await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => sessionIds.Contains(m.AgentSessionId) && m.ExecutionTaskId != null
                && m.Status == QueuedMessageStatus.Pending && m.DeliveryAttempts == 0)
            .Select(m => new { m.Id, m.AgentSessionId, m.ExecutionTaskId, m.CreatedAt, m.FirstWithheldAt,
                AdoptedAt = db.Alerts.Where(a => a.SessionId == m.AgentSessionId
                    && a.DedupKey.StartsWith(DeafSession.AlertKeyPrefix)).Max(a => (DateTime?)a.CreatedAt) })
            .OrderBy(m => m.CreatedAt).ToListAsync(ct)).ToLookup(m => (m.AgentSessionId, m.ExecutionTaskId));

        var result = new List<StandingAgentWait>();
        var deferred = new HashSet<Guid>();
        foreach (var t in candidates)
        {
            Guid.TryParse(t.PersistentSessionId, out var sessionId);
            var session = live.GetValueOrDefault(sessionId);
            var busy = session == null ? null : occupants[(t.AgentId, sessionId)].FirstOrDefault();
            var input = busy?.Status == AgentTaskStatus.Dispatched
                ? pending[(sessionId, busy.Id)].FirstOrDefault() : null;
            var adopted = input?.AdoptedAt >= session?.StartedAt;
            var withheld = input?.FirstWithheldAt != null || adopted;
            Guid source;
            DateTime since;
            if (t.Status == AgentTaskStatus.Dispatched)
            {
                if (session == null || busy?.Id != t.Id || !withheld) continue;
                source = input!.Id;
                since = input.FirstWithheldAt ?? input.CreatedAt;
            }
            else
            {
                // A live free seat ends the notice even before the next admission tick.
                if (session == null ? !t.AlwaysOn : busy == null) continue;
                // A cap can briefly take precedence without restarting the standing wait.
                var stint = holds[t.Id].OrderByDescending(e => e.At).ThenByDescending(e => e.Id)
                    .TakeWhile(e => e.Type == AgentTaskEventType.Held).ToList();
                var first = stint.LastOrDefault(e => Standing(e.Detail));
                if (first == null) continue;
                if (!Standing(stint[0].Detail))
                {
                    deferred.Add(t.Id);
                    continue;
                }
                source = first.Id;
                since = first.At;
            }
            result.Add(new(t.Id, t.Attempt, t.Title, t.CardId, t.AgentId, t.Name, t.Parent, t.AgentSessionId,
                t.DispatchedAt, source, since, states.GetValueOrDefault(t.AgentId),
                busy?.Id == t.Id ? null : busy?.Id, busy?.Status, withheld ? sessionId : null, adopted));
        }
        return (result, deferred);

        static bool Standing(string detail) => detail.StartsWith(StandingAgentWait.HoldPrefix, StringComparison.Ordinal);
    }
}
