using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #202: <see cref="IReviewCheckStore"/> over the context; the scope filter is a subquery inside each statement.</summary>
public sealed class ReviewCheckStore(AppDbContext db) : IReviewCheckStore
{
    private IQueryable<Guid> RunIds(ReviewRunScope scope)
    {
        var runs = db.ReviewRuns.AsQueryable();
        if (scope.RepositoryKeys is { } grants)
        {
            var keys = grants.ToArray();
            runs = runs.Where(run => run.Subject.Host == ReviewHost.GitHub && run.Subject.ProviderRepositoryKey != null
                && keys.Contains(run.Subject.ProviderRepositoryKey));
        }

        return runs.Select(run => run.Id);
    }

    public Task<List<ReviewCheckFindingRow>> FindingsAsync(ReviewRunScope scope, string checkId, DateTime since, int take, CancellationToken ct)
    {
        var runIds = RunIds(scope);
        return db.ReviewFindings.AsNoTracking()
            .Where(f => f.CheckId == checkId && f.CreatedAt >= since && runIds.Contains(f.RunId))
            .OrderByDescending(f => f.CreatedAt).Take(take)
            .Select(f => new ReviewCheckFindingRow(f.RunId, f.Key, f.Title, f.Severity, f.Status, f.CreatedAt))
            .ToListAsync(ct);
    }

    public Task<List<ReviewCheckOutputRow>> OutputsContainingAsync(ReviewRunScope scope, IReadOnlyList<string> needles, DateTime since, int take,
        CancellationToken ct)
    {
        var runIds = RunIds(scope);
        IQueryable<ReviewNodeExecution> query = db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => n.ItemKey == null && n.OutputJson != null && n.StartedAt >= since && runIds.Contains(n.RunId));
        foreach (var needle in needles)
            query = query.Where(n => n.OutputJson!.Contains(needle));
        return query.OrderByDescending(n => n.StartedAt).Take(take)
            .Select(n => new ReviewCheckOutputRow(n.RunId, n.Iteration, n.Sequence, n.StartedAt, n.OutputJson!))
            .ToListAsync(ct);
    }
}
