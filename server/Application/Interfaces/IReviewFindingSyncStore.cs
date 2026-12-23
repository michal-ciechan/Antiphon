using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>A run whose responses are synced: its subject (tracked), its policy stamp and its latest iteration's head.</summary>
public sealed record ReviewFindingSyncRun(Guid Id, ReviewSubject Subject, string? EffectivePolicy, string? HeadSha);

/// <summary>
/// CARD-1729 Phase 9, round (d): storage for <c>ReviewFindingSync</c> (design 6). The findings and subjects it
/// returns are tracked, so the sync's state changes save through the unit of work.
/// </summary>
public interface IReviewFindingSyncStore
{
    /// <summary>At most this many pending responses are handled in one pass.</summary>
    const int MaxEventsPerPass = 50;

    /// <summary>
    /// The findings of the oldest <see cref="MaxEventsPerPass"/> pending responses on runs with a head pinned through a code
    /// host, distinct.
    /// </summary>
    Task<List<Guid>> PendingFindingIdsAsync(CancellationToken ct);

    /// <summary>GitHub #363: <see cref="PendingFindingIdsAsync(CancellationToken)"/> without the events still backing off at <paramref name="now"/>.</summary>
    Task<List<Guid>> PendingFindingIdsAsync(DateTime now, CancellationToken ct) => PendingFindingIdsAsync(ct);

    /// <summary>GitHub #363: the findings (of one run, or one finding) with a Failed event, with their events, tracked.</summary>
    Task<List<ReviewFinding>> FailedFindingsAsync(Guid? runId, Guid? findingId, CancellationToken ct) =>
        throw new NotSupportedException(nameof(FailedFindingsAsync));

    /// <summary>The findings <paramref name="pending"/> with their events, tracked.</summary>
    Task<List<ReviewFinding>> TrackedFindingsAsync(List<Guid> pending, CancellationToken ct);

    /// <summary>The runs <paramref name="runIds"/>, by id.</summary>
    Task<Dictionary<Guid, ReviewFindingSyncRun>> RunsAsync(List<Guid> runIds, CancellationToken ct);

    /// <summary>Persist the attempt outside the send transaction. False when a receipt already exists.</summary>
    Task<bool> RecordThreadReplyAttemptAsync(string repositoryKey, string key, int prNumber, DateTime now, CancellationToken ct);

    /// <summary>Lock and stage the receipt in the send transaction. Return the attempt count, or null if already sent.</summary>
    Task<int?> ClaimThreadReplyAsync(string repositoryKey, string key, DateTime now, CancellationToken ct);
}
