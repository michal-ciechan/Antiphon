using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads and the add behind <c>CardCommentService</c>, on the scoped context; the
/// caller's unit of work saves the add.
/// </summary>
public interface ICardCommentStore
{
    /// <summary>The card, tracked, or null.</summary>
    Task<Card?> FindCardAsync(Guid cardId, CancellationToken ct);

    /// <summary>The card's stored discussion comments, untracked, oldest first (ties by id).</summary>
    Task<List<CardComment>> ListCommentsAsync(Guid cardId, CancellationToken ct);

    void AddComment(CardComment comment);
}
