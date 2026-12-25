using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ExternalTrackerSyncStore(AppDbContext db) : IExternalTrackerSyncStore
{
    public ICardIdentifierReader Identifiers { get; } = new CardIdentifierReader(db);

    public Task<List<Board>> ListTrackerBoardsAsync(Guid? boardId, CancellationToken ct)
    {
        var query = db.Boards
            .Include(b => b.Project)
            .Include(b => b.Columns)
            .Include(b => b.WorkflowDefinitions)
            .Where(b => b.TrackerKind != TrackerKind.Internal);
        if (boardId is Guid id)
            query = query.Where(b => b.Id == id);

        return query.ToListAsync(ct);
    }

    public Task<Dictionary<string, ExternalIssueRef>> MapRefsAsync(TrackerKind trackerKind, List<string> externalIds,
        CancellationToken ct) =>
        db.ExternalIssueRefs
            .Include(r => r.Card)
            .ThenInclude(c => c.BoardColumn)
            .Where(r => r.TrackerKind == trackerKind && externalIds.Contains(r.ExternalId))
            .ToDictionaryAsync(r => r.ExternalId, StringComparer.Ordinal, ct);

    public Task<bool> IsCardLinkedAsync(Guid cardId, CancellationToken ct) =>
        db.ExternalIssueRefs.AnyAsync(r => r.CardId == cardId, ct);

    public Task<Card?> FindBoardCardAsync(Guid cardId, Guid boardId, CancellationToken ct) =>
        db.Cards.FirstOrDefaultAsync(
            c => c.Id == cardId && c.BoardId == boardId, ct);

    public Task<List<ExternalIssueRef>> ListStaleRefsAsync(TrackerKind trackerKind, Guid boardId,
        HashSet<string> activeExternalIds, CancellationToken ct) =>
        db.ExternalIssueRefs
            .Include(r => r.Card)
            .ThenInclude(c => c.BoardColumn)
            .Where(r => r.TrackerKind == trackerKind
                && r.Card.BoardId == boardId
                && !activeExternalIds.Contains(r.ExternalId))
            .ToListAsync(ct);

    public Task<List<Card>> ReadOtherQueuedCardsAsync(Guid agentId, Guid cardId, CancellationToken ct) =>
        OrchestratorStore.ReadOtherQueuedCardsAsync(db, agentId, cardId, ct);

    public void AddCard(Card card) => db.Cards.Add(card);

    public void AddExternalIssueRef(ExternalIssueRef externalRef) => db.ExternalIssueRefs.Add(externalRef);

    public bool IsSaveFailure(Exception exception) => exception is DbUpdateException;

    public string DescribeSaveFailure(Exception exception) =>
        TranscriptBindingIncidentStore.DescribeDbFailure((DbUpdateException)exception);
}
