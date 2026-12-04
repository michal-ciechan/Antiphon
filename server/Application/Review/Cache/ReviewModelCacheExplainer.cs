using System.Globalization;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review.Cache;

/// <summary>An earlier execution of the same logical call, as read for an explanation.</summary>
public sealed record ReviewModelCachePeer(Guid ExecutionId, Guid RunId, int Iteration, DateTime? StartedAt, string? Status, string Key, string? OutputJson);

/// <summary>
/// An earlier execution compared with the current lookup: its own key, whether it kept a key manifest, and the
/// components of the current lookup that differ from its manifest.
/// </summary>
public sealed record ReviewModelCacheCandidate(
    Guid RunId,
    Guid ExecutionId,
    int Iteration,
    DateTime? StartedAt,
    string? Status,
    string Key,
    bool HasManifest,
    IReadOnlyList<ReviewModelCacheChange> Differences);

/// <summary>
/// Why a lookup missed: <see cref="Reason"/> in one line, <see cref="Reasons"/> as the differing component names (or a
/// <c>ReviewModelCacheRecord.Reason*</c> code), every candidate compared, and the nearest of them.
/// </summary>
public sealed record ReviewModelCacheExplanation(
    string Reason,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<ReviewModelCacheCandidate> Candidates,
    ReviewModelCacheCandidate? Nearest);

/// <summary>One miss reason of an eval and how many misses gave it.</summary>
public sealed record ReviewEvalCacheMissReason(string Reason, int Count);

/// <summary>GitHub #136: an eval's cache misses by reason; <see cref="Summary"/> is <c>38 misses: 30 pack.suffix, 8 cli.version</c>.</summary>
public sealed record ReviewEvalCacheMisses(int Misses, IReadOnlyList<ReviewEvalCacheMissReason> Reasons, string Summary);

/// <summary>
/// GitHub #136: explains a cache miss against the nearest earlier executions of the same logical call: the same node and
/// item (reviewer group) on the same subject (host, repository and PR, which is also what an eval case replays). The read
/// is bounded and uses indexed columns only: the newest <see cref="MaxRuns"/> runs of the subject (subjects by
/// host, repo and PR; runs by subject), then the newest <see cref="MaxPeers"/> keyed executions of the node in those runs
/// (executions by run).
/// </summary>
public static class ReviewModelCacheExplainer
{
    /// <summary>At most this many of the subject's runs are searched, newest first.</summary>
    public const int MaxRuns = 20;

    /// <summary>At most this many earlier executions are compared, newest first.</summary>
    public const int MaxPeers = 5;

    public const string BypassedReason = "bypassed: the run's cache directive is bypass, or the call could not be keyed";

    /// <summary>The newest earlier keyed executions of <paramref name="nodeId"/>/<paramref name="itemKey"/> on the subject, newest first.</summary>
    public static async Task<IReadOnlyList<ReviewModelCachePeer>> PeersAsync(AppDbContext db, ReviewHost host, string repo, int? prNumber,
        Guid executionId, string nodeId, string? itemKey, DateTime before, CancellationToken ct)
    {
        var runIds = await db.ReviewRuns.AsNoTracking()
            .Where(r => r.Subject.Host == host && r.Subject.Repo == repo && r.Subject.PrNumber == prNumber && r.StartedAt <= before)
            .OrderByDescending(r => r.StartedAt)
            .Take(MaxRuns)
            .Select(r => r.Id)
            .ToListAsync(ct);
        if (runIds.Count == 0)
            return [];

        return await db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => runIds.Contains(n.RunId) && n.NodeId == nodeId && n.ItemKey == itemKey && n.Id != executionId
                && n.CacheKey != null && n.StartedAt != null && n.StartedAt < before)
            .OrderByDescending(n => n.StartedAt)
            .Take(MaxPeers)
            .Select(n => new ReviewModelCachePeer(n.Id, n.RunId, n.Iteration, n.StartedAt, n.CacheStatus, n.CacheKey!, n.OutputJson))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Compares <paramref name="current"/> with each peer's kept manifest and picks the nearest: the fewest differing
    /// components, the newest on a tie (peers come newest first). Pure.
    /// </summary>
    public static ReviewModelCacheExplanation Explain(ReviewModelCacheLookup? current, IReadOnlyList<ReviewModelCachePeer> peers)
    {
        if (current is null || current.Manifest.Count == 0)
            return new("miss: no key manifest was recorded for this call", [ReviewModelCacheRecord.ReasonNoManifest], [], null);
        if (peers.Count == 0)
            return new("miss: no prior entry for this call", [ReviewModelCacheRecord.ReasonNoPriorEntry], [], null);

        var candidates = peers.Take(MaxPeers).Select(peer =>
        {
            var stored = ReviewModelCacheRecord.Read(peer.OutputJson);
            var key = stored?.Key ?? peer.Key;
            return stored is { Manifest.Count: > 0 }
                ? new ReviewModelCacheCandidate(peer.RunId, peer.ExecutionId, peer.Iteration, peer.StartedAt, peer.Status, key, true,
                    ReviewModelCacheManifest.Diff(current.Manifest, stored.Manifest))
                : new ReviewModelCacheCandidate(peer.RunId, peer.ExecutionId, peer.Iteration, peer.StartedAt, peer.Status, key, false, []);
        }).ToList();

        var nearest = candidates.Where(c => c.HasManifest).MinBy(c => c.Differences.Count);
        if (nearest is null)
            return new("miss: earlier entries for this call kept no key manifest", [ReviewModelCacheRecord.ReasonUnexplained], candidates, null);
        if (string.Equals(nearest.Key, current.Key, StringComparison.Ordinal))
        {
            var when = nearest.StartedAt is { } at ? $" on {Stamp(at)}" : "";
            return new($"miss: the same key was cached{when} but is no longer usable (expired, pruned or rejected)",
                [ReviewModelCacheRecord.ReasonEntryGone], candidates, nearest);
        }
        if (nearest.Differences.Count == 0)
            return new(ReviewModelCacheManifest.Describe([]), [ReviewModelCacheRecord.ReasonUnexplained], candidates, nearest);
        return new(ReviewModelCacheManifest.Describe(nearest.Differences), nearest.Differences.Select(d => d.Name).ToList(), candidates, nearest);
    }

