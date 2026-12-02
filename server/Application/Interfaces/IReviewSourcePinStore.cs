using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: the review-source pin decisions (GitHub #68) that <c>ReviewSourcePins</c>,
/// <c>ReviewSourcePinService</c>, <c>ReviewSourceWatcher</c> and <c>ReviewCheckCatalogue</c> read and append.
/// Reads are untracked; a decision is append-only.
/// </summary>
public interface IReviewSourcePinStore
{
    /// <summary>Every decision on the named sources (ordinal names), in no particular order.</summary>
    Task<IReadOnlyList<ReviewSourcePinEvent>> EventsForAsync(IReadOnlyCollection<string> sourceNames, CancellationToken ct);

    /// <summary>The source's decisions, newest first.</summary>
    Task<IReadOnlyList<ReviewSourcePinEvent>> HistoryAsync(string sourceName, CancellationToken ct);

    /// <summary>Appends and commits a decision.</summary>
    Task AddAsync(ReviewSourcePinEvent pinEvent, CancellationToken ct);
}
