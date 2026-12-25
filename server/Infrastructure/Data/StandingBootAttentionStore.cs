using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class StandingBootAttentionStore(AppDbContext db) : IStandingBootAttentionStore
{
    // StandingBootWatchObservation.LiveStatuses, which the Persistence layer cannot see.
    private static readonly SessionStatus[] LiveStatuses =
        [SessionStatus.Starting, SessionStatus.Running, SessionStatus.Stopping];

    private static readonly AgentTaskStatus[] OpenTaskStatuses =
        [AgentTaskStatus.Queued, AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked];

    public async Task<List<StandingBootPointerRow>> ListStandingPointersAsync(CancellationToken ct)
    {
        var rows = await db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId != null
                && db.Agents.Any(b => b.AlwaysOn && b.PersistentSessionId == a.PersistentSessionId))
            .Select(a => new { a.Id, a.Name, a.AlwaysOn, a.PersistentSessionId })
            .ToListAsync(ct);
        return rows.Select(a => new StandingBootPointerRow(a.Id, a.Name, a.AlwaysOn, a.PersistentSessionId)).ToList();
    }

    public Task<List<AgentSession>> ListLiveSessionsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct)
    {
        var ids = sessionIds.ToList();
        return db.AgentSessions.AsNoTracking()
            .Where(s => ids.Contains(s.Id) && LiveStatuses.Contains(s.Status))
            .ToListAsync(ct);
    }

    public Task<List<Guid>> ListOpenTaskSessionIdsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct)
    {
        var liveIds = sessionIds.ToList();
        return db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentSessionId != null
                && liveIds.Contains(t.AgentSessionId.Value)
                && OpenTaskStatuses.Contains(t.Status))
            .Select(t => t.AgentSessionId!.Value)
            .Distinct()
            .ToListAsync(ct);
    }

    public async Task<List<StandingBootReceiptRow>> ListReceiptsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct)
    {
        var liveIds = sessionIds.ToList();
        var rows = await db.AgentIncidents.AsNoTracking()
            .Where(i => i.SessionId != null
                && liveIds.Contains(i.SessionId.Value)
                && i.Kind == AgentIncidentKind.LivenessProbeFailed
                && i.FailureReason != null
                && i.FailureReason.StartsWith(StandingBootReceiptKey.Prefix))
            .Select(i => new { i.Id, SessionId = i.SessionId!.Value, i.FailureReason })
            .ToListAsync(ct);
        return rows.Select(r => new StandingBootReceiptRow(r.Id, r.SessionId, r.FailureReason!)).ToList();
    }

    public Task<List<AgentSession>> ListLiveSessionsWithReceiptsAsync(CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => LiveStatuses.Contains(s.Status)
                && db.AgentIncidents.Any(i => i.SessionId == s.Id
                    && i.Kind == AgentIncidentKind.LivenessProbeFailed
                    && i.FailureReason != null
                    && i.FailureReason.StartsWith(StandingBootReceiptKey.Prefix)))
            .ToListAsync(ct);
}
