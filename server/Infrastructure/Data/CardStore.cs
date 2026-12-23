using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CardStore(AppDbContext db) : ICardStore
{
    public Task<List<CardWorkTransitionTaskRow>> ReadTransitionTasksAsync(Guid cardId, CancellationToken ct) =>
        CardWorkTransitionStore.Evidence(CardWorkTransitionStore.BoundTasks(db).Where(t => t.CardId == cardId))
            .ToListAsync(ct);

    public Task<Board?> FindBoardForCreationAsync(Guid boardId, CancellationToken ct) =>
        db.Boards
            .Include(b => b.Columns)
            .Include(b => b.Cards)
            .FirstOrDefaultAsync(b => b.Id == boardId, ct);

    public void Add(Card card) => db.Cards.Add(card);

    public Task<Dictionary<Guid, List<CardBlockerSummaryDto>>> LoadBlockersAsync(IReadOnlyCollection<Guid> cardIds, CancellationToken ct) =>
        CardBlockerSummaries.LoadAsync(db, cardIds, ct);

    private IQueryable<Card> MatchingCards(CardReadFilter filter)
    {
        IQueryable<Card> query = CardReadQuery.Create(db, filter.QueryText);
        if (!filter.IncludeArchived)
            query = query.Where(card => card.ArchivedAt == null);
        if (filter.UpdatedSince is DateTime since)
            query = query.Where(card => card.UpdatedAt >= since);
        if (filter.Status is CardStatus requestedStatus)
            query = query.Where(card => card.Status == requestedStatus);
        if (filter.BoardId is Guid requestedBoardId)
            query = query.Where(card => card.BoardId == requestedBoardId);

        return query;
    }

    public IAsyncEnumerable<CardStamp> StreamStamps(CardReadFilter filter) =>
        MatchingCards(filter).OrderBy(card => card.Id)
            .Select(card => new CardStamp(card.Id, card.UpdatedAt)).AsAsyncEnumerable();

    public async Task<List<RankedCard>> ReadPageAsync(CardReadFilter filter, CardPageCursor? after, int limit, CancellationToken ct)
    {
        if (filter.QueryText is { } queryText)
            return await ReadRankedPageAsync(filter, CardSearchTerms.Parse(queryText), after, limit, ct);

        var pageQuery = MatchingCards(filter);
        if (after is { } cursor)
            pageQuery = pageQuery.Where(card => card.UpdatedAt < cursor.UpdatedAt ||
                (card.UpdatedAt == cursor.UpdatedAt && card.Id.CompareTo(cursor.Id) > 0));
        var cards = await WithPageIncludes(pageQuery)
            .OrderByDescending(card => card.UpdatedAt)
            .ThenBy(card => card.Id)
            .Take(limit)
            .ToListAsync(ct);
        return cards.Select(card => new RankedCard(card, 0)).ToList();
    }

    /// <summary>
    /// Search pages order by relevance (<see cref="CardReadQuery.Rank"/>), then newest first. The
    /// page is chosen on a narrow ranked projection, then the full cards are loaded by id inside the
    /// same snapshot and put back in page order.
    /// </summary>
    private async Task<List<RankedCard>> ReadRankedPageAsync(CardReadFilter filter, CardSearchTerms terms,
        CardPageCursor? after, int limit, CancellationToken ct)
    {
        var ranked = CardReadQuery.Rank(MatchingCards(filter), terms);
        if (after is { } cursor)
            ranked = ranked.Where(row => row.Rank > cursor.Rank ||
                (row.Rank == cursor.Rank && (row.UpdatedAt < cursor.UpdatedAt ||
                    (row.UpdatedAt == cursor.UpdatedAt && row.Id.CompareTo(cursor.Id) > 0))));
        var page = await ranked
            .OrderBy(row => row.Rank)
            .ThenByDescending(row => row.UpdatedAt)
            .ThenBy(row => row.Id)
            .Take(limit)
            .ToListAsync(ct);
        if (page.Count == 0)
            return [];
        var ids = page.Select(row => row.Id).ToList();
        var cards = await WithPageIncludes(db.Cards.AsNoTracking().Where(card => ids.Contains(card.Id)))
            .ToDictionaryAsync(card => card.Id, ct);
        return page.Select(row => new RankedCard(cards[row.Id], row.Rank)).ToList();
    }

    private static IQueryable<Card> WithPageIncludes(IQueryable<Card> query) => query
        .Include(card => card.AssignedAgent)
        .Include(card => card.ActiveWorkflowRun)!.ThenInclude(run => run!.CurrentStage)
        .Include(card => card.ExternalIssueRef);

    public Task<bool> CardExistsAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.AsNoTracking().AnyAsync(c => c.Id == cardId, ct);

    public Task<CardScopeResult> ResolveIdentifierAsync(string canonical, CardScopeContext scope, CancellationToken ct) =>
        CardIdentifierScope.ResolveAsync(db, canonical, scope, ct);

    public Task<List<Guid>> FindForeignIdentifierAsync(string raw, Guid? explicitBoardId, CancellationToken ct)
    {
        var lowered = raw.ToLowerInvariant();
        IQueryable<Card> query = db.Cards.AsNoTracking()
            .Where(c => c.Identifier == raw || c.Identifier.ToLower() == lowered);
        query = query.Union(
            db.Cards.AsNoTracking()
                .Where(c => c.ExternalIssueRef != null
                    && (c.ExternalIssueRef.ExternalKey == raw
                        || c.ExternalIssueRef.ExternalKey.ToLower() == lowered)));
        if (explicitBoardId is Guid boardId)
            query = query.Where(c => c.BoardId == boardId);

        return query
            .Select(c => c.Id)
            .Distinct()
            .Take(2)
            .ToListAsync(ct);
    }

    public async Task<List<CardTicketPeople>> TicketPeopleAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var upper = keys.Select(k => k.ToUpperInvariant()).Distinct().ToList();
        if (upper.Count == 0)
            return [];
        var rows = await db.Cards.AsNoTracking()
            .Where(c => upper.Contains(c.Identifier.ToUpper())
                || (c.ExternalIssueRef != null && upper.Contains(c.ExternalIssueRef.ExternalKey.ToUpper())))
            .Select(c => new { c.Id, c.Identifier, External = c.ExternalIssueRef != null ? c.ExternalIssueRef.ExternalKey : null, c.OwnerLogin, c.CreatedByLogin })
            .ToListAsync(ct);
        return upper
            .Select(key => rows.Where(r => r.Identifier.ToUpperInvariant() == key || r.External?.ToUpperInvariant() == key)
                .DistinctBy(r => r.Id).ToList() is [var only] ? new CardTicketPeople(key, only.OwnerLogin, only.CreatedByLogin) : null)
            .OfType<CardTicketPeople>()
            .ToList();
    }

    public Task<string?> FindBoardNameAsync(Guid boardId, CancellationToken ct) =>
        db.Boards.AsNoTracking()
                .Where(b => b.Id == boardId)
                .Select(b => (string?)b.Name)
                .FirstOrDefaultAsync(ct);

    public Task<BoardColumn?> FindColumnAsync(Guid columnId, CancellationToken ct) =>
        db.BoardColumns
            .FirstOrDefaultAsync(c => c.Id == columnId, ct);

    public Task ReloadAsync(Card card, CancellationToken ct) => db.Entry(card).ReloadAsync(ct);

    public Task<List<Card>> ReadActiveColumnCardsAsync(Guid columnId, CancellationToken ct) =>
        db.Cards
            .Where(c => c.BoardColumnId == columnId && c.ArchivedAt == null)
            .ToListAsync(ct);

    public Task<bool> BoardExistsAsync(Guid boardId, CancellationToken ct) =>
        db.Boards.AnyAsync(b => b.Id == boardId, ct);

    public Task<List<Card>> ReadActiveBoardCardsAsync(Guid boardId, CancellationToken ct) =>
        db.Cards
            .Where(c => c.BoardId == boardId && c.ArchivedAt == null)
            .ToListAsync(ct);

    public async Task SaveBoardOrderAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new ConflictException("Board card order was modified by another operation.", ex);
        }
    }

    public Task<Card?> FindTrackedCardAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.FirstOrDefaultAsync(c => c.Id == cardId, ct);

    public Task<bool> HasLiveSessionAsync(Guid ownerSessionId, CancellationToken ct) =>
        db.AgentSessions.AnyAsync(
                s => s.Id == ownerSessionId
                    && (s.Status == SessionStatus.Starting || s.Status == SessionStatus.Running),
                ct);

    public Task<bool> HasActiveWorkflowRunAsync(Guid runId, CancellationToken ct) =>
        db.CardWorkflowRuns.AnyAsync(
                r => r.Id == runId
                    && r.Status != CardWorkflowRunStatus.Completed
                    && r.Status != CardWorkflowRunStatus.Failed
                    && r.Status != CardWorkflowRunStatus.Canceled,
                ct);

    public Task<List<Guid>> ReadTaskIdsAsync(Guid cardId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.CardId == cardId).Select(t => t.Id).ToListAsync(ct);

    public object ContextIdentity => db;

    public Task<CardCompletionReceipt?> FindCompletionReceiptAsync(Guid cardId, Guid acceptanceId, CancellationToken ct) =>
        db.CardCompletionReceipts.AsNoTracking()
            .SingleOrDefaultAsync(r => r.CardId == cardId && r.AcceptanceId == acceptanceId, ct);

    public Task<CardCompletionAcceptance?> ReadLatestAcceptanceAsync(Guid cardId, CancellationToken ct) =>
        new CardCompletionAcceptanceStore(db).ReadLatestAsync(cardId, ct);

    public void Add(CardRevision revision) => db.CardRevisions.Add(revision);

    public async Task<CardWorkflowRun> ReloadWorkflowAsync(Guid runId, CancellationToken ct)
    {
        var run = await db.CardWorkflowRuns.SingleAsync(r => r.Id == runId, ct);
        await db.Entry(run).ReloadAsync(ct);
        return run;
    }

    public void Add(CardCompletionReceipt receipt) => db.CardCompletionReceipts.Add(receipt);

    public Task<CardPrivateNotesDto?> FindPrivateNotesAsync(Guid id, CancellationToken ct) =>
        db.Cards.AsNoTracking().Where(c => c.Id == id)
            .Select(c => new CardPrivateNotesDto(c.Id, c.PrivateNotes, c.ConcurrencyToken, null)).FirstOrDefaultAsync(ct);

    public Task<CardRevisionPrivateNotes?> FindRevisionPrivateNotesAsync(Guid id, int revisionNumber, CancellationToken ct) =>
        db.CardRevisions.AsNoTracking().Where(r => r.CardId == id
            && r.RevisionNumber == revisionNumber && r.Kind == CardRevisionKind.ContentEdit)
            .Select(r => new CardRevisionPrivateNotes(r.PrivateNotes)).FirstOrDefaultAsync(ct);

    public Task<bool> TrackedCardExistsAsync(Guid id, CancellationToken ct) => db.Cards.AnyAsync(c => c.Id == id, ct);

    public Task<List<CardRevision>> ReadRevisionsAsync(Guid id, CancellationToken ct) =>
        db.CardRevisions
            .AsNoTracking()
            .Where(r => r.CardId == id)
            .OrderByDescending(r => r.RevisionNumber)
            .ToListAsync(ct);

    public Task<CardRelationshipState?> FindRelationshipStateAsync(Guid id, CancellationToken ct) =>
        db.Cards.AsNoTracking().Where(c => c.Id == id)
            .Select(c => new CardRelationshipState(c.Status, c.ArchivedAt)).FirstOrDefaultAsync(ct);

    public Task<List<CardRelationshipDto>> ReadBlockersAsync(Guid id, CancellationToken ct) =>
        db.CardRelationships.AsNoTracking()
            .Where(r => r.CardId == id)
            .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .Select(r => new CardRelationshipDto(
                r.Id, r.Kind, r.CardId, r.RelatedCardId, r.RelatedCard.Identifier, r.RelatedCard.Title,
                r.RelatedCard.BoardId, r.RelatedCard.Status, r.RelatedCard.ArchivedAt, false,
                r.Reason, r.CreatedBy, r.CreatedAt))
            .ToListAsync(ct);

    public Task<List<CardRelationshipDto>> ReadBlockedCardsAsync(Guid id, CancellationToken ct) =>
        db.CardRelationships.AsNoTracking()
            .Where(r => r.RelatedCardId == id)
            .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .Select(r => new CardRelationshipDto(
                r.Id, r.Kind, r.CardId, r.CardId, r.Card.Identifier, r.Card.Title,
                r.Card.BoardId, r.Card.Status, r.Card.ArchivedAt, false,
                r.Reason, r.CreatedBy, r.CreatedAt))
            .ToListAsync(ct);

    public Task<Card> RequireRelatedCardAsync(Guid relatedId, CancellationToken ct) =>
        db.Cards.AsNoTracking().FirstAsync(c => c.Id == relatedId, ct);

    public Task<bool> RelationshipExistsAsync(Guid cardId, Guid relatedId, CardRelationshipKind kind, CancellationToken ct) =>
        db.CardRelationships.AnyAsync(
                r => r.CardId == cardId && r.RelatedCardId == relatedId && r.Kind == kind, ct);

    public Task<Dictionary<Guid, string>> ReadIdentifiersAsync(IReadOnlyCollection<Guid> path, CancellationToken ct) =>
        db.Cards.AsNoTracking().Where(c => path.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, c => c.Identifier, ct);

    public void Add(CardRelationship row) => db.CardRelationships.Add(row);

    public void Remove(CardRelationship row) => db.CardRelationships.Remove(row);

    public Task<CardRelationship?> FindBlockerAsync(Guid relationshipId, Guid cardId, CancellationToken ct) =>
        db.CardRelationships.Include(r => r.RelatedCard)
            .FirstOrDefaultAsync(r => r.Id == relationshipId && r.CardId == cardId
                && r.Kind == CardRelationshipKind.BlockedBy, ct);

    public Task<List<CardBlockerEdge>> ReadBlockerEdgesAsync(IReadOnlyCollection<Guid> frontier, CancellationToken ct) =>
        db.CardRelationships.AsNoTracking()
                .Where(r => frontier.Contains(r.CardId) && r.Kind == CardRelationshipKind.BlockedBy)
                .Select(r => new CardBlockerEdge(r.CardId, r.RelatedCardId))
                .ToListAsync(ct);

    public Task<Card?> FindCardAsync(Guid id, CancellationToken ct) =>
        db.Cards
            .AsNoTracking()
            .Include(c => c.AgentSessions)
            .Include(c => c.AssignedAgent)
            .Include(c => c.ActiveWorkflowRun)!.ThenInclude(r => r!.CurrentStage)
            .Include(c => c.ExternalIssueRef)
            .FirstOrDefaultAsync(c => c.Id == id, ct);

    public Task<Card?> FindCardForUpdateAsync(Guid id, CancellationToken ct) =>
        db.Cards
            .Include(c => c.Board).ThenInclude(b => b.Columns)
            .Include(c => c.Board).ThenInclude(b => b.WorkflowDefinitions)
            .Include(c => c.BoardColumn)
            .Include(c => c.AgentSessions)
            .Include(c => c.AssignedAgent)
            .Include(c => c.ActiveWorkflowRun)!.ThenInclude(r => r!.CurrentStage)
            .Include(c => c.ExternalIssueRef)
            .FirstOrDefaultAsync(c => c.Id == id, ct);

    public async Task<string> NextIdentifierAsync(Guid boardId, CancellationToken ct)
    {
        var allocator = await CardIdentifierAllocator.ForBoardAsync(new CardIdentifierReader(db), boardId, ct);
        return allocator.Next();
    }

    public Task<Card?> FindPlacementNeighbourAsync(Guid neighbourId, CancellationToken ct) =>
        db.Cards.AsNoTracking().FirstOrDefaultAsync(c => c.Id == neighbourId, ct);

    private const string RevisionNumberConstraint = "IX_CardRevisions_CardId_RevisionNumber";

    public async Task SaveCardWriteAsync(Card card, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new ConflictException($"Card '{card.Identifier}' was modified by another operation.", ex);
        }
        catch (DbUpdateException ex) when (IsDuplicateRevisionNumber(ex))
        {
            throw new ConflictException(
                $"Card '{card.Identifier}' was modified by another operation "
                + $"(duplicate value on {RevisionNumberConstraint}).",
                ex);
        }
    }

    private static bool IsDuplicateRevisionNumber(DbUpdateException ex) =>
        ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: RevisionNumberConstraint
        };

    public Task<List<Card>> ReadOtherQueuedCardsAsync(Guid agentId, Guid cardId, CancellationToken ct) =>
        OrchestratorStore.ReadOtherQueuedCardsAsync(db, agentId, cardId, ct);
}
