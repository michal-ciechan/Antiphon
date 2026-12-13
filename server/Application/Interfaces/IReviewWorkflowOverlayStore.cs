using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the rows behind the instance-overlay re-merge ledger (<c>DbWorkflowOverlayLedger</c>, CARD-2164):
/// unscoped workflow revisions and the <c>workflow-overlay</c> source-pin events. Pin reads are tracked; the pin saves go
/// through the scope's <see cref="IUnitOfWork"/>.
/// </summary>
public interface IReviewWorkflowOverlayStore
{
    /// <summary>The pin events' source name (aliased by <c>ReviewWorkflowOverlayReMerge.SourceName</c>).</summary>
    const string SourceName = "workflow-overlay";

    /// <summary>A pin event waiting for a person (aliased by <c>ReviewWorkflowOverlayReMerge.Pending</c>).</summary>
    const string Pending = "Pending";

    /// <summary>The unscoped revisions named <paramref name="name"/> (name, hash and stored graph), untracked.</summary>
    Task<List<ReviewWorkflowRevisionGraphRow>> UnscopedRevisionsNamedAsync(string name, CancellationToken ct);

    /// <summary>The newest overlay pin event for the three SHAs, tracked.</summary>
    Task<ReviewSourcePinEvent?> FindPinAsync(string configSha, string fromSha, string toSha, CancellationToken ct);

    /// <summary>The stored graph JSON of the unscoped revision with <paramref name="hash"/>, untracked.</summary>
    Task<string?> UnscopedGraphJsonAsync(string hash, CancellationToken ct);

    /// <summary>The id of the unscoped revision with <paramref name="hash"/>, or null (single or default).</summary>
    Task<Guid?> UnscopedRevisionIdAsync(string hash, CancellationToken ct);

    /// <summary>
    /// Adds <paramref name="revision"/> and saves; a refused save (any database update failure, such as a concurrent insert of the same
    /// hash) detaches the revision instead of throwing.
    /// </summary>
    Task AddRevisionOrForgetAsync(ReviewWorkflowRevision revision, CancellationToken ct);

    void AddPin(ReviewSourcePinEvent pin);

    void RemovePin(ReviewSourcePinEvent pin);

    /// <summary>Enqueues the <c>review.source.pin_moved</c> outbox event for an accepted pin, written by the next save.</summary>
    void EnqueuePinMoved(ReviewSourcePinEvent pin);

    /// <summary>The newest Pending overlay pin event, tracked.</summary>
    Task<ReviewSourcePinEvent?> NewestPendingAsync(CancellationToken ct);

    /// <summary>The newest Pending overlay pin event for <paramref name="toSha"/>, tracked.</summary>
    Task<ReviewSourcePinEvent?> PendingForToShaAsync(string toSha, CancellationToken ct);
}

/// <summary>One stored revision's name, hash and graph JSON.</summary>
public sealed record ReviewWorkflowRevisionGraphRow
{
    public required string Name { get; init; }
    public required string Hash { get; init; }
    public required string GraphJson { get; init; }
}
