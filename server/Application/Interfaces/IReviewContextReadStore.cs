using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #172: one file reviewers of a repo opened in earlier runs (or earlier iterations of this run): how many runs opened it, how
/// many reads and greps in all, and the context plan's last decision for it. GitHub #274: the distinct pull requests, the runs whose
/// pack held it when it was opened, and whether it is pinned in the repository's context map.
/// </summary>
public sealed record ReviewContextReadHistory(string Path, int Runs, int Reads, string? LastDecision)
{
    public int PullRequests { get; init; }
    public int HeldRuns { get; init; }
    public bool Pinned { get; init; }
}

/// <summary>
/// GitHub #172 follow-up: one stored reviewer output that recorded its first turn against the provider's prompt cache (its
/// <c>prefixCache</c>, GitHub #162 follow-up): its run, iteration, execution order and the stored output.
/// </summary>
public sealed record ReviewPrefixCacheOutput(Guid RunId, int Iteration, int Sequence, string OutputJson);

/// <summary>GitHub #274: one stored file read of a reviewer group (<see cref="ReviewContextRead"/>) with its run's pull request, for the map.</summary>
public sealed record ReviewContextMapRead(Guid RunId, int Iteration, string GroupKey, string Repo, int? PrNumber, string Path, int Reads, int Greps,
    bool InPack, string? PlanDecision, DateTime CreatedAt);

/// <summary>GitHub #274: one stored search of a reviewer group (a <see cref="ReviewContextLookup"/> with a pattern), with its run's pull request.</summary>
/// <summary>GitHub #275: a stored prefetch outcome for the context map, with its run's pull request.</summary>
public sealed record ReviewContextMapPrefetch(Guid RunId, int Iteration, string GroupKey, string Repo, int? PrNumber, string Path, bool Used,
    DateTime CreatedAt);

public sealed record ReviewContextMapSearch(Guid RunId, int Iteration, string GroupKey, string Repo, int? PrNumber, string Tool, string? SearchPath,
    string Pattern, DateTime CreatedAt);

/// <summary>GitHub #172: the files reviewers opened or searched, per run iteration and group (<see cref="ReviewContextRead"/>).</summary>
public interface IReviewContextReadStore
{
    /// <summary>
    /// Replaces the rows of one run iteration: the old ones are deleted now, the new ones are added to the caller's unit of
    /// work and saved with it.
    /// </summary>
    Task ReplaceAsync(Guid runId, int iteration, IReadOnlyList<ReviewContextRead> rows, CancellationToken ct);

    /// <summary>
    /// GitHub #274: the read rows of the named repositories (lower-case names) since <paramref name="since"/>, with each run's pull
    /// request: the newest <paramref name="max"/>, and whether more were left out.
    /// </summary>
    Task<(IReadOnlyList<ReviewContextMapRead> Rows, bool Truncated)> MapReadsAsync(IReadOnlyCollection<string> repos, DateTime since, int max,
        CancellationToken ct);

    /// <summary>GitHub #274: the lookups with a pattern (greps, globs) of the named repositories since <paramref name="since"/>, as <see cref="MapReadsAsync"/>.</summary>
    Task<(IReadOnlyList<ReviewContextMapSearch> Rows, bool Truncated)> MapSearchesAsync(IReadOnlyCollection<string> repos, DateTime since,
        int max, CancellationToken ct);

    /// <summary>GitHub #274: the pins and excludes of a map's repository (lower-case).</summary>
    Task<IReadOnlyList<ReviewContextMapPin>> PinsAsync(string repo, CancellationToken ct);

    /// <summary>GitHub #274: sets one item's pin or exclude, replacing the one it had, and saves.</summary>
    Task SetPinAsync(ReviewContextMapPin pin, CancellationToken ct);

    /// <summary>GitHub #274: removes one item's pin or exclude; false when it had none.</summary>
    Task<bool> RemovePinAsync(string repo, string kind, string key, CancellationToken ct);

    /// <summary>GitHub #274: replaces one run iteration's lookups, as <see cref="ReplaceAsync"/> does its reads.</summary>
    Task ReplaceLookupsAsync(Guid runId, int iteration, IReadOnlyList<ReviewContextLookup> rows, CancellationToken ct);

    /// <summary>GitHub #274: every lookup of a run, by iteration, group and call order.</summary>
    Task<IReadOnlyList<ReviewContextLookup>> LookupsAsync(Guid runId, CancellationToken ct);

    /// <summary>GitHub #275: replaces an iteration's prefetch outcomes (saved with the caller's unit of work).</summary>
    Task ReplacePrefetchesAsync(Guid runId, int iteration, IReadOnlyList<ReviewContextPrefetch> rows, CancellationToken ct);

    /// <summary>GitHub #275: a run's prefetch outcomes, by iteration and group.</summary>
    Task<IReadOnlyList<ReviewContextPrefetch>> PrefetchesAsync(Guid runId, CancellationToken ct);

    /// <summary>GitHub #275: the newest prefetch outcomes of the repositories (lower-case names) since a time, at most <paramref name="max"/>.</summary>
    Task<(IReadOnlyList<ReviewContextMapPrefetch> Rows, bool Truncated)> MapPrefetchesAsync(IReadOnlyCollection<string> repos, DateTime since,
        int max, CancellationToken ct);

    /// <summary>Every row of the given runs, for the eval's reads columns.</summary>
    Task<IReadOnlyList<ReviewContextRead>> ForRunsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct);

    /// <summary>
    /// GitHub #172 follow-up: the reviewer outputs that recorded a prompt-cache prefix hit in the newest <paramref name="runs"/>
    /// earlier runs of <paramref name="repo"/> and in earlier iterations of <paramref name="runId"/>, for the context plan's budget.
    /// </summary>
    Task<IReadOnlyList<ReviewPrefixCacheOutput>> PrefixCacheOutputsAsync(string repo, Guid runId, int iteration, int runs, CancellationToken ct);
}
