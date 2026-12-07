using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the untracked reads behind <c>LandApproval</c>'s evidence checks, on the caller's
/// context. <see cref="Corrections"/> is the correction-link store over that same context.
/// </summary>
public interface ILandApprovalStore
{
    /// <summary>The task, untracked, or null (a single-row read).</summary>
    Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct);

    /// <summary>The stage outcome, untracked, or null (a single-row read).</summary>
    Task<StageOutcome?> FindOutcomeAsync(Guid outcomeId, CancellationToken ct);

    /// <summary>Whether any stage outcome supersedes <paramref name="outcomeId"/>.</summary>
    Task<bool> IsSupersededAsync(Guid outcomeId, CancellationToken ct);

    /// <summary>The review-evidence correction store on the same context.</summary>
    IReviewEvidenceCorrectionStore Corrections { get; }
}
