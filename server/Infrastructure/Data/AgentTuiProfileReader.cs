using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9: <see cref="IAgentTuiProfileReader"/> over the scoped <see cref="AppDbContext"/>.</summary>
public sealed class AgentTuiProfileReader(AppDbContext db) : IAgentTuiProfileReader
{
    private IQueryable<AgentTuiProfile> Profiles => db.AgentTuiProfiles
        .AsNoTracking()
        .Include(profile => profile.ActiveRevision)
        .Include(profile => profile.Secrets)
        .Include(profile => profile.Models)
        .AsSplitQuery();

    public Task<AgentTuiProfile?> FindAsync(Guid profileId, CancellationToken ct) =>
        Profiles.SingleOrDefaultAsync(candidate => candidate.Id == profileId, ct);

    public Task<AgentTuiProfile?> FindDefaultAsync(CancellationToken ct) =>
        Profiles.SingleOrDefaultAsync(candidate => candidate.IsDefault, ct);
}
