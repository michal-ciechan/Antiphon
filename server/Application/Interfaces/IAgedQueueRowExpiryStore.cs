using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// One scanned aged queue row, projected in SQL. <paramref name="ListedOnly"/>: the rule counts the row and never cancels it.
/// </summary>
public sealed record AgedQueueCandidateRow(
    Guid Id, Guid SessionId, QueuedMessageOrigin Origin, int DeliveryAttempts, DateTime CreatedAt, bool ListedOnly = false);

/// <summary>Why an aged Pending row is no longer news.</summary>
public enum AgedQueueRowRule
{
    /// <summary>CARD-0747: a Delegation or Check row whose source task has ended.</summary>
    SourceTaskEnded = 0,

    /// <summary>
    /// CARD-2941: a row Antiphon wrote for a session that ended at or before the cutoff and that nothing open can bring
    /// back: no standing agent, and no open or blocked task that runs in it, reports to it or is named by the row.
    /// </summary>
    SessionEnded = 1,
}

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
    Task<List<AgedQueueCandidateRow>> ListCandidatePageAsync(
        AgedQueueRowRule rule, DateTime cutoff, Guid? cursor, CancellationToken ct);
}
