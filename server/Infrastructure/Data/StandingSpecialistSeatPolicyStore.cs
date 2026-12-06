using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class StandingSpecialistSeatPolicyStore(AppDbContext db) : IStandingSpecialistSeatPolicyStore
{
    public Task<Agent?> FindAgentAsync(Guid id, CancellationToken ct) =>
        db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct);

    public Task<List<AgentSupervisionState>> ListSupervisionStatesAsync(Guid ownerId, Guid seatId, CancellationToken ct) =>
        db.AgentSupervisionStates.AsNoTracking()
            .Where(s => s.AgentId == ownerId || s.AgentId == seatId).ToListAsync(ct);

    public Task<StandingSpecialistRouting?> FindRoutingAsync(Guid ownerId, CancellationToken ct) =>
        db.StandingSpecialistRoutings.AsNoTracking().SingleOrDefaultAsync(r => r.AgentId == ownerId, ct);

    public Task<StandingSpecialistCandidateState?> FindEnabledCandidateAsync(Guid ownerId, Guid seatId, CancellationToken ct) =>
        db.StandingSpecialistCandidateStates.AsNoTracking()
            .SingleOrDefaultAsync(c => c.AgentId == ownerId && c.PhysicalAgentId == seatId && c.Enabled, ct);
}
