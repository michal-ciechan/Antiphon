using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9: <see cref="IStandingSpecialistStore"/> over the scoped <see cref="AppDbContext"/>. Finds return
/// tracked rows and every write is the context's own <c>SaveChangesAsync</c>, so the provisioner behaves as it did
/// when it held the context itself.
/// </summary>
public sealed class StandingSpecialistStore(AppDbContext db) : IStandingSpecialistStore
{
    public Task<Agent?> FindBySlugAsync(string slug, CancellationToken ct) =>
        db.Agents.FirstOrDefaultAsync(a => a.Slug == slug, ct);

    public Task<Agent?> FindSeatOwnerAsync(AgentTaskRole role, CancellationToken ct) =>
        db.Agents.FirstOrDefaultAsync(a => a.StandingSpecialistRole == role
            && a.StandingSpecialistOwnerId == a.Id, ct);

    public async Task AddAsync(Agent agent, CancellationToken ct)
    {
        db.Agents.Add(agent);
        await db.SaveChangesAsync(ct);
    }

    public Task SaveAsync(Agent agent, CancellationToken ct) => db.SaveChangesAsync(ct);
}
