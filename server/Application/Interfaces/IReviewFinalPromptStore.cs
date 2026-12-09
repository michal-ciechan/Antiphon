using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>ReviewFinalPromptService</c> reads (GitHub #181). Both reads are untracked and take the
/// values under the names the service captured (<c>runId</c>; <c>runId</c> or <c>repo</c>), so the SQL is unchanged.
/// </summary>
public interface IReviewFinalPromptStore
{
    /// <summary>The run's stored context packs.</summary>
    Task<List<ReviewContextPack>> ContextPacksAsync(Guid runId, CancellationToken ct);

    /// <summary>
    /// The newest 50 change requests of the run when <paramref name="runId"/> is set, else of <paramref name="repo"/>, newest first.
    /// </summary>
    Task<List<ReviewPromptChangeRequest>> ChangeRequestsAsync(Guid? runId, string? repo, CancellationToken ct);
}
