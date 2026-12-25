using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AwayDigestProjectionStore(AppDbContext db) : IAwayDigestProjectionStore
{
    public Task<List<AgentTask>> ListRootTasksAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.ParentTaskId == null)
            .Where(AgentTaskRoles.NotSpecialist)
            .ToListAsync(ct);

    public Task<List<AgentTask>> ListFamilyAsync(List<Guid> rootIds, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => rootIds.Contains(t.RootTaskId)).ToListAsync(ct);

    public Task<List<AwayDigestCardDto>> ListCompletedCardsAsync(DateTime sinceUtc, DateTime untilUtc, CancellationToken ct) =>
        db.Cards.AsNoTracking()
            .Where(c => c.CompletedAt != null && c.CompletedAt > sinceUtc && c.CompletedAt <= untilUtc)
            .Select(c => new AwayDigestCardDto(c.Identifier, c.Title, c.CompletedAt!.Value, null, false)).ToListAsync(ct);

    public Task<List<CardRevision>> ListReviewMovesAsync(DateTime sinceUtc, DateTime untilUtc, CancellationToken ct) =>
        db.CardRevisions.AsNoTracking()
            .Where(r => r.Kind == CardRevisionKind.Move && r.ToStatus == CardStatus.Review && r.CreatedAt > sinceUtc && r.CreatedAt <= untilUtc)
            .Include(r => r.Card).ToListAsync(ct);
}
