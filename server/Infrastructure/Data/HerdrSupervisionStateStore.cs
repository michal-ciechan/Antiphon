using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class HerdrSupervisionStateStore(AppDbContext db) : IHerdrSupervisionStateStore
{
    public Task<Agent?> FindAgentAsync(Guid id, CancellationToken ct) =>
        db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct);

    public Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, ct);

    public async Task<AgentSupervisionState> LoadOrAddStateAsync(Guid agentId, CancellationToken ct)
    {
        var state = await db.AgentSupervisionStates.SingleOrDefaultAsync(s => s.AgentId == agentId, ct);
        if (state is null)
        {
            state = new AgentSupervisionState { AgentId = agentId };
            db.AgentSupervisionStates.Add(state);
        }
        else
            await db.Entry(state).ReloadAsync(ct);
        return state;
    }

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);
}
