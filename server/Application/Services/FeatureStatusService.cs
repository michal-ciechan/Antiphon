using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// A feature's completed stages. CARD-1729 Phase 9: the read goes through <see cref="IFeatureStatusStore"/>.
/// </summary>
public class FeatureStatusService(IFeatureStatusStore store)
{
    public async Task<FeatureStatusDto> GetFeatureStatusAsync(
        Guid projectId, string featureName, CancellationToken cancellationToken)
    {
        var completedStages = await store.ListCompletedStageNamesAsync(projectId, featureName, cancellationToken);

        return new FeatureStatusDto(featureName, completedStages);
    }
}
