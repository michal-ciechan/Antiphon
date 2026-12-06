using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #172: one file reviewers of a repo opened in earlier runs (or earlier iterations of this run) that their pack did not
/// hold: how many runs opened it, how many reads and greps in all, and the context plan's last decision for it.
/// </summary>
public sealed record ReviewContextReadHistory(string Path, int Runs, int Reads, string? LastDecision);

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

    /// <summary>Every row of the given runs, for the eval's reads columns.</summary>
    Task<IReadOnlyList<ReviewContextRead>> ForRunsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct);
}
