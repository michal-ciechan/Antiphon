using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CardWorkTransitionStore(AppDbContext db) : ICardWorkTransitionStore
{
    internal static IQueryable<AgentTask> BoundTasks(AppDbContext db) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.CardId != null)
            .Where(AgentTaskRoles.NotSpecialist)
            .Where(t => !db.GitHubReviewPickups.Any(p => p.TaskId == t.Id));

    public Task<List<CardWorkTransitionCandidateRow>> ListCandidatesAsync(CancellationToken ct)
    {
        var bound = BoundTasks(db);
        return db.Cards.AsNoTracking()
            .Where(c => c.ArchivedAt == null && c.OwnerSessionId == null
                && (c.Status == CardStatus.Backlog || c.Status == CardStatus.InProgress || c.Status == CardStatus.Review)
                && bound.Any(t => t.CardId == c.Id))
            .Select(c => new CardWorkTransitionCandidateRow(c.Id, c.Identifier, c.Status, c.UpdatedAt)
                { ConcurrencyToken = c.ConcurrencyToken })
            .ToListAsync(ct);
    }

    internal static IQueryable<CardWorkTransitionTaskRow> Evidence(IQueryable<AgentTask> tasks) =>
        tasks.Select(t => new CardWorkTransitionTaskRow(t.Id, t.CardId!.Value, t.Role, t.ModelLevel,
            t.Status, t.DispatchedAt, t.CompletedAt));

    public Task<List<CardWorkTransitionTaskRow>> ListBoundTasksAsync(List<Guid> cardIds, CancellationToken ct) =>
        Evidence(BoundTasks(db).Where(t => cardIds.Contains(t.CardId!.Value))).ToListAsync(ct);

    public async Task<List<CardWorkTransitionRevisionRow>> ListMoveRevisionsAsync(List<Guid> cardIds, CancellationToken ct)
    {
        var rows = await db.CardRevisions.AsNoTracking()
            .Where(r => cardIds.Contains(r.CardId)
                && (r.Kind == CardRevisionKind.Move || r.Kind == CardRevisionKind.Reopen))
            .Select(r => new { r.CardId, r.CreatedAt })
            .ToListAsync(ct);
        return rows.Select(r => new CardWorkTransitionRevisionRow(r.CardId, r.CreatedAt)).ToList();
    }
}
