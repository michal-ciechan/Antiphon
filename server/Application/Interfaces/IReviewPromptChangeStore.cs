using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): <c>ReviewPromptChangeService</c>'s change request rows (GitHub #181). The reads take the id under
/// the name the service captured (<c>id</c>), so the SQL is unchanged; the add and the tracked read's changes are saved by the
/// caller's unit of work.
/// </summary>
public interface IReviewPromptChangeStore
{
    /// <summary>The change request with <paramref name="id"/>, untracked, or null.</summary>
    Task<ReviewPromptChangeRequest?> FindAsync(Guid id, CancellationToken ct);

    /// <summary>The change request with <paramref name="id"/>, tracked, or null.</summary>
    Task<ReviewPromptChangeRequest?> FindTrackedAsync(Guid id, CancellationToken ct);

    void Add(ReviewPromptChangeRequest request);
}
