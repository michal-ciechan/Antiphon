using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class OperatorShutdownStore(AppDbContext db) : IOperatorShutdownStore
{
    public Task<List<Guid>> ListStartingSessionIdsAsync(CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Status == SessionStatus.Starting)
            .Select(s => s.Id)
            .ToListAsync(ct);

    public Task<int> CountDispatchedSessionsAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentSessionId != null
                && sessionIds.Contains(t.AgentSessionId.Value)
                && t.Status == AgentTaskStatus.Dispatched)
            .Select(t => t.AgentSessionId!.Value)
            .Distinct()
            .CountAsync(ct);

    public Task<List<StartingSession>> ListStartingSessionsAsync(CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Status == SessionStatus.Starting)
            .Select(s => new StartingSession(s.Id, s.RunnerId))
            .ToListAsync(ct);

    public Task<List<DispatchedLaunch>> ListDispatchedLaunchesAsync(Guid[] sessionIds, CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.AgentSessionId != null && sessionIds.Contains(t.AgentSessionId.Value)
                && t.Status == AgentTaskStatus.Dispatched)
            .Select(t => new DispatchedLaunch(t.Id, t.AgentSessionId!.Value))
            .ToListAsync(ct);

    public void AddEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);
}
