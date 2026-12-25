using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the finding and run reads behind <c>ReviewLearnCaseStore</c> (GitHub #192), which writes one eval case
/// per PR from classified learn signals. Both reads are untracked.
/// </summary>
public interface IReviewLearnCaseReadStore
{
    /// <summary>The findings whose id is one of <paramref name="findingIds"/>, by id.</summary>
    Task<Dictionary<Guid, ReviewFinding>> FindingsByIdAsync(List<Guid> findingIds, CancellationToken ct);

    /// <summary>The runs whose id is one of <paramref name="runIds"/>, with their subject and iterations, by id.</summary>
    Task<Dictionary<Guid, ReviewRun>> RunsWithIterationsAsync(List<Guid> runIds, CancellationToken ct);

    /// <summary>GitHub #387: the finding events whose id is one of <paramref name="eventIds"/>, by id.</summary>
    Task<Dictionary<Guid, ReviewFindingEvent>> EventsByIdAsync(List<Guid> eventIds, CancellationToken ct);
}
