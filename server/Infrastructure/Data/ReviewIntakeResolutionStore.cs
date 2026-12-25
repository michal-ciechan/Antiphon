using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9, round (d): <see cref="IReviewIntakeResolutionStore"/>, the service's queries with their captured names.</summary>
public sealed class ReviewIntakeResolutionStore(AppDbContext db) : IReviewIntakeResolutionStore
{
    public Task<List<ReviewIntakeKnownRun>> RecentRunsAsync(int limit, CancellationToken ct) =>
        db.ReviewRuns.AsNoTracking()
            .OrderByDescending(r => r.UpdatedAt)
            .Take(limit)
            .Select(r => new ReviewIntakeKnownRun(r.Subject.Host, r.Subject.Repo, r.Subject.PrNumber, r.Subject.Title, r.Subject.HeadRef, r.Subject.AuthorLogin))
            .ToListAsync(ct);

    public Task<List<string>> KnownReposAsync(CancellationToken ct) =>
        db.ReviewSubjects.AsNoTracking()
            .Where(s => s.Host == ReviewHost.GitHub)
            .Select(s => s.Repo)
            .Distinct()
            .OrderBy(r => r)
            .Take(IReviewIntakeResolutionStore.MaxKnownRepos)
            .ToListAsync(ct);

    public async Task<Guid?> FindRunAsync(ReviewIntakeChange change, string repo, CancellationToken ct)
    {
        var runs = db.ReviewRuns.AsNoTracking()
            .Where(r => r.Subject.Host == change.Host && EF.Functions.ILike(r.Subject.Repo, repo, "\\"));
        if (change.Host == ReviewHost.GitHub)
            runs = runs.Where(r => r.Subject.PrNumber == change.PrNumber);
        else if (change.HeadSha is { Length: > 0 } head)
            runs = runs.Where(r => r.Subject.HeadSha == head);
        else
            return null;
        return await runs.OrderByDescending(r => r.UpdatedAt).Select(r => (Guid?)r.Id).FirstOrDefaultAsync(ct);
    }
}
