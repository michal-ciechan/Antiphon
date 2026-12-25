using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class StandingContinuityStore(AppDbContext db) : IStandingContinuityStore
{
    public Task<AgentSupervisionState?> FindSupervisionStateAsync(Guid agentId, CancellationToken ct) =>
        db.AgentSupervisionStates.SingleOrDefaultAsync(s => s.AgentId == agentId, ct);

    public void AddSupervisionState(AgentSupervisionState state) => db.AgentSupervisionStates.Add(state);

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);
}
