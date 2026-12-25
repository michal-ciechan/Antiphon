using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IReviewModelCacheReadStore"/> over the context. The queries are the ones
/// <c>ReviewModelCacheExplainer</c> and <c>ReviewModelCacheReadService</c> ran, with the same captured names.
/// </summary>
public sealed class ReviewModelCacheReadStore(AppDbContext db) : IReviewModelCacheReadStore
{
    public async Task<IReadOnlyList<ReviewModelCachePeer>> PeersAsync(ReviewHost host, string repo, int? prNumber, Guid executionId, string nodeId,
        string? itemKey, DateTime before, CancellationToken ct)
    {
        var runIds = await db.ReviewRuns.AsNoTracking()
            .Where(r => r.Subject.Host == host && r.Subject.Repo == repo && r.Subject.PrNumber == prNumber && r.StartedAt <= before)
            .OrderByDescending(r => r.StartedAt)
            .Take(IReviewModelCacheReadStore.MaxRuns)
            .Select(r => r.Id)
            .ToListAsync(ct);
        if (runIds.Count == 0)
            return [];

        return await db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => runIds.Contains(n.RunId) && n.NodeId == nodeId && n.ItemKey == itemKey && n.Id != executionId
                && n.CacheKey != null && n.StartedAt != null && n.StartedAt < before)
            .OrderByDescending(n => n.StartedAt)
            .Take(IReviewModelCacheReadStore.MaxPeers)
            .Select(n => new ReviewModelCachePeer(n.Id, n.RunId, n.Iteration, n.StartedAt, n.CacheStatus, n.CacheKey!, n.OutputJson))
            .ToListAsync(ct);
    }

    public Task<DateTime?> CachedAtAsync(ReviewModelCacheLookup primary, CancellationToken ct) =>
        db.ReviewModelCacheEntries.AsNoTracking().Where(e => e.Key == primary.Key)
            .Select(e => (DateTime?)e.CreatedAt).SingleOrDefaultAsync(ct);

    public Task<List<string?>> MissOutputsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct) =>
        db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => runIds.Contains(n.RunId) && n.CacheStatus == ReviewModelCacheOutcome.Miss)
            .Select(n => n.OutputJson)
            .ToListAsync(ct);

    public Task<ReviewModelCacheExecutionRow?> ExecutionAsync(Guid runId, Guid executionId, CancellationToken ct) =>
        db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => n.Id == executionId && n.RunId == runId)
            .Select(n => new ReviewModelCacheExecutionRow(n.NodeId, n.ItemKey, n.Iteration, n.StartedAt, n.CacheStatus, n.CacheKey, n.CacheSavedUsd,
                n.OutputJson))
            .SingleOrDefaultAsync(ct);

    public Task<ReviewModelCacheSubjectRow> SubjectAsync(Guid runId, CancellationToken ct) =>
        db.ReviewRuns.AsNoTracking().Where(r => r.Id == runId)
            .Select(r => new ReviewModelCacheSubjectRow(r.StartedAt, r.Subject.Host, r.Subject.Repo, r.Subject.PrNumber))
            .SingleAsync(ct);

    public Task<List<string>> StoredKeysAsync(List<string> keys, CancellationToken ct) =>
        db.ReviewModelCacheEntries.AsNoTracking().Where(e => keys.Contains(e.Key)).Select(e => e.Key).ToListAsync(ct);

    public Task<List<ReviewModelCacheEntryRow>> EntriesAsync(IReadOnlyCollection<string> keys, CancellationToken ct) =>
        db.ReviewModelCacheEntries.AsNoTracking().Where(e => keys.Contains(e.Key))
            .Select(e => new ReviewModelCacheEntryRow(e.Key, e.CreatedAt, e.Hits, e.Response))
            .ToListAsync(ct);

    public Task<ReviewModelCacheOriginEntryRow?> EntryAsync(string key, CancellationToken ct) =>
        db.ReviewModelCacheEntries.AsNoTracking().Where(e => e.Key == key)
            .Select(e => new ReviewModelCacheOriginEntryRow(e.CreatedAt, e.Hits, e.Response))
            .SingleOrDefaultAsync(ct);

    public Task<ReviewModelCacheOriginExecutionRow?> OriginExecutionAsync(Guid id, ReviewModelCacheOrigin made, CancellationToken ct) =>
        db.ReviewNodeExecutions.AsNoTracking().Where(n => n.Id == id && n.RunId == made.RunId)
            .Select(n => new ReviewModelCacheOriginExecutionRow(n.NodeId, n.ItemKey, n.Iteration))
            .SingleOrDefaultAsync(ct);
}
