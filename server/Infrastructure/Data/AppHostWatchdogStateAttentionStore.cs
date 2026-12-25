using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AppHostWatchdogStateAttentionStore(AppDbContext db) : IAppHostWatchdogStateAttentionStore
{
    public Task<List<AppHostWatchdogEligibleAgent>> ListEligibleAgentsAsync(CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.AlwaysOn)
            .Where(a => db.ChatChannels.Any(c => c.AgentId == a.Id && c.Enabled))
            .Select(a => new AppHostWatchdogEligibleAgent(a.Id, a.Name))
            .ToListAsync(ct);

    public Task<List<Guid?>> ListEpisodeIncidentAgentIdsAsync(string episodeKey, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .Where(i => i.Kind == AgentIncidentKind.AppHostWatchdogDisabled
                && i.FailureReason != null
                && i.FailureReason.StartsWith(episodeKey))
            .Select(i => i.AgentId)
            .ToListAsync(ct);
}
