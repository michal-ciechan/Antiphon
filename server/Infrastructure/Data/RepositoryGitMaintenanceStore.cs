using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-2711. The project repository list and the Running land requests with their operations.</summary>
public sealed class RepositoryGitMaintenanceStore(AppDbContext db) : IRepositoryGitMaintenanceStore
{
    public async Task<IReadOnlyList<string>> ListProjectRepositoriesAsync(CancellationToken ct) =>
        await db.Projects.AsNoTracking()
            .Where(project => project.ArchivedAt == null && project.LocalRepositoryPath != null && project.LocalRepositoryPath != "")
            .Select(project => project.LocalRepositoryPath!)
            .ToListAsync(ct);

    // RED STUB (CARD-2711).
    public Task<IReadOnlyList<(AgentTaskLandRequest Request, AgentTaskLanding? Landing)>> ListRunningLandsAsync(
        CancellationToken ct) => Task.FromResult<IReadOnlyList<(AgentTaskLandRequest Request, AgentTaskLanding? Landing)>>([]);
}
