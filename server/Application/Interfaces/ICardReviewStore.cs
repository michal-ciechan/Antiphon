using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the card read behind <c>CardReviewService</c>, on the scoped context.</summary>
public interface ICardReviewStore
{
    /// <summary>
    /// The card, untracked, with its board's project, its current worktree, its sessions and its run attempts, or null.
    /// </summary>
    Task<Card?> FindCardForReviewAsync(Guid cardId, CancellationToken ct);
}
