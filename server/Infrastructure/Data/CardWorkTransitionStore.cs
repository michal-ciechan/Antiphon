using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CardWorkTransitionStore(AppDbContext db) : ICardWorkTransitionStore
{
    public async Task<List<CardWorkTransitionCandidateRow>> ListCandidatesAsync(CancellationToken ct)
    {
        // Cards with no bound task are never loaded: the join IS the candidate set.
        var rows = await db.Cards.AsNoTracking()
            .Where(c => c.ArchivedAt == null
                && c.OwnerSessionId == null
                && (c.Status == CardStatus.Backlog
                    || c.Status == CardStatus.InProgress
                    || c.Status == CardStatus.Review)
                && db.AgentTasks.Where(AgentTaskRoles.NotSpecialist).Any(t => t.CardId == c.Id
                    && !db.GitHubReviewPickups.Any(p => p.TaskId == t.Id)))
            .Select(c => new { c.Id, c.Identifier, c.Status, c.UpdatedAt })
            .ToListAsync(ct);
        return rows.Select(c => new CardWorkTransitionCandidateRow(c.Id, c.Identifier, c.Status, c.UpdatedAt)).ToList();
    }

    public async Task<List<CardWorkTransitionTaskRow>> ListBoundTasksAsync(List<Guid> cardIds, CancellationToken ct)
    {
        var rows = await db.AgentTasks.AsNoTracking()
            .Where(t => t.CardId != null && cardIds.Contains(t.CardId!.Value))
            .Where(AgentTaskRoles.NotSpecialist)
            .Where(t => !db.GitHubReviewPickups.Any(p => p.TaskId == t.Id))
            .Select(t => new
            {
                t.Id,
                CardId = t.CardId!.Value,
                t.Role,
                t.ModelLevel,
                t.Status,
                t.DispatchedAt,
                t.CompletedAt,
            })
            .ToListAsync(ct);
        return rows.Select(t => new CardWorkTransitionTaskRow(
            t.Id, t.CardId, t.Role, t.ModelLevel, t.Status, t.DispatchedAt, t.CompletedAt)).ToList();
    }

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
