using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #172: <see cref="IReviewContextReadStore"/> over the caller's <see cref="AppDbContext"/>.</summary>
public sealed class ReviewContextReadStore(AppDbContext db) : IReviewContextReadStore
{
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

    public async Task ReplacePrefetchesAsync(Guid runId, int iteration, IReadOnlyList<ReviewContextPrefetch> rows, CancellationToken ct)
    {
        await db.ReviewContextPrefetches.Where(r => r.RunId == runId && r.Iteration == iteration).ExecuteDeleteAsync(ct);
        db.ReviewContextPrefetches.AddRange(rows);
    }

    public async Task<IReadOnlyList<ReviewContextPrefetch>> PrefetchesAsync(Guid runId, CancellationToken ct) =>
        await db.ReviewContextPrefetches.AsNoTracking().Where(r => r.RunId == runId)
            .OrderBy(r => r.Iteration).ThenBy(r => r.GroupKey).ThenBy(r => r.Path).ToListAsync(ct);

    public async Task<(IReadOnlyList<ReviewContextMapPrefetch> Rows, bool Truncated)> MapPrefetchesAsync(IReadOnlyCollection<string> repos,
        DateTime since, int max, CancellationToken ct)
    {
        var names = repos.ToList();
        var rows = await (
                from p in db.ReviewContextPrefetches.AsNoTracking()
                join run in db.ReviewRuns on p.RunId equals run.Id
                where names.Contains(p.Repo.ToLower()) && p.CreatedAt >= since
                orderby p.CreatedAt descending
                select new ReviewContextMapPrefetch(p.RunId, p.Iteration, p.GroupKey, p.Repo, run.Subject.PrNumber, p.Path, p.Used, p.CreatedAt))
            .Take(max + 1).ToListAsync(ct);
        return rows.Count > max ? (rows.Take(max).ToList(), true) : (rows, false);
    }

    public async Task<(IReadOnlyList<ReviewContextMapRead> Rows, bool Truncated)> MapReadsAsync(IReadOnlyCollection<string> repos, DateTime since,
        int max, CancellationToken ct)
    {
        var names = repos.ToList();
        var rows = await (
                from r in db.ReviewContextReads.AsNoTracking()
                join run in db.ReviewRuns on r.RunId equals run.Id
                where names.Contains(r.Repo.ToLower()) && r.CreatedAt >= since
                orderby r.CreatedAt descending
                select new ReviewContextMapRead(r.RunId, r.Iteration, r.GroupKey, r.Repo, run.Subject.PrNumber, r.Path, r.Reads, r.Greps, r.InPack,
                    r.PlanDecision, r.CreatedAt, run.Subject.PrNumber == null ? new CodeHostRange(run.Subject.BaseSha, run.Subject.HeadSha, null) : null,
                    r.Cited))
            .Take(max + 1).ToListAsync(ct);
        return rows.Count > max ? (rows.Take(max).ToList(), true) : (rows, false);
    }

    public async Task<(IReadOnlyList<ReviewContextMapSearch> Rows, bool Truncated)> MapSearchesAsync(IReadOnlyCollection<string> repos,
        DateTime since, int max, CancellationToken ct)
    {
        var names = repos.ToList();
        var rows = await (
                from l in db.ReviewContextLookups.AsNoTracking()
                join run in db.ReviewRuns on l.RunId equals run.Id
                where names.Contains(l.Repo.ToLower()) && l.CreatedAt >= since && l.Pattern != null && l.Pattern != ""
                orderby l.CreatedAt descending
                select new ReviewContextMapSearch(l.RunId, l.Iteration, l.GroupKey, l.Repo, run.Subject.PrNumber, l.Tool, l.SearchPath, l.Pattern!,
                    l.CreatedAt, run.Subject.PrNumber == null ? new CodeHostRange(run.Subject.BaseSha, run.Subject.HeadSha, null) : null))
            .Take(max + 1).ToListAsync(ct);
        return rows.Count > max ? (rows.Take(max).ToList(), true) : (rows, false);
    }

    public async Task<IReadOnlyList<ReviewContextMapPin>> PinsAsync(string repo, CancellationToken ct) =>
        await db.ReviewContextMapPins.AsNoTracking().Where(p => p.Repo == repo).OrderBy(p => p.Kind).ThenBy(p => p.Key).ToListAsync(ct);

    public async Task SetPinAsync(ReviewContextMapPin pin, CancellationToken ct)
    {
        await db.ReviewContextMapPins.Where(p => p.Repo == pin.Repo && p.Kind == pin.Kind && p.Key == pin.Key).ExecuteDeleteAsync(ct);
        db.ReviewContextMapPins.Add(pin);
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> RemovePinAsync(string repo, string kind, string key, CancellationToken ct) =>
        await db.ReviewContextMapPins.Where(p => p.Repo == repo && p.Kind == kind && p.Key == key).ExecuteDeleteAsync(ct) > 0;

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
