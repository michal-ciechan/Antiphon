using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #172: one file reviewers of a repo opened in earlier runs (or earlier iterations of this run) that their pack did not
/// hold: how many runs opened it, how many reads and greps in all, and the context plan's last decision for it.
/// </summary>
public sealed record ReviewContextReadHistory(string Path, int Runs, int Reads, string? LastDecision);

/// <summary>
/// GitHub #172 follow-up: one stored reviewer output that recorded its first turn against the provider's prompt cache (its
/// <c>prefixCache</c>, GitHub #162 follow-up): its run, iteration, execution order and the stored output.
/// </summary>
public sealed record ReviewPrefixCacheOutput(Guid RunId, int Iteration, int Sequence, string OutputJson);

/// <summary>GitHub #172: the files reviewers opened or searched, per run iteration and group (<see cref="ReviewContextRead"/>).</summary>
public interface IReviewContextReadStore
{
    /// <summary>
    /// Replaces the rows of one run iteration: the old ones are deleted now, the new ones are added to the caller's unit of
    /// work and saved with it.
    /// </summary>
    Task ReplaceAsync(Guid runId, int iteration, IReadOnlyList<ReviewContextRead> rows, CancellationToken ct);

    /// <summary>
    /// The files reviewers of <paramref name="repo"/> opened that their pack did not hold, before this run iteration (earlier
    /// runs, and earlier iterations of <paramref name="runId"/>): most runs first, then most reads, then path; at most
    /// <paramref name="limit"/>.
    /// </summary>
    Task<IReadOnlyList<ReviewContextReadHistory>> MissedAsync(string repo, Guid runId, int iteration, int limit, CancellationToken ct);

    /// <summary>GitHub #274: replaces one run iteration's lookups, as <see cref="ReplaceAsync"/> does its reads.</summary>
    Task ReplaceLookupsAsync(Guid runId, int iteration, IReadOnlyList<ReviewContextLookup> rows, CancellationToken ct);

    /// <summary>GitHub #274: every lookup of a run, by iteration, group and call order.</summary>
    Task<IReadOnlyList<ReviewContextLookup>> LookupsAsync(Guid runId, CancellationToken ct);

    /// <summary>Every row of the given runs, for the eval's reads columns.</summary>
    Task<IReadOnlyList<ReviewContextRead>> ForRunsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct);

    /// <summary>
    /// GitHub #172 follow-up: the reviewer outputs that recorded a prompt-cache prefix hit in the newest <paramref name="runs"/>
    /// earlier runs of <paramref name="repo"/> and in earlier iterations of <paramref name="runId"/>, for the context plan's budget.
    /// </summary>
    Task<IReadOnlyList<ReviewPrefixCacheOutput>> PrefixCacheOutputsAsync(string repo, Guid runId, int iteration, int runs, CancellationToken ct);
}
