using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #209: which earlier run on the same PR head blocks a new run without newRun, and how the refusal names its outcome.</summary>
[Category("Unit")]
public class ReviewHeadRunRuleTests
{
    private static ReviewHeadRunRow Run(bool dry, ReviewRunStatus status, params string[] kinds) =>
        new(Guid.NewGuid(), dry, status, kinds.Select(k => $$"""{"at":"2026-12-08T09:51:00Z","kind":"{{k}}","sha":"{{new string('b', 40)}}","summary":"x"}""").ToList(),
            DateTime.UtcNow);

    [Test]
    public void An_open_run_or_a_live_run_that_did_not_fail_blocks_a_live_and_a_dry_run()
    {
        foreach (var dryRequest in new[] { false, true })
        {
            ReviewHeadRunRule.Blocks(Run(false, ReviewRunStatus.Running), dryRequest).ShouldBeTrue();
            ReviewHeadRunRule.Blocks(Run(true, ReviewRunStatus.Running), dryRequest).ShouldBeTrue("an open dry run is open");
            foreach (var finished in new[] { ReviewRunStatus.Approved, ReviewRunStatus.AwaitingMerge, ReviewRunStatus.Merged, ReviewRunStatus.Closed })
                ReviewHeadRunRule.Blocks(Run(false, finished), dryRequest).ShouldBeTrue(finished.ToString());
            ReviewHeadRunRule.Blocks(Run(false, ReviewRunStatus.Failed), dryRequest).ShouldBeFalse("a failed run posted no outcome");
        }
    }

    [Test]
    public void A_published_dry_run_counts_as_a_live_outcome_and_a_repeated_dry_run_is_blocked_by_any_earlier_dry_run()
    {
        // The issue's case: a dry run published with its approval, then a live run on the same head.
        ReviewHeadRunRule.Blocks(Run(true, ReviewRunStatus.Closed, "review", "approve", "published", "published-approval"), dryRun: false).ShouldBeTrue();
        ReviewHeadRunRule.Blocks(Run(true, ReviewRunStatus.Closed, "approve", "promoted"), dryRun: false).ShouldBeTrue();
        ReviewHeadRunRule.Blocks(Run(true, ReviewRunStatus.Closed, "review", "approve"), dryRun: false).ShouldBeFalse("an unpublished dry run posted nothing");
        ReviewHeadRunRule.Blocks(Run(true, ReviewRunStatus.Closed, "review", "approve"), dryRun: true).ShouldBeTrue("a repeated dry run needs newRun");
        ReviewHeadRunRule.Blocks(Run(true, ReviewRunStatus.Failed, "review"), dryRun: true).ShouldBeFalse();
    }

    [Test]
    public void The_newest_blocking_run_is_named_with_how_it_ended()
    {
        var failed = Run(false, ReviewRunStatus.Failed);
        var published = Run(true, ReviewRunStatus.Closed, "published-approval");
        var older = Run(false, ReviewRunStatus.Approved);
        ReviewHeadRunRule.Blocking([failed, published, older], dryRun: false).ShouldBe(published);
        ReviewHeadRunRule.Blocking([failed], dryRun: false).ShouldBeNull();

        ReviewHeadRunRule.Outcome(published).ShouldBe("dry run, published (Closed)");
        ReviewHeadRunRule.Outcome(older).ShouldBe("Approved");
        ReviewHeadRunRule.Outcome(Run(false, ReviewRunStatus.AtGate)).ShouldBe("open (AtGate)");
        ReviewHeadRunRule.Outcome(Run(true, ReviewRunStatus.Closed, "review")).ShouldBe("dry run, Closed");
    }
}
