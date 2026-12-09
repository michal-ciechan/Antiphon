using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>A run whose responses are synced: its subject (tracked), its policy stamp and its latest iteration's head.</summary>
public sealed record ReviewFindingSyncRun(Guid Id, ReviewSubject Subject, string? EffectivePolicy, string? HeadSha);

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>ReviewFindingSync</c> (design 6). The findings and subjects it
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

    /// <summary>The findings <paramref name="pending"/> with their events, tracked.</summary>
    Task<List<ReviewFinding>> TrackedFindingsAsync(List<Guid> pending, CancellationToken ct);

    /// <summary>The runs <paramref name="runIds"/>, by id.</summary>
    Task<Dictionary<Guid, ReviewFindingSyncRun>> RunsAsync(List<Guid> runIds, CancellationToken ct);
}
