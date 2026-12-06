using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class StandingSessionOwnershipStore(AppDbContext db) : IStandingSessionOwnershipStore
{
    public Task<List<StandingSessionPointer>> ListPointersAsync(string sessionId, CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(a => a.PersistentSessionId == sessionId)
            .Select(a => new StandingSessionPointer(a.Id, a.IsPoolDelegate)).ToListAsync(ct);

    public Task<List<Guid>> ListExecutionOwnersAsync(Guid sessionId, CancellationToken ct) =>
        (from task in db.AgentTasks.AsNoTracking()
            join agent in db.Agents.AsNoTracking() on task.AgentId equals agent.Id
            where task.AgentSessionId == sessionId && !agent.IsPoolDelegate
            select agent.Id).Distinct().ToListAsync(ct);

    public Task<List<Guid>> ListLifecycleIncidentOwnersAsync(Guid sessionId, CancellationToken ct) =>
        (from incident in db.AgentIncidents.AsNoTracking()
            join agent in db.Agents.AsNoTracking() on incident.AgentId equals agent.Id
            where incident.SessionId == sessionId && !agent.IsPoolDelegate
                && (incident.Kind == AgentIncidentKind.Crash || incident.Kind == AgentIncidentKind.RestartScheduled
                    || incident.Kind == AgentIncidentKind.Recovered)
            select agent.Id).Distinct().ToListAsync(ct);
}
