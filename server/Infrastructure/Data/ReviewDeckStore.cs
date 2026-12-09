using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #217: the <c>ReviewDecks</c> table.</summary>
public sealed class ReviewDeckStore(AppDbContext db) : IReviewDeckStore
{
    public async Task AddAsync(ReviewDeck deck, CancellationToken ct)
    {
        db.ReviewDecks.Add(deck);
        await db.SaveChangesAsync(ct);
    }

    public Task<ReviewDeck?> FindAsync(Guid id, CancellationToken ct) =>
        db.ReviewDecks.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);

    public async Task<IReadOnlyList<ReviewDeckHeader>> ListAsync(Guid runId, string repo, int? prNumber, CancellationToken ct) =>
        await db.ReviewDecks.AsNoTracking()
            .Where(d => d.RunId == runId || prNumber != null && d.Repo == repo && d.PrNumber == prNumber)
            .OrderByDescending(d => d.CreatedAt)
            .Take(200)
            .Select(d => new ReviewDeckHeader(d.Id, d.RunId, d.Repo, d.PrNumber, d.HeadSha, d.Iteration, d.Kind, d.Title, d.FocusFile, d.Source,
                d.CreatedBy, d.Slides, d.Model, d.CostUsd, d.CreatedAt))
            .ToListAsync(ct);
}
