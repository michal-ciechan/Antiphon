using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class FeatureStatusStore(AppDbContext db) : IFeatureStatusStore
{
    public Task<List<string>> ListCompletedStageNamesAsync(Guid projectId, string featureName, CancellationToken ct) =>
        db.Workflows
            .Where(w => w.ProjectId == projectId
                && w.FeatureName == featureName)
            .SelectMany(w => w.Stages)
            .Where(s => s.Status == StageStatus.Completed)
            .Select(s => s.Name)
            .Distinct()
            .ToListAsync(ct);
}
