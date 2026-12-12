using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IReviewLayerEvidenceStore
{
    const int BatchSize = 32;

    // A nonblocking database lock shared by source decisions and remote effects, released when the session dies.
    Task<IAsyncDisposable?> TryLockSourceAsync(string sourceName, CancellationToken ct);
    Task<ReviewLayerEvidenceRecord?> FindAsync(string proposalKey, CancellationToken ct);
    Task<ReviewLayerEvidenceRecord?> FindAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<ReviewLayerEvidenceRecord>> ReadBatchAsync(CancellationToken ct);
    Task<bool> TryCreateAsync(ReviewLayerEvidenceRecord row, CancellationToken ct);
    Task<bool> TryUpdateAsync(ReviewLayerEvidenceRecord previous, ReviewLayerEvidenceRecord next, CancellationToken ct);
    Task<bool> IsCurrentPinAsync(ReviewLayerEvidenceRecord row, CancellationToken ct);
    Task<bool> HasUnresolvedMergeAsync(string sourceName, CancellationToken ct);
    Task<bool> TryCompleteAsync(ReviewLayerEvidenceRecord previous, ReviewLayerEvidenceRecord next, ReviewSourcePinEvent audit, CancellationToken ct);
}
