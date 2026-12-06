using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Cache;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #136: an execution's cache lookup. <see cref="Manifest"/> is the primary lookup's key manifest; for a miss,
/// <see cref="Differences"/> are the components that differ from the <see cref="Nearest"/> earlier executions' nearest
/// one; for a hit, <see cref="Origin"/> is the run, node and date the answer came from.
/// </summary>
public sealed record ReviewNodeCacheDto(
    Guid RunId,
    Guid ExecutionId,
    string NodeId,
    string? ItemKey,
    int Iteration,
    string? Status,
    string? Key,
    string? Kind,
    decimal SavedUsd,
    string Reason,
    IReadOnlyList<ReviewModelCacheComponent> Manifest,
    IReadOnlyList<ReviewModelCacheChange> Differences,
    IReadOnlyList<ReviewModelCacheNearestDto> Nearest,
    ReviewModelCacheOriginDto? Origin,
    IReadOnlyList<ReviewModelCacheStoredLookup> Lookups,
    int LookupsOmitted);

/// <summary>
/// An earlier execution of the same call: its key, whether that key's entry is still stored, whether it kept a manifest,
/// and how the current manifest differs from it. <see cref="Nearest"/> marks the one the reason names.
/// </summary>
public sealed record ReviewModelCacheNearestDto(
    Guid RunId,
    Guid ExecutionId,
    int Iteration,
    DateTime? StartedAt,
    string? Status,
    string Key,
    bool Stored,
    bool HasManifest,
    bool Nearest,
    IReadOnlyList<ReviewModelCacheChange> Differences);

/// <summary>
/// Where a hit's answer was made: the entry's date and hits, and its run, execution, node and iteration when that run is
/// in the viewer's read scope (null otherwise); the manifest the entry was stored with.
/// </summary>
public sealed record ReviewModelCacheOriginDto(
    DateTime CachedAt,
    int Hits,
    Guid? RunId,
    Guid? ExecutionId,
    string? NodeId,
    string? ItemKey,
    int? Iteration,
    IReadOnlyList<ReviewModelCacheComponent>? Manifest);

/// <summary>
/// GitHub #136: <c>GET /api/review-runs/{id}/nodes/{executionId}/cache</c>. The execution is found through the viewer's
/// read scope (a miss and a denial are the same 404, as for the other execution reads); every earlier execution and the
/// hit's origin run are shown only when their run is in scope too. The reason is worked out live, as at step time.
/// </summary>
public sealed class ReviewModelCacheReadService(AppDbContext db, IReviewStore store, ReviewReadScope reads, ReviewViewer viewer)
{
    public async Task<ReviewNodeCacheDto> GetAsync(Guid runId, Guid executionId, CancellationToken ct)
    {
        var scope = reads.ScopeFor(viewer);
        _ = await store.FindExecutionAsync(scope, runId, executionId, ct) ?? throw reads.NotFound("Review execution", executionId);
        var row = await db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => n.Id == executionId && n.RunId == runId)
            .Select(n => new { n.NodeId, n.ItemKey, n.Iteration, n.StartedAt, n.CacheStatus, n.CacheKey, n.CacheSavedUsd, n.OutputJson })
            .SingleOrDefaultAsync(ct) ?? throw reads.NotFound("Review execution", executionId);
        var subject = await db.ReviewRuns.AsNoTracking().Where(r => r.Id == runId)
            .Select(r => new { r.StartedAt, r.Subject.Host, r.Subject.Repo, r.Subject.PrNumber })
            .SingleAsync(ct);

        var stored = ReviewModelCacheRecord.Read(row.OutputJson);
        var key = stored?.Key ?? row.CacheKey;
        var lookup = stored is { Manifest.Count: > 0 } && key is not null
            ? new ReviewModelCacheLookup(stored.Kind ?? "", stored.Status, key, stored.Manifest)
            : null;