    /// <summary>A hit's reason: when the entry was cached. The run and node are only given by the API, after its read scope check.</summary>
    public static string HitReason(DateTime? cachedAt) =>
        cachedAt is { } at ? $"hit: served from an entry cached {Stamp(at)}" : "hit: served from an entry no longer stored";

    /// <summary>
    /// After a step: keeps the execution's lookups beside its output with the reason, worked out now (a miss against the
    /// nearest earlier executions, a hit from its entry's date). Needs an output that is a JSON object to ride on. A failure
    /// to explain is logged and kept as an unexplained reason; it never fails the step.
    /// </summary>
    public static async Task AttachAsync(AppDbContext db, ReviewSubject subject, ReviewNodeExecution execution,
        IReadOnlyList<ReviewModelCacheLookup> lookups, DateTime now, ILogger logger, CancellationToken ct)
    {
        if (lookups.Count == 0 || execution.CacheStatus is not { } status || execution.OutputJson is not { Length: > 0 } output
            || !output.TrimStart().StartsWith('{'))
            return;

        var primary = ReviewModelCacheRecord.Primary(lookups, status);
        string? reason = null;
        IReadOnlyList<string> reasons = [];
        try
        {
            if (status == ReviewModelCacheOutcome.Miss)
            {
                var peers = await PeersAsync(db, subject.Host, subject.Repo, subject.PrNumber, execution.Id, execution.NodeId, execution.ItemKey,
                    execution.StartedAt ?? now, ct);
                var explanation = Explain(primary, peers);
                (reason, reasons) = (explanation.Reason, explanation.Reasons);
            }
            else if (status == ReviewModelCacheOutcome.Hit && primary is not null)
            {
                var cachedAt = await db.ReviewModelCacheEntries.AsNoTracking().Where(e => e.Key == primary.Key)
                    .Select(e => (DateTime?)e.CreatedAt).SingleOrDefaultAsync(ct);
                reason = HitReason(cachedAt);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Model cache: the {Status} of execution {ExecutionId} could not be explained: {Reason}", status, execution.Id, ex.Message);
            reason = $"{status}: the reason could not be worked out";
            reasons = [ReviewModelCacheRecord.ReasonUnexplained];
        }

        execution.OutputJson = ReviewModelCacheRecord.Attach(execution.OutputJson, ReviewModelCacheRecord.Create(status, lookups, reason, reasons));
    }

    /// <summary>
    /// GitHub #136: the miss reasons of an eval's executions, counted: each miss counts once under each component it
    /// differed in (so the counts can add up to more than the misses), or under its reason code; a miss that kept no
    /// reason counts as <c>unexplained</c>. <c>38 misses: 30 pack.suffix, 8 cli.version</c>. Pure.
    /// </summary>
    public static ReviewEvalCacheMisses Aggregate(IReadOnlyList<IReadOnlyList<string>?> misses)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var reasons in misses)
        {
            IEnumerable<string> named = reasons is { Count: > 0 } ? reasons.Distinct(StringComparer.Ordinal) : [ReviewModelCacheRecord.ReasonUnexplained];
            foreach (var reason in named)
                counts[reason] = counts.GetValueOrDefault(reason) + 1;
        }

        var ordered = counts.OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal)
            .Select(c => new ReviewEvalCacheMissReason(c.Key, c.Value)).ToList();
        var summary = misses.Count == 0
            ? "no cache misses"
            : $"{misses.Count} {(misses.Count == 1 ? "miss" : "misses")}: {string.Join(", ", ordered.Select(r => $"{r.Count} {r.Reason}"))}";
        return new ReviewEvalCacheMisses(misses.Count, ordered, summary);
    }

    /// <summary>The kept reasons of every cache miss among <paramref name="runIds"/>' executions (null for a miss that kept none).</summary>
    public static async Task<ReviewEvalCacheMisses> MissesAsync(AppDbContext db, IReadOnlyCollection<Guid> runIds, CancellationToken ct)
    {
        if (runIds.Count == 0)
            return Aggregate([]);
        var outputs = await db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => runIds.Contains(n.RunId) && n.CacheStatus == ReviewModelCacheOutcome.Miss)
            .Select(n => n.OutputJson)
            .ToListAsync(ct);
        return Aggregate(outputs.Select(o => ReviewModelCacheRecord.Read(o)?.Reasons).ToList());
    }

    private static string Stamp(DateTime at) =>
        DateTime.SpecifyKind(at, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
}
