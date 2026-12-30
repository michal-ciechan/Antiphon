using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: the reads and staged inserts behind <c>TrackerBidirectionalSyncService</c>. Every entity it
/// returns is tracked by the scoped unit of work the service commits through <see cref="IUnitOfWork.SaveAsync"/>, so the
/// service's in-place edits (cursor stamps, reopened cards, claimed comments) save with the staged inserts.
/// </summary>
public interface ITrackerBidirectionalSyncStore
{
    /// <summary>Boards whose tracker is not Internal (only <paramref name="boardId"/> when given), with project, columns and workflow definitions.</summary>
    Task<List<Board>> LoadTrackedBoardsAsync(Guid? boardId, CancellationToken ct);

    /// <summary>
    /// Loads the board's cards into <see cref="Board.Cards"/> with their external issue ref, column and revisions, after the
    /// read-side sync has written them.
    /// </summary>
    Task LoadCardsAsync(Board board, CancellationToken ct);

    /// <summary>The card comment with this id, tracked; null when none.</summary>
    Task<CardComment?> FindCommentAsync(Guid commentId, CancellationToken ct);

    /// <summary>Whether a saved ContentEdit revision with this id belongs to the card (the legacy generated-comment marker).</summary>
    Task<bool> ContentEditRevisionExistsAsync(Guid revisionId, Guid cardId, CancellationToken ct);

    /// <summary>Whether a saved card comment already carries this external comment id.</summary>
    Task<bool> ExternalCommentExistsAsync(string externalCommentId, CancellationToken ct);

    /// <summary>Stages an inbound comment for the next save.</summary>
    void AddComment(CardComment comment);

    /// <summary>The card's Antiphon comments not yet posted or claimed, oldest first, tracked.</summary>
    Task<List<CardComment>> LoadPendingOutboundCommentsAsync(Guid cardId, CancellationToken ct);

    /// <summary>Stages a new external issue ref for the next save.</summary>
    void AddExternalIssueRef(ExternalIssueRef issueRef);

    /// <summary>Cards whose GitHub create request may already have been sent.</summary>
    Task<HashSet<Guid>> ReadIssueCreationAttemptsAsync(Guid[] cardIds, CancellationToken ct);

    /// <summary>Stages the card's only claim. Commit it before sending a create request.</summary>
    void AddIssueCreationAttempt(Card card, DateTime utcNow);

    /// <summary>
    /// Deletes the card's claim if it is older than <paramref name="before"/>. False when it is not, or when another server
    /// released it first: that one may be creating the issue now.
    /// </summary>
    Task<bool> ReleaseIssueCreationAttemptAsync(Guid cardId, DateTime before, CancellationToken ct);

    /// <summary>The other cards queued for <paramref name="agentId"/>, tracked, for compacting the queue after a card leaves it.</summary>
    Task<List<Card>> ReadOtherQueuedCardsAsync(Guid agentId, Guid cardId, CancellationToken ct);
}
