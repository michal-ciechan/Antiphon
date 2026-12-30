using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class TrackerBidirectionalSyncStore(AppDbContext db) : ITrackerBidirectionalSyncStore
{
    public Task<List<Board>> LoadTrackedBoardsAsync(Guid? boardId, CancellationToken ct)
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

    public Task LoadCardsAsync(Board board, CancellationToken ct) =>
        db.Entry(board).Collection(b => b.Cards).Query()
            .Include(c => c.ExternalIssueRef)
            .Include(c => c.BoardColumn)
            .Include(c => c.Revisions)
            .LoadAsync(ct);

    public Task<CardComment?> FindCommentAsync(Guid commentId, CancellationToken ct) =>
        db.CardComments.FirstOrDefaultAsync(c => c.Id == commentId, ct);

    public Task<bool> ContentEditRevisionExistsAsync(Guid revisionId, Guid cardId, CancellationToken ct) =>
        db.CardRevisions.AnyAsync(r => r.Id == revisionId
            && r.CardId == cardId
            && r.Kind == CardRevisionKind.ContentEdit, ct);

    public Task<bool> ExternalCommentExistsAsync(string externalCommentId, CancellationToken ct) =>
        db.CardComments.AnyAsync(c => c.ExternalCommentId == externalCommentId, ct);

    public void AddComment(CardComment comment) => db.CardComments.Add(comment);

    public Task<List<CardComment>> LoadPendingOutboundCommentsAsync(Guid cardId, CancellationToken ct) =>
        db.CardComments
            .Where(c => c.CardId == cardId
                        && c.Origin == CardCommentOrigin.Antiphon
                        && c.ExternalCommentId == null
                        && c.SyncedAt == null)
            .OrderBy(c => c.CreatedAt)
            .ToListAsync(ct);

    public void AddExternalIssueRef(ExternalIssueRef issueRef) => db.ExternalIssueRefs.Add(issueRef);

    public Task<HashSet<Guid>> ReadIssueCreationAttemptsAsync(Guid[] cardIds, CancellationToken ct) =>
        db.AuditRecords
            .Where(a => a.EventType == AuditEventType.TrackerIssueCreationAttempt && cardIds.Contains(a.Id))
            .Select(a => a.Id)
            .ToHashSetAsync(ct);

    public void AddIssueCreationAttempt(Card card, DateTime utcNow) =>
        db.AuditRecords.Add(new AuditRecord
        {
            // The card ID is the claim's primary key, so only one writer can commit it.
            Id = card.Id,
            EventType = AuditEventType.TrackerIssueCreationAttempt,
            Summary = $"GitHub issue creation attempted for {card.Identifier}",
            CreatedAt = utcNow
        });

    public async Task<bool> ReleaseIssueCreationAttemptAsync(Guid cardId, DateTime before, CancellationToken ct) =>
        await db.AuditRecords
            .Where(a => a.Id == cardId && a.EventType == AuditEventType.TrackerIssueCreationAttempt && a.CreatedAt < before)
            .ExecuteDeleteAsync(ct) == 1;

    public Task<List<Card>> ReadOtherQueuedCardsAsync(Guid agentId, Guid cardId, CancellationToken ct) =>
        OrchestratorStore.ReadOtherQueuedCardsAsync(db, agentId, cardId, ct);
}
