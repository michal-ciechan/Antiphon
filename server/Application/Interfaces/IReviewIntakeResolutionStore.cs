using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>A past run as the model is shown it: enough to match a title, a branch, an author or a number.</summary>
public sealed record ReviewIntakeKnownRun(ReviewHost Host, string Repo, int? PrNumber, string Title, string HeadRef, string AuthorLogin);

/// <summary>A change to look an existing run up by: a GitHub PR by number, a local change by its head commit.</summary>
public sealed record ReviewIntakeChange(ReviewHost Host, string Repo, int? PrNumber, string? HeadSha);

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>ReviewIntakeResolutionService</c> reads for "New review" (the latest runs, the
/// GitHub repos already reviewed, the run of a change). Every read is untracked.
/// </summary>
public interface IReviewIntakeResolutionStore
{
    /// <summary>GitHub repos of past runs offered as known repos.</summary>
    const int MaxKnownRepos = 200;

    /// <summary>The <paramref name="limit"/> most recently updated runs, newest first.</summary>
    Task<List<ReviewIntakeKnownRun>> RecentRunsAsync(int limit, CancellationToken ct);

    /// <summary>The distinct repos of GitHub subjects, ordered, at most <see cref="MaxKnownRepos"/>.</summary>
    Task<List<string>> KnownReposAsync(CancellationToken ct);

    /// <summary>
    /// The latest run for <paramref name="change"/>: a GitHub PR by repo and number, a local change by repo and head commit;
    /// <paramref name="repo"/> is the change's repo escaped for <c>ILIKE</c> (escape character <c>\</c>). Null for a local
    /// change with no head commit.
    /// </summary>
    Task<Guid?> FindRunAsync(ReviewIntakeChange change, string repo, CancellationToken ct);
}
