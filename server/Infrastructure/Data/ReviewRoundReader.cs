using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9: <see cref="IReviewRoundReader"/> over the caller's <see cref="AppDbContext"/>.</summary>
public sealed class ReviewRoundReader(AppDbContext db) : IReviewRoundReader
{
    public async Task<IReadOnlyList<Guid>> CompletedReviewIdsAsync(Guid cardId, CancellationToken ct) =>
        await db.AgentTasks.AsNoTracking().TagWith(ReviewRoundQuery.Tag)
            .Where(t => t.CardId == cardId && t.Role == AgentTaskRole.Review && t.Status == AgentTaskStatus.Succeeded)
            .OrderBy(t => t.CreatedAt)
            .Select(t => t.Id)
            .ToListAsync(ct);
}
