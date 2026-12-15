using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #172: <see cref="IReviewContextReadStore"/> over the caller's <see cref="AppDbContext"/>.</summary>
public sealed class ReviewContextReadStore(AppDbContext db) : IReviewContextReadStore
{
    /// <summary>The most recent rows of a repo the history reads, so a busy repo's history stays a bounded query.</summary>
    public const int MaxHistoryRows = 5_000;

    public async Task ReplaceAsync(Guid runId, int iteration, IReadOnlyList<ReviewContextRead> rows, CancellationToken ct)
    {
        await db.ReviewContextReads.Where(r => r.RunId == runId && r.Iteration == iteration).ExecuteDeleteAsync(ct);
        db.ReviewContextReads.AddRange(rows);
    }

    public async Task ReplaceLookupsAsync(Guid runId, int iteration, IReadOnlyList<ReviewContextLookup> rows, CancellationToken ct)
    {
        await db.ReviewContextLookups.Where(r => r.RunId == runId && r.Iteration == iteration).ExecuteDeleteAsync(ct);
        db.ReviewContextLookups.AddRange(rows);
    }

    public async Task<IReadOnlyList<ReviewContextLookup>> LookupsAsync(Guid runId, CancellationToken ct) =>
        await db.ReviewContextLookups.AsNoTracking().Where(r => r.RunId == runId)
            .OrderBy(r => r.Iteration).ThenBy(r => r.GroupKey).ThenBy(r => r.Sequence).ToListAsync(ct);

    public async Task<IReadOnlyList<ReviewContextReadHistory>> MissedAsync(string repo, Guid runId, int iteration, int limit,
        CancellationToken ct)
    {
        if (limit <= 0)
            return [];
        var rows = await db.ReviewContextReads.AsNoTracking()
            .Where(r => r.Repo == repo && !r.InPack && (r.RunId != runId || r.Iteration < iteration))
            .OrderByDescending(r => r.CreatedAt).Take(MaxHistoryRows)
            .ToListAsync(ct);
        return Missed(rows, runId, iteration, limit);
    }

    /// <summary>
    /// The history <see cref="MissedAsync"/> returns, from rows already read: rows the pack did not hold, before this run
    /// iteration, by path (most runs, then most reads, then path), at most <paramref name="limit"/>.
    /// </summary>
    public static IReadOnlyList<ReviewContextReadHistory> Missed(IEnumerable<ReviewContextRead> rows, Guid runId, int iteration, int limit) =>
        rows.Where(r => !r.InPack && (r.RunId != runId || r.Iteration < iteration))
            .GroupBy(r => r.Path, StringComparer.Ordinal)
            .Select(g => new ReviewContextReadHistory(g.Key, g.Select(r => r.RunId).Distinct().Count(), g.Sum(r => r.Reads + r.Greps),
                g.MaxBy(r => r.CreatedAt)!.PlanDecision))
            .OrderByDescending(h => h.Runs).ThenByDescending(h => h.Reads).ThenBy(h => h.Path, StringComparer.Ordinal)
            .Take(Math.Max(0, limit)).ToList();

    public async Task<IReadOnlyList<ReviewContextRead>> ForRunsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct) =>
        runIds.Count == 0 ? [] : await db.ReviewContextReads.AsNoTracking().Where(r => runIds.Contains(r.RunId)).ToListAsync(ct);

    public async Task<IReadOnlyList<ReviewPrefixCacheOutput>> PrefixCacheOutputsAsync(string repo, Guid runId, int iteration, int runs,
        CancellationToken ct)
    {
        // The newest earlier runs of the repo first (by their start), so the read stays bounded to their executions.
        List<Guid> earlier = runs <= 0
            ? []
            : await db.ReviewRuns.AsNoTracking().Where(r => r.Subject.Repo == repo && r.Id != runId)
                .OrderByDescending(r => r.StartedAt).Select(r => r.Id).Take(runs).ToListAsync(ct);
        return await db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => (earlier.Contains(n.RunId) || (n.RunId == runId && n.Iteration < iteration))
                && n.ItemKey != null && n.OutputJson != null && EF.Functions.JsonExists(n.OutputJson, "prefixCache"))
            .OrderBy(n => n.RunId).ThenBy(n => n.Iteration).ThenBy(n => n.Sequence)
            .Select(n => new ReviewPrefixCacheOutput(n.RunId, n.Iteration, n.Sequence, n.OutputJson!))
            .ToListAsync(ct);
    }
}
