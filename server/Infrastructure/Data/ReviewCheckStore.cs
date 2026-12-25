using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #202: <see cref="IReviewCheckStore"/> over the context; the scope filter is a subquery inside each statement.</summary>
public sealed class ReviewCheckStore(AppDbContext db) : IReviewCheckStore
{
    private IQueryable<Guid> RunIds(ReviewRunScope scope, ReviewCheckRunKinds kinds)
    {
        // GitHub #366: live runs and eval or dry runs are read apart, so an eval variant's runs never stand in for the instance's.
        var runs = kinds == ReviewCheckRunKinds.Live
            ? db.ReviewRuns.Where(run => !run.DryRun && run.EvalId == null)
            : db.ReviewRuns.Where(run => run.DryRun || run.EvalId != null);
        if (scope.RepositoryKeys is { } grants)
        {
            var keys = grants.ToArray();
            runs = runs.Where(run => run.Subject.Host == ReviewHost.GitHub && run.Subject.ProviderRepositoryKey != null
                && keys.Contains(run.Subject.ProviderRepositoryKey));
        }

        return runs.Select(run => run.Id);
    }

    public Task<List<ReviewCheckFindingRow>> FindingsAsync(ReviewRunScope scope, string checkId, DateTime since, int take, ReviewCheckRunKinds kinds,
        CancellationToken ct)
    {
        var runIds = RunIds(scope, kinds);
        return db.ReviewFindings.AsNoTracking()
            .Where(f => f.CheckId == checkId && f.CreatedAt >= since && runIds.Contains(f.RunId))
            .OrderByDescending(f => f.CreatedAt).Take(take)
            .Select(f => new ReviewCheckFindingRow(f.RunId, f.Key, f.Title, f.Severity, f.Status, f.CreatedAt, f.ReactionsJson))
            .ToListAsync(ct);
    }

    // GitHub #213: OutputJson is jsonb, so a string Contains became "jsonb LIKE jsonb", which PostgreSQL rejects; match by containment.
    public Task<List<ReviewCheckOutputRow>> OutputsContainingAsync(ReviewRunScope scope, string contained, DateTime since, int take,
        ReviewCheckRunKinds kinds, CancellationToken ct)
    {
        var runIds = RunIds(scope, kinds);
        return db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => n.ItemKey == null && n.OutputJson != null && n.StartedAt >= since && runIds.Contains(n.RunId)
                && EF.Functions.JsonContains(n.OutputJson, contained))
            .OrderByDescending(n => n.StartedAt).Take(take)
            .Select(n => new ReviewCheckOutputRow(n.RunId, n.Iteration, n.Sequence, n.StartedAt, n.OutputJson!))
            .ToListAsync(ct);
    }
}
