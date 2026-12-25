using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// GitHub #291: whether the PR's current change was reviewed before the bot may approve it. An iteration's own change was reviewed
/// when a reviewer that is not a shadow one reviewed it (its groups held a non-shadow group and its findings were collated), or when
/// simple-change rules explained it (GitHub #86). A delta that is relative to an earlier reviewed head (incremental, or an interdiff
/// after the base moved) reviewed only what changed since; the rest leans on that earlier iteration, which must be covered the same
/// way. A delta of 0 files (the same diff, after a base merge say) reviews nothing itself. A workflow with no grouping step reviews
/// with no model by design and is not checked.
/// </summary>
public static class ReviewCoverage
{
    /// <summary>Whether the workflow reviews with model reviewers at all.</summary>
    public static bool Applies(ReviewWalk walk) => walk.NodesOf(ReviewWorkflowSteps.GroupChecks).Count > 0;

    /// <summary>Why part of the change at the walk's head was never reviewed, or null when all of it was.</summary>
    public static async Task<string?> UnreviewedAsync(ReviewWalk walk, CancellationToken ct)
    {
        if (!Applies(walk))
            return null;
        var scope = await walk.ScopeAsync(ct);
        var iteration = walk.Iteration.Iteration;
        var (files, relative) = (scope.Files.Count, scope.Range.IsIncremental || scope.Interdiff is not null);
        // Each hop moves to an earlier iteration, so the walk back ends.
        while (true)
        {
            if (files != 0 && !Reviewed(walk, iteration))
                return Reason(walk, iteration);
            if (!relative)
                return null;
            if (walk.PreviousReviewedIteration(iteration) is not { } previous)
                return Reason(walk, iteration);
            iteration = previous.Iteration;
            (files, relative) = RecordedScope(walk, iteration);
        }
    }

    private static string Reason(ReviewWalk walk, int iteration) =>
        $"no reviewer that is not a shadow one reviewed the change at {ReviewIntake.Short(walk.HeadSha)}"
        + (iteration == walk.Iteration.Iteration ? "" : $" (iteration {iteration}, which this round's delta leans on, was not reviewed either)");

    /// <summary>A non-shadow reviewer group reviewed the iteration's change, or its simple-change rules explained it.</summary>
    private static bool Reviewed(ReviewWalk walk, int iteration)
    {
        if (ReviewWalk.Output<SimpleChangeOutput>(LatestIn(walk, "SimpleChange", iteration)) is { Simple: true })
            return true;
        return ReviewWalk.Output<GroupOutput>(LatestIn(walk, ReviewWorkflowSteps.GroupChecks, iteration)) is { } groups
            && groups.Groups.Any(g => !g.Shadow)
            && LatestIn(walk, ReviewWorkflowSteps.CollateFindings, iteration) is
                { Status: ReviewNodeStatus.Succeeded or ReviewNodeStatus.FailedContinued };
    }

    /// <summary>
    /// The file count delta recorded for an earlier iteration (-1 when it recorded none: it must then be reviewed itself), and
    /// whether that scope was relative to an earlier head.
    /// </summary>
    private static (int Files, bool Relative) RecordedScope(ReviewWalk walk, int iteration) =>
        ReviewWalk.Output<DeltaRecord>(LatestIn(walk, "Delta", iteration)) is { } delta
            ? (delta.Files ?? -1, delta.Range?.IsIncremental == true || delta.Interdiff is not null)
            : (-1, false);

    private static ReviewNodeExecution? LatestIn(ReviewWalk walk, string step, int iteration) =>
        walk.NodesOf(step).Select(id => walk.Latest(id, iteration: iteration)).OfType<ReviewNodeExecution>().MaxBy(n => n.Sequence);

    /// <summary>The parts of delta's output read here (the step writes range, interdiff and, since GitHub #291, files).</summary>
    private sealed record DeltaRecord(CodeHostRange? Range, System.Text.Json.JsonElement? Interdiff, int? Files);
}
