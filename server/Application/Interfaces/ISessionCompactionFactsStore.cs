using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>SessionCompactionTracker.StageAsync</c> reads and stages on the context whose
/// save will write the transcript inserts, so the facts row folds into that same save.
/// </summary>
public interface ISessionCompactionFactsStore
{
    /// <summary>
    /// The transcript rows tracked as added for <paramref name="sessionId"/> on this context, ascending by sequence
    /// (an in-memory read of the change tracker; no query).
    /// </summary>
    IReadOnlyList<TranscriptEntry> PendingTranscriptInserts(Guid sessionId);

    /// <summary>The session's facts row, tracked, or null when none is stored yet.</summary>
    Task<SessionCompactionFacts?> FindTrackedFactsAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Stages a new facts row for the next save.</summary>
    void AddFacts(SessionCompactionFacts facts);

    /// <summary>The three narrow committed-row reads that backfill a missing snapshot, on the same context.</summary>
    IContextCompactionStore Reads { get; }
}
