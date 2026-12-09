using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9, round (d): <see cref="IDelegationReviewAgentRunnerStore"/>, the runner's two project reads.</summary>
public sealed class DelegationReviewAgentRunnerStore(AppDbContext db) : IDelegationReviewAgentRunnerStore
{
    public Task<Project?> FindProjectAsync(Guid id, CancellationToken ct) =>
        db.Projects.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct);

    public Task<List<Project>> ListLiveProjectsAsync(CancellationToken ct) =>
        db.Projects.AsNoTracking().Where(p => p.ArchivedAt == null).ToListAsync(ct);
}
