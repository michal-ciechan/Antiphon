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
        await Headers(db.ReviewDecks.AsNoTracking()
            .Where(d => d.RunId == runId || prNumber != null && d.Repo == repo && d.PrNumber == prNumber)
            .OrderByDescending(d => d.CreatedAt)
            .Take(200))
            .ToListAsync(ct);

    public async Task<IReadOnlyList<ReviewDeckHeader>> FindCachedAsync(Guid runId, string repo, int? prNumber, string headSha, string kind,
        string promptVersion, CancellationToken ct) =>
        await Headers(db.ReviewDecks.AsNoTracking()
            .Where(d => d.HeadSha == headSha && d.Kind == kind && d.PromptVersion == promptVersion)
            .Where(d => d.RunId == runId || prNumber != null && d.Repo == repo && d.PrNumber == prNumber)
            .OrderByDescending(d => d.CreatedAt)
            .Take(20))
            .ToListAsync(ct);

    public async Task UpdateSlidesAsync(Guid id, string storyJson, string slideVersionsJson, decimal regenerationCostUsd, CancellationToken ct)
    {
        var deck = await db.ReviewDecks.FirstOrDefaultAsync(d => d.Id == id, ct)
            ?? throw new InvalidOperationException($"Review deck {id} is gone.");
        deck.StoryJson = storyJson;
        deck.SlideVersionsJson = slideVersionsJson;
        deck.RegenerationCostUsd = regenerationCostUsd;
        await db.SaveChangesAsync(ct);
    }

    public async Task<decimal?> RecentCostAsync(string repo, CancellationToken ct)
    {
        var costs = await db.ReviewDecks.AsNoTracking().Where(d => d.Repo == repo && d.CostUsd > 0)
            .OrderByDescending(d => d.CreatedAt).Take(10).Select(d => d.CostUsd).ToListAsync(ct);
        return costs.Count == 0 ? null : Math.Round(costs.Average(), 6);
    }

    private static IQueryable<ReviewDeckHeader> Headers(IQueryable<ReviewDeck> decks) =>
        decks.Select(d => new ReviewDeckHeader(d.Id, d.RunId, d.Repo, d.PrNumber, d.HeadSha, d.Iteration, d.Kind, d.Title, d.FocusFile, d.Source,
            d.CreatedBy, d.Slides, d.Model, d.CostUsd, d.CreatedAt, d.PromptVersion, d.InputTokens, d.OutputTokens, d.RegenerationCostUsd));
}

/// <summary>GitHub #218: the <c>ReviewUserPreferences</c> table.</summary>
public sealed class ReviewUserPreferenceStore(AppDbContext db) : IReviewUserPreferenceStore
{
    public Task<ReviewUserPreference?> FindAsync(string login, CancellationToken ct) =>
        db.ReviewUserPreferences.AsNoTracking().FirstOrDefaultAsync(p => p.Login == login, ct);

    public async Task<ReviewUserPreference> SetDeckGenerationAsync(string login, string? deckGeneration, DateTime now, CancellationToken ct)
    {
        var row = await db.ReviewUserPreferences.FirstOrDefaultAsync(p => p.Login == login, ct);
        if (row is null)
        {
            row = new ReviewUserPreference { Login = login };
            db.ReviewUserPreferences.Add(row);
        }

        row.DeckGeneration = deckGeneration;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return row;
    }
}