        string reason;
        IReadOnlyList<ReviewModelCacheChange> differences = [];
        IReadOnlyList<ReviewModelCacheNearestDto> nearest = [];
        ReviewModelCacheOriginDto? origin = null;
        switch (row.CacheStatus)
        {
            case null:
                reason = "the model cache was not in play for this execution";
                break;
            case ReviewModelCacheOutcome.Bypassed:
                reason = ReviewModelCacheExplainer.BypassedReason;
                break;
            case ReviewModelCacheOutcome.Hit:
                origin = key is null ? null : await OriginAsync(scope, key, ct);
                reason = ReviewModelCacheExplainer.HitReason(origin?.CachedAt);
                break;
            default:
                var peers = await ReviewModelCacheExplainer.PeersAsync(db, subject.Host, subject.Repo, subject.PrNumber, executionId, row.NodeId,
                    row.ItemKey, row.StartedAt ?? subject.StartedAt, ct);
                var visible = new List<ReviewModelCachePeer>();
                var seen = new Dictionary<Guid, bool>();
                foreach (var peer in peers)
                {
                    if (!seen.TryGetValue(peer.RunId, out var ok))
                        seen[peer.RunId] = ok = peer.RunId == runId || await store.RunVisibleAsync(scope, peer.RunId, ct);
                    if (ok)
                        visible.Add(peer);
                }

                var explanation = ReviewModelCacheExplainer.Explain(lookup, visible);
                reason = explanation.Reason;
                differences = explanation.Nearest?.Differences ?? [];
                var keys = explanation.Candidates.Select(c => c.Key).Distinct().ToList();
                HashSet<string> present = keys.Count == 0
                    ? new HashSet<string>(StringComparer.Ordinal)
                    : (await db.ReviewModelCacheEntries.AsNoTracking().Where(e => keys.Contains(e.Key)).Select(e => e.Key).ToListAsync(ct))
                        .ToHashSet(StringComparer.Ordinal);
                nearest = explanation.Candidates.Select(c => new ReviewModelCacheNearestDto(c.RunId, c.ExecutionId, c.Iteration, c.StartedAt,
                    c.Status, c.Key, present.Contains(c.Key), c.HasManifest, ReferenceEquals(c, explanation.Nearest), c.Differences)).ToList();
                break;
        }

        return new ReviewNodeCacheDto(runId, executionId, row.NodeId, row.ItemKey, row.Iteration, row.CacheStatus, key, stored?.Kind,
            row.CacheSavedUsd, reason, lookup?.Manifest ?? [], differences, nearest, origin, stored?.Lookups ?? [], stored?.LookupsOmitted ?? 0);
    }

    /// <summary>
    /// GitHub #166: the origins of several cache entries at once (the run trace's hits), keyed by cache key: the entry's date
    /// and hits, and the run, execution, node, item and iteration it was made in when that run is in the viewer's scope. A
    /// key with no stored entry is left out. The origin execution is not read; its node, item and iteration are the stamped ones.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, ReviewModelCacheOriginDto>> OriginsAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var result = new Dictionary<string, ReviewModelCacheOriginDto>(StringComparer.Ordinal);
        if (keys.Count == 0)
            return result;
        var scope = reads.ScopeFor(viewer);
        var entries = await db.ReviewModelCacheEntries.AsNoTracking().Where(e => keys.Contains(e.Key))
            .Select(e => new { e.Key, e.CreatedAt, e.Hits, e.Response })
            .ToListAsync(ct);
        var visible = new Dictionary<Guid, bool>();
        foreach (var entry in entries)
        {
            var (_, made) = ReviewModelCacheRecord.ReadEntry(entry.Response);
            var shown = false;
            if (made is not null && !visible.TryGetValue(made.RunId, out shown))
                visible[made.RunId] = shown = await store.RunVisibleAsync(scope, made.RunId, ct);
            result[entry.Key] = shown
                ? new ReviewModelCacheOriginDto(entry.CreatedAt, entry.Hits, made!.RunId, made.ExecutionId, made.NodeId, made.ItemKey, made.Iteration, null)
                : new ReviewModelCacheOriginDto(entry.CreatedAt, entry.Hits, null, null, null, null, null, null);
        }
        return result;
    }

    /// <summary>The entry a hit was served from, with its origin execution when its run is in the viewer's scope.</summary>
    private async Task<ReviewModelCacheOriginDto?> OriginAsync(ReviewRunScope scope, string key, CancellationToken ct)
    {
        var entry = await db.ReviewModelCacheEntries.AsNoTracking().Where(e => e.Key == key)
            .Select(e => new { e.CreatedAt, e.Hits, e.Response })
            .SingleOrDefaultAsync(ct);
        if (entry is null)
            return null;

        var (manifest, made) = ReviewModelCacheRecord.ReadEntry(entry.Response);
        if (made is null || !await store.RunVisibleAsync(scope, made.RunId, ct))
            return new ReviewModelCacheOriginDto(entry.CreatedAt, entry.Hits, null, null, null, null, null, manifest);

        var execution = made.ExecutionId is { } id
            ? await db.ReviewNodeExecutions.AsNoTracking().Where(n => n.Id == id && n.RunId == made.RunId)
                .Select(n => new { n.NodeId, n.ItemKey, n.Iteration })
                .SingleOrDefaultAsync(ct)
            : null;
        return new ReviewModelCacheOriginDto(entry.CreatedAt, entry.Hits, made.RunId, execution is null ? null : made.ExecutionId,
            execution?.NodeId ?? made.NodeId, execution?.ItemKey ?? made.ItemKey, execution?.Iteration ?? made.Iteration, manifest);
    }
}
