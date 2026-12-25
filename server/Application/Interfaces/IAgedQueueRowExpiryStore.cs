using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>One scanned aged queue row, projected in SQL.</summary>
public sealed record AgedQueueCandidateRow(
    Guid Id, Guid SessionId, QueuedMessageOrigin Origin, int DeliveryAttempts, DateTime CreatedAt);

/// <summary>
/// CARD-1729 Phase 9, round (d): the candidate scan behind <c>AgedQueueRowExpiry</c>. The cancel itself stays the
/// queue's, under the session's queue lock.
/// </summary>
public interface IAgedQueueRowExpiryStore
{
    /// <summary>The page size of the scan (a constant Take).</summary>
    public const int BatchSize = 256;

    /// <summary>
    /// The next page of rows the aged rule may cancel (typed rows included, so they can be counted), untracked, in id
    /// order after <paramref name="cursor"/>, at most <see cref="BatchSize"/>.
    /// </summary>
    Task<List<AgedQueueCandidateRow>> ListCandidatePageAsync(DateTime cutoff, Guid? cursor, CancellationToken ct);
}
