using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the tracked reads and adds behind <c>ExternalTrackerSyncService</c>'s read half. The sync
/// mutates what it loads, so the scope's <see cref="IUnitOfWork"/> saves it; a failed save is recognised and described
/// here, because the exception type is the persistence layer's.
/// </summary>
public interface IExternalTrackerSyncStore
{
    /// <summary>The non-internal tracker boards (or only <paramref name="boardId"/>), tracked, with project, columns and workflow definitions.</summary>
    Task<List<Board>> ListTrackerBoardsAsync(Guid? boardId, CancellationToken ct);

    /// <summary>The tracker's refs for <paramref name="externalIds"/>, tracked with their card and its column, keyed by external id (ordinal).</summary>
    Task<Dictionary<string, ExternalIssueRef>> MapRefsAsync(TrackerKind trackerKind, List<string> externalIds, CancellationToken ct);

    /// <summary>Whether an external ref already links the card.</summary>
    Task<bool> IsCardLinkedAsync(Guid cardId, CancellationToken ct);

    /// <summary>The card on the board, tracked, or null (first row).</summary>
    Task<Card?> FindBoardCardAsync(Guid cardId, Guid boardId, CancellationToken ct);

    /// <summary>The tracker's refs on the board whose external id is not in <paramref name="activeExternalIds"/>, tracked with card and column.</summary>
    Task<List<ExternalIssueRef>> ListStaleRefsAsync(TrackerKind trackerKind, Guid boardId, HashSet<string> activeExternalIds,
        CancellationToken ct);

    /// <summary>When the card was last reopened by anyone but <paramref name="trackerActor"/>, or null.</summary>
    Task<DateTime?> FindLastReopenAtAsync(Guid cardId, string trackerActor, CancellationToken ct);

    /// <summary>The other cards queued on the agent, tracked, in queue order.</summary>
    Task<List<Card>> ReadOtherQueuedCardsAsync(Guid agentId, Guid cardId, CancellationToken ct);

    /// <summary>The identifier reader the board's allocator numbers from, on the same context.</summary>
    ICardIdentifierReader Identifiers { get; }

    void AddCard(Card card);

    void AddExternalIssueRef(ExternalIssueRef externalRef);

    /// <summary>Whether <paramref name="exception"/> is a failed save (a database update failure).</summary>
    bool IsSaveFailure(Exception exception);

    /// <summary>The failed save's constraint or table and kind, as <c>AgentService.DescribeDbFailure</c> names it.</summary>
    string DescribeSaveFailure(Exception exception);
}
