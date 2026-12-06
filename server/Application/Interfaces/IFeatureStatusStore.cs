namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the read behind <c>FeatureStatusService</c>.
/// </summary>
public interface IFeatureStatusStore
{
    /// <summary>
    /// The distinct names of the Completed stages of the project's workflows for <paramref name="featureName"/>
    /// (tracking as before: a scalar projection).
    /// </summary>
    Task<List<string>> ListCompletedStageNamesAsync(Guid projectId, string featureName, CancellationToken ct);
}
