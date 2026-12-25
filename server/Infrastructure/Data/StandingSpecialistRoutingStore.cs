using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class StandingSpecialistRoutingStore(AppDbContext db) : IStandingSpecialistRoutingStore
{
    public Task<Agent?> ReadOwnerAsync(Guid agentId, bool locked, CancellationToken ct) => locked
        ? db.Agents.FromSqlInterpolated($"SELECT * FROM \"Agents\" WHERE \"Id\" = {agentId} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(ct)
        : db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == agentId, ct);

    public Task<StandingSpecialistRouting?> ReadRoutingAsync(Guid agentId, CancellationToken ct) =>
        db.StandingSpecialistRoutings.AsNoTracking().SingleOrDefaultAsync(r => r.AgentId == agentId, ct);

    public Task<StandingSpecialistHealth?> ReadHealthAsync(Guid agentId, CancellationToken ct) =>
        db.StandingSpecialistHealths.AsNoTracking().SingleOrDefaultAsync(h => h.AgentId == agentId, ct);

    public Task<List<StandingSpecialistCandidateState>> ReadCandidatesAsync(Guid agentId, CancellationToken ct) =>
        db.StandingSpecialistCandidateStates.AsNoTracking().Where(c => c.AgentId == agentId).ToListAsync(ct);

    public Task<List<StandingSpecialistCandidateState>> ReadEnabledCandidatesAsync(Guid agentId, CancellationToken ct) =>
        db.StandingSpecialistCandidateStates.AsNoTracking().Where(c => c.AgentId == agentId && c.Enabled).ToListAsync(ct);

    public Task<List<StandingSpecialistCandidateState>> ReadOrderedCandidatesAsync(Guid agentId, CancellationToken ct) =>
        db.StandingSpecialistCandidateStates.AsNoTracking().Where(c => c.AgentId == agentId)
            .OrderBy(c => c.DeclaredAt).ThenBy(c => c.Id).ToListAsync(ct);

    public void Add(StandingSpecialistRouting row) => db.StandingSpecialistRoutings.Add(row);
    public void Add(StandingSpecialistCandidateState row) => db.StandingSpecialistCandidateStates.Add(row);
    public void Detach(StandingSpecialistRouting row) => db.Entry(row).State = EntityState.Detached;
    public void Detach(StandingSpecialistCandidateState row) => db.Entry(row).State = EntityState.Detached;
}
