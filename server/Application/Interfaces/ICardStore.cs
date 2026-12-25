using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #346: a card's people, by the key that found it (the card identifier or its linked issue's key, upper case).</summary>
public sealed record CardTicketPeople(string Key, string? OwnerLogin, string? CreatedByLogin);

public interface ICardStore
{
    Task<Board?> FindBoardForCreationAsync(Guid boardId, CancellationToken ct);
    void Add(Card card);
    Task<Dictionary<Guid, List<CardBlockerSummaryDto>>> LoadBlockersAsync(IReadOnlyCollection<Guid> cardIds, CancellationToken ct);
    IAsyncEnumerable<CardStamp> StreamStamps(CardReadFilter filter);
    /// <summary>
    /// One page of cards. Lists order newest first; searches (<see cref="CardReadFilter.QueryText"/>
    /// set) order by relevance rank first (0 exact identifier/issue reference, 1 title, 2 other).
    /// </summary>
    Task<List<RankedCard>> ReadPageAsync(CardReadFilter filter, CardPageCursor? after, int limit, CancellationToken ct);
    Task<bool> CardExistsAsync(Guid cardId, CancellationToken ct);
    Task<CardScopeResult> ResolveIdentifierAsync(string canonical, CardScopeContext scope, CancellationToken ct);
    Task<List<Guid>> FindForeignIdentifierAsync(string raw, Guid? explicitBoardId, CancellationToken ct);

    /// <summary>
    /// GitHub #346: the owner and creator of each card whose identifier or linked issue key is one of <paramref name="keys"/>
    /// (case-insensitive), for author resolution. A key two cards share is left out.
    /// </summary>
    Task<List<CardTicketPeople>> TicketPeopleAsync(IReadOnlyCollection<string> keys, CancellationToken ct);
    Task<string?> FindBoardNameAsync(Guid boardId, CancellationToken ct);
    Task<BoardColumn?> FindColumnAsync(Guid columnId, CancellationToken ct);
    Task ReloadAsync(Card card, CancellationToken ct);
    Task<List<Card>> ReadActiveColumnCardsAsync(Guid columnId, CancellationToken ct);
    Task<bool> BoardExistsAsync(Guid boardId, CancellationToken ct);
    Task<List<Card>> ReadActiveBoardCardsAsync(Guid boardId, CancellationToken ct);
    Task SaveBoardOrderAsync(CancellationToken ct);
    Task<Card?> FindTrackedCardAsync(Guid cardId, CancellationToken ct);
    Task<bool> HasLiveSessionAsync(Guid ownerSessionId, CancellationToken ct);
    Task<bool> HasActiveWorkflowRunAsync(Guid runId, CancellationToken ct);
    Task<List<CardWorkTransitionTaskRow>> ReadTransitionTasksAsync(Guid cardId, CancellationToken ct);
    Task<List<Guid>> ReadTaskIdsAsync(Guid cardId, CancellationToken ct);
    object ContextIdentity { get; }
    Task<CardCompletionReceipt?> FindCompletionReceiptAsync(Guid cardId, Guid acceptanceId, CancellationToken ct);
    Task<CardCompletionAcceptance?> ReadLatestAcceptanceAsync(Guid cardId, CancellationToken ct);
    void Add(CardRevision revision);
    Task<CardWorkflowRun> ReloadWorkflowAsync(Guid runId, CancellationToken ct);
    void Add(CardCompletionReceipt receipt);
    Task<CardPrivateNotesDto?> FindPrivateNotesAsync(Guid id, CancellationToken ct);
    Task<CardRevisionPrivateNotes?> FindRevisionPrivateNotesAsync(Guid id, int revisionNumber, CancellationToken ct);
    Task<bool> TrackedCardExistsAsync(Guid id, CancellationToken ct);
    Task<List<CardRevision>> ReadRevisionsAsync(Guid id, CancellationToken ct);
    Task<CardRelationshipState?> FindRelationshipStateAsync(Guid id, CancellationToken ct);
    Task<List<CardRelationshipDto>> ReadBlockersAsync(Guid id, CancellationToken ct);
    Task<List<CardRelationshipDto>> ReadBlockedCardsAsync(Guid id, CancellationToken ct);
    Task<Card> RequireRelatedCardAsync(Guid relatedId, CancellationToken ct);
    Task<bool> RelationshipExistsAsync(Guid cardId, Guid relatedId, CardRelationshipKind kind, CancellationToken ct);
    Task<Dictionary<Guid, string>> ReadIdentifiersAsync(IReadOnlyCollection<Guid> path, CancellationToken ct);
    void Add(CardRelationship row);
    void Remove(CardRelationship row);
    Task<CardRelationship?> FindBlockerAsync(Guid relationshipId, Guid cardId, CancellationToken ct);
    Task<List<CardBlockerEdge>> ReadBlockerEdgesAsync(IReadOnlyCollection<Guid> frontier, CancellationToken ct);
    Task<Card?> FindCardAsync(Guid id, CancellationToken ct);
    Task<Card?> FindCardForUpdateAsync(Guid id, CancellationToken ct);
    Task<string> NextIdentifierAsync(Guid boardId, CancellationToken ct);
    Task<Card?> FindPlacementNeighbourAsync(Guid neighbourId, CancellationToken ct);
    Task SaveCardWriteAsync(Card card, CancellationToken ct);
    Task<List<Card>> ReadOtherQueuedCardsAsync(Guid agentId, Guid cardId, CancellationToken ct);
}

public sealed record CardReadFilter(string? QueryText, bool IncludeArchived, DateTime? UpdatedSince, CardStatus? Status, Guid? BoardId);
public sealed record CardStamp(Guid Id, DateTime UpdatedAt);
/// <summary>Keyset cursor: the last row of the previous page, with its search rank (0 for lists).</summary>
public sealed record CardPageCursor(Guid Id, DateTime UpdatedAt, int Rank);
public sealed record RankedCard(Card Card, int Rank)
{
    public Guid Id => Card.Id;
}
public sealed record CardRevisionPrivateNotes(string? PrivateNotes);
public sealed record CardRelationshipState(CardStatus Status, DateTime? ArchivedAt);
public sealed record CardBlockerEdge(Guid CardId, Guid RelatedCardId);
