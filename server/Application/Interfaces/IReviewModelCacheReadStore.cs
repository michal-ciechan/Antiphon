using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>An earlier execution of the same logical call, as read for an explanation.</summary>
public sealed record ReviewModelCachePeer(Guid ExecutionId, Guid RunId, int Iteration, DateTime? StartedAt, string? Status, string Key, string? OutputJson);

/// <summary>
/// GitHub #136: where a cached answer was first made: the run, and the execution (node, item, iteration) when known. GitHub #181
/// follow-up: <see cref="CallId"/> is the decision or completion call that made it (its #171 record names the request sent), when known.
/// </summary>
public sealed record ReviewModelCacheOrigin(Guid RunId, Guid? ExecutionId, string? NodeId, string? ItemKey, int? Iteration, Guid? CallId = null);

/// <summary>An execution's cache columns, as the cache explanation route reads them.</summary>
public sealed record ReviewModelCacheExecutionRow(string NodeId, string? ItemKey, int Iteration, DateTime? StartedAt, string? CacheStatus,
    string? CacheKey, decimal CacheSavedUsd, string? OutputJson);

/// <summary>A run's start and subject, as the cache explanation route reads them.</summary>
public sealed record ReviewModelCacheSubjectRow(DateTime StartedAt, ReviewHost Host, string Repo, int? PrNumber);

/// <summary>A stored cache entry's date, hits and response, keyed (the run trace's origins).</summary>
public sealed record ReviewModelCacheEntryRow(string Key, DateTime CreatedAt, int Hits, string Response);

/// <summary>A stored cache entry's date, hits and response (one hit's origin).</summary>
public sealed record ReviewModelCacheOriginEntryRow(DateTime CreatedAt, int Hits, string Response);

/// <summary>The node, item and iteration of the execution a cache entry was made in.</summary>
public sealed record ReviewModelCacheOriginExecutionRow(string NodeId, string? ItemKey, int Iteration);

/// <summary>
/// CARD-1729 Phase 9, round (d): the model-call cache's explanation reads (GitHub #136, #166), behind
/// <c>ReviewModelCacheExplainer</c> and <c>ReviewModelCacheReadService</c>. Every read is untracked.
/// </summary>
public interface IReviewModelCacheReadStore
{
    /// <summary>At most this many of the subject's runs are searched, newest first.</summary>
    const int MaxRuns = 20;

    /// <summary>At most this many earlier executions are compared, newest first.</summary>
    const int MaxPeers = 5;

    /// <summary>
    /// The newest earlier keyed executions of <paramref name="nodeId"/>/<paramref name="itemKey"/> on the subject, newest first:
    /// the newest <see cref="MaxRuns"/> runs of the subject started by <paramref name="before"/>, then
    /// the newest <see cref="MaxPeers"/> keyed executions in them started before it.
    /// </summary>
    Task<IReadOnlyList<ReviewModelCachePeer>> PeersAsync(ReviewHost host, string repo, int? prNumber, Guid executionId, string nodeId,
        string? itemKey, DateTime before, CancellationToken ct);

    /// <summary>When <paramref name="primary"/>'s entry was cached, or null when it is no longer stored.</summary>
    Task<DateTime?> CachedAtAsync(ReviewModelCacheLookup primary, CancellationToken ct);

    /// <summary>The outputs of every cache miss among <paramref name="runIds"/>' executions.</summary>
    Task<List<string?>> MissOutputsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct);

    /// <summary>The execution's cache columns, or null when it is not in the run.</summary>
    Task<ReviewModelCacheExecutionRow?> ExecutionAsync(Guid runId, Guid executionId, CancellationToken ct);

    /// <summary>The run's start and subject; the run must exist.</summary>
    Task<ReviewModelCacheSubjectRow> SubjectAsync(Guid runId, CancellationToken ct);

    /// <summary>Which of <paramref name="keys"/> have a stored entry.</summary>
    Task<List<string>> StoredKeysAsync(List<string> keys, CancellationToken ct);

    /// <summary>The stored entries of <paramref name="keys"/>.</summary>
    Task<List<ReviewModelCacheEntryRow>> EntriesAsync(IReadOnlyCollection<string> keys, CancellationToken ct);

    /// <summary>The stored entry of <paramref name="key"/>, or null.</summary>
    Task<ReviewModelCacheOriginEntryRow?> EntryAsync(string key, CancellationToken ct);

    /// <summary>The execution <paramref name="id"/> in the run <paramref name="made"/> names, or null.</summary>
    Task<ReviewModelCacheOriginExecutionRow?> OriginExecutionAsync(Guid id, ReviewModelCacheOrigin made, CancellationToken ct);
}
