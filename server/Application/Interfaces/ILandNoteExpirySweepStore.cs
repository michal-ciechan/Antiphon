namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the page read behind <c>LandNoteExpirySweepService</c>.
/// </summary>
public interface ILandNoteExpirySweepStore
{
    /// <summary>The page size; a constant, so the query's limit stays a SQL literal.</summary>
    const int PageSize = 256;

    /// <summary>
    /// The ids of open (AwaitingReceipt or DestinationUnavailable) land notes created at or before
    /// <paramref name="cutoff"/>, after <paramref name="after"/> when given, by id, at most <see cref="PageSize"/>.
    /// </summary>
    Task<List<Guid>> ListOpenAgedNoteIdsAsync(DateTime cutoff, Guid? after, CancellationToken ct);
}
