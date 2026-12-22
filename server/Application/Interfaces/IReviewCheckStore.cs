using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #202: one finding a check raised, for its detail page's recent runs and rates.</summary>
public sealed record ReviewCheckFindingRow(Guid RunId, string Key, string Title, ReviewSeverity Severity, ReviewFindingStatus Status, DateTime CreatedAt,
    string? ReactionsJson = null);

/// <summary>GitHub #202: a run's top-level node output that names a check (its check selection), for the check's recent runs.</summary>
public sealed record ReviewCheckOutputRow(Guid RunId, int Iteration, int Sequence, DateTime? At, string OutputJson);

/// <summary>
/// GitHub #366: which runs a check page read takes. <see cref="Live"/>: neither an eval case run nor a dry run, the runs whose
/// configuration and results are the instance's own (as GitHub #359 takes them for commands and polling). <see cref="EvalOrDry"/>: the
/// rest, whose configuration an eval variant or a run's own overrides (enableChecks) may have changed.
/// </summary>
public enum ReviewCheckRunKinds
{
    Live,
    EvalOrDry,
}

/// <summary>
/// GitHub #202: what a check's detail page reads about the check across runs. Every read takes the <see cref="ReviewRunScope"/> the
/// caller resolved for its viewer, so a viewer sees only the runs (and findings) of repositories it may read.
/// </summary>
public interface IReviewCheckStore
{
    /// <summary>The check's findings in scope raised at or after <paramref name="since"/>, newest first, at most <paramref name="take"/>.</summary>
    Task<List<ReviewCheckFindingRow>> FindingsAsync(ReviewRunScope scope, string checkId, DateTime since, int take, ReviewCheckRunKinds kinds,
        CancellationToken ct);

    /// <summary>
    /// Top-level node outputs in scope started at or after <paramref name="since"/> whose JSON contains the JSON document
    /// <paramref name="contained"/> (jsonb containment, <c>@&gt;</c>; GitHub #213), newest first, at most <paramref name="take"/>.
    /// </summary>
    Task<List<ReviewCheckOutputRow>> OutputsContainingAsync(ReviewRunScope scope, string contained, DateTime since, int take,
        ReviewCheckRunKinds kinds, CancellationToken ct);
}
