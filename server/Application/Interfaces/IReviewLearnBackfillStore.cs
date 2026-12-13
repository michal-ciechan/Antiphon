using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads and the add behind <c>ReviewLearnBackfillService</c> (GitHub #204), which classifies the replies
/// on Antiphon's own findings that have no learn signal yet. The finding read is the case store's. Saves go through the scope's
/// <see cref="IUnitOfWork"/>.
/// </summary>
public interface IReviewLearnBackfillStore : IReviewLearnCaseReadStore
{
    /// <summary>The flag of a finding on another reviewer's thread (<c>ReviewThreadSync.ExternalFlag</c>; Persistence references only Core).</summary>
    const string ExternalFlag = "external";

    /// <summary>The most replies one backfill reads (<c>ReviewLearnBackfillService.MaxReplies</c>, a constant so the limit stays in the SQL text).</summary>
    const int MaxReplies = 200;

    /// <summary>
    /// The finding events whose text contains <paramref name="markerPrefix"/> and that have no learn signal, on a finding without the
    /// external flag (of a run on <paramref name="repo"/> when set), created at or after <paramref name="since"/> when set: how many there
    /// are, and the oldest <see cref="MaxReplies"/> of them (by creation time, then id), tracked so a classification can be stamped on them.
    /// </summary>
    Task<(int Total, List<ReviewFindingEvent> Events)> UnsignalledRepliesAsync(string markerPrefix, string? repo, DateTime? since,
        CancellationToken ct);

    /// <summary>The runs whose id is one of <paramref name="runIds"/>, with their subject, by id, untracked.</summary>
    Task<Dictionary<Guid, ReviewRun>> RunsWithSubjectAsync(List<Guid> runIds, CancellationToken ct);

    void AddSignal(ReviewLearnSignal signal);
}
