using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-2711. The Running land requests with their operations.</summary>
public sealed class RepositoryGitMaintenanceStore(AppDbContext db) : IRepositoryGitMaintenanceStore
{
    public async Task<IReadOnlyList<(AgentTaskLandRequest Request, AgentTaskLanding? Landing)>> ListRunningLandsAsync(
        CancellationToken ct)
    {
        var requests = await db.AgentTaskLandRequests.AsNoTracking()
            .Where(request => request.State == LandRequestState.Running)
            .ToListAsync(ct);
        var ids = requests.Where(r => r.LandingOperationId != null).Select(r => r.LandingOperationId!.Value).ToList();
        var landings = ids.Count == 0
            ? new Dictionary<Guid, AgentTaskLanding>()
            : await db.AgentTaskLandings.AsNoTracking().Where(landing => ids.Contains(landing.Id)).ToDictionaryAsync(l => l.Id, ct);
        return requests
            .Select(r => (r, r.LandingOperationId is { } id ? landings.GetValueOrDefault(id) : null))
            .ToList();
    }
}
