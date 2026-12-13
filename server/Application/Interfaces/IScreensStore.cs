using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>An active PR flow whose current review head has no screens run yet.</summary>
public sealed record ScreensCandidate(Guid FlowId, ReviewHost Host, string Repo, int PrNumber, string HeadSha, string BaseSha, string HeadRef);

/// <summary>GitHub #238: screens runs, their screenshots and the region comments on them. Reads are untracked.</summary>
public interface IScreensStore
{
    /// <summary>Active PR flows (newest first) whose latest review run's head has no screens run, at most <paramref name="take"/>.</summary>
    Task<List<ScreensCandidate>> CandidatesAsync(int take, CancellationToken ct);

    Task<ScreensRun?> GetRunAsync(Guid id, CancellationToken ct);

    /// <summary>The run for one PR head, whatever its status.</summary>
    Task<ScreensRun?> RunForHeadAsync(string repo, int prNumber, string headSha, CancellationToken ct);

    /// <summary>The PR's newest run that is not skipped, else its newest run.</summary>
    Task<ScreensRun?> LatestAsync(string repo, int prNumber, CancellationToken ct);

    /// <summary>Adds a run; false when another sweep already added one for the same head (the unique index won).</summary>
    Task<bool> AddRunAsync(ScreensRun run, CancellationToken ct);

    /// <summary>Marks the oldest queued run running and returns it, or null when none is queued (or another worker took it).</summary>
    Task<ScreensRun?> ClaimNextAsync(DateTime now, CancellationToken ct);

    Task SaveRunAsync(ScreensRun run, CancellationToken ct);

    /// <summary>Runs still marked running that started before <paramref name="before"/> (a restart cut them off) become failed.</summary>
    Task<int> FailInterruptedAsync(DateTime before, DateTime now, CancellationToken ct);

    Task ReplaceShotsAsync(Guid runId, IReadOnlyList<ScreenShot> shots, CancellationToken ct);

    Task<List<ScreenShot>> ShotsAsync(Guid runId, CancellationToken ct);

    Task<List<ScreenComment>> CommentsAsync(string repo, int prNumber, CancellationToken ct);

    Task AddCommentAsync(ScreenComment comment, CancellationToken ct);

    Task MarkCommentsSentAsync(IReadOnlyCollection<Guid> ids, string sentTo, Guid? fixId, DateTime now, CancellationToken ct);

    /// <summary>Runs created before <paramref name="before"/> that are not their PR's newest run, oldest first.</summary>
    Task<List<ScreensRun>> ExpiredAsync(DateTime before, int take, CancellationToken ct);

    /// <summary>Deletes a run with its screenshots (its comments stay, pinned to the run id).</summary>
    Task DeleteRunAsync(Guid id, CancellationToken ct);

    /// <summary>The newest done run with changed screens per open PR flow, for Needs me (at most <paramref name="take"/>).</summary>
    Task<List<ScreensRun>> RecentDoneAsync(DateTime since, int take, CancellationToken ct);

    /// <summary>GitHub #240: the repos with a pull request screens run since then (they have screens.yaml): where scenario books are kept.</summary>
    Task<List<(ReviewHost Host, string Repo)>> ScreensReposAsync(DateTime since, CancellationToken ct);

    /// <summary>GitHub #240: the newest done run of a PR (0: the repo's scenario book).</summary>
    Task<ScreensRun?> LatestDoneAsync(string repo, int prNumber, CancellationToken ct);

    /// <summary>GitHub #240: people's scenario scores for a repo.</summary>
    Task<List<ScenarioScoreOverride>> OverridesAsync(ReviewHost host, string repo, CancellationToken ct);

    /// <summary>GitHub #240: adds or replaces the score for its story and viewport.</summary>
    Task SaveOverrideAsync(ScenarioScoreOverride entry, CancellationToken ct);
}
