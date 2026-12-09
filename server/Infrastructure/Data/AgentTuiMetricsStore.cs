using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AgentTuiMetricsStore(AppDbContext db) : IAgentTuiMetricsStore
{
    public Task<AgentTuiMetricsProfileRow[]> ListProfilesAsync(CancellationToken ct) =>
        db.AgentTuiProfiles
            .AsNoTracking()
            .Include(profile => profile.ActiveRevision)
            .Select(profile => new AgentTuiMetricsProfileRow(
                profile.Id,
                profile.Kind,
                profile.IsEnabled,
                profile.ActiveRevisionId,
                profile.ActiveRevision == null
                    ? null
                    : profile.ActiveRevision.AuthenticationMode)
                { HasLegacySecrets = profile.Secrets.Any() })
            .ToArrayAsync(ct);

    public Task<AgentTuiMetricsValidationRow[]> ListValidationRunsAsync(Guid[] profileIds, CancellationToken ct) =>
        db.AgentTuiValidationRuns
            .AsNoTracking()
            .Where(run => profileIds.Contains(run.ProfileId)
                          && run.Operation == "validation")
            .Select(run => new AgentTuiMetricsValidationRow(
                run.ProfileId,
                run.ProfileRevisionId,
                run.Status,
                run.CreatedAt))
            .ToArrayAsync(ct);

    public Task<AgentTuiMetricsCacheRow[]> ListDiscoveredModelsAsync(CancellationToken ct) =>
        db.AgentTuiModels
            .AsNoTracking()
            .Where(model => model.DiscoveredAt != null)
            .Select(model => new AgentTuiMetricsCacheRow(
                model.Profile.Kind,
                model.Availability,
                model.DiscoveredAt!.Value))
            .ToArrayAsync(ct);
}
