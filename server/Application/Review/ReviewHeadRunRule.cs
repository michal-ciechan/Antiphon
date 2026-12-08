using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #209: a second run on the same pull request head is an explicit choice. An earlier run of the same repo, PR and head SHA blocks a
/// new one unless the request says <c>newRun: true</c>, when it
/// <list type="bullet">
/// <item>is still open (queued, running, awaiting fixes or at a gate; live or dry);</item>
/// <item>is a live run that did not fail (it reviewed, approved, merged or was closed after posting);</item>
/// <item>is a dry run whose writes were published (a published review or approval, or a promotion): that is a live outcome;</item>
/// <item>is a dry run that did not fail, and the new request is a dry run too (a repeated dry run).</item>
/// </list>
/// A failed run never blocks, nor does a finished, unpublished dry run block a live run.
/// </summary>
public static class ReviewHeadRunRule
{
    public const string ErrorCode = "review_run_exists_for_head";

    private static readonly ReviewRunStatus[] Active =
        [ReviewRunStatus.Queued, ReviewRunStatus.Running, ReviewRunStatus.AwaitingFixes, ReviewRunStatus.AtGate];

    /// <summary>The newest earlier run (<paramref name="runs"/> are newest first) that blocks a new run, or null.</summary>
    public static ReviewHeadRunRow? Blocking(IEnumerable<ReviewHeadRunRow> runs, bool dryRun) => runs.FirstOrDefault(r => Blocks(r, dryRun));

    public static bool Blocks(ReviewHeadRunRow run, bool dryRun) =>
        Active.Contains(run.Status)
        || (!run.DryRun && run.Status != ReviewRunStatus.Failed)
        || (run.DryRun && ReviewHeadRunQueries.HasPostedOutcome(run.DryRunWrites))
        || (dryRun && run.DryRun && run.Status != ReviewRunStatus.Failed);

    /// <summary>How the earlier run ended, for the refusal: <c>open (Running)</c>, <c>Approved</c>, <c>dry run, published</c>, …</summary>
    public static string Outcome(ReviewHeadRunRow run)
    {
        var open = Active.Contains(run.Status);
        if (!run.DryRun)
            return open ? $"open ({run.Status})" : run.Status.ToString();
        if (ReviewHeadRunQueries.HasPostedOutcome(run.DryRunWrites))
            return $"dry run, published ({run.Status})";
        return open ? $"dry run, open ({run.Status})" : $"dry run, {run.Status}";
    }
}
