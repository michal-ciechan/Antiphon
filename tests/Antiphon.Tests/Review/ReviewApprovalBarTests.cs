using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #91: the approval bar is separate from the posting bar.</summary>
[Category("Unit")]
public class ReviewApprovalBarTests
{
    [Test]
    public void Without_an_approval_bar_every_posted_open_finding_blocks()
    {
        var policy = new ReviewPolicySettings();
        ReviewRoundsPolicy.IsBlocking(Finding(ReviewSeverity.Minor, 0.9), 1, policy).ShouldBeTrue();
        ReviewRoundsPolicy.IsAdvice(Finding(ReviewSeverity.Minor, 0.9), 1, policy).ShouldBeFalse();
    }

    [Test]
    public void Below_the_approval_bar_a_posted_finding_is_advice_and_blockers_and_bypasses_still_block()
    {
        var policy = new ReviewPolicySettings { Approval = new() { BlockAtLeast = "major", BlockMinConfidence = 0.6 } };
        var minor = Finding(ReviewSeverity.Minor, 0.9);
        ReviewRoundsPolicy.IsBlocking(minor, 1, policy).ShouldBeFalse("a minor is below BlockAtLeast major");
        ReviewRoundsPolicy.IsAdvice(minor, 1, policy).ShouldBeTrue("it is still posted in round 1");
        ReviewRoundsPolicy.IsBlocking(Finding(ReviewSeverity.Major, 0.9), 1, policy).ShouldBeTrue();
        ReviewRoundsPolicy.IsBlocking(Finding(ReviewSeverity.Major, 0.55), 1, policy).ShouldBeFalse("under BlockMinConfidence");
        ReviewRoundsPolicy.IsBlocking(Finding(ReviewSeverity.Blocker, 0.1), 1, policy).ShouldBeTrue("an open blocker always blocks (D-21)");
        ReviewRoundsPolicy.IsBlocking(Finding(ReviewSeverity.Nit, 0.2, bypass: true), 1, policy).ShouldBeTrue("a bypass always blocks");
        ReviewRoundsPolicy.IsAdvice(Finding(ReviewSeverity.Minor, 0.9, ReviewFindingStatus.Fixed), 1, policy).ShouldBeFalse();
        var roundTwoNit = Finding(ReviewSeverity.Nit, 0.9);
        roundTwoNit.RoundRaised = 2;
        ReviewRoundsPolicy.IsAdvice(roundTwoNit, 2, policy).ShouldBeFalse("below round 2's posting bar: not posted");
        ReviewRoundsPolicy.IsAdvice(Finding(ReviewSeverity.Nit, 0.9), 2, policy)
            .ShouldBeTrue("GitHub #200: a round-1 nit keeps round 1's posting bar, and is below the approval bar");
    }

    [Test]
    public void A_repo_override_sets_its_own_approval_bar()
    {
        var policy = new ReviewPolicySettings
        {
            Repos = new(StringComparer.OrdinalIgnoreCase) { ["acme/alerts"] = new() { Approval = new() { BlockAtLeast = "major" } } },
        };
        ReviewRoundsPolicy.IsBlocking(Finding(ReviewSeverity.Minor, 0.9), 1, policy.ForRepo("acme/alerts").Policy).ShouldBeFalse();
        ReviewRoundsPolicy.IsBlocking(Finding(ReviewSeverity.Minor, 0.9), 1, policy.ForRepo("acme/widgets").Policy).ShouldBeTrue();
    }

    [Test]
    public void The_approval_body_lists_the_advice_it_approved_over()
    {
        ReviewDecideSteps.ApprovalBody(1, []).ShouldBe("Approved by Antiphon: round 1 is clean and no rule needs a human.");
        var minor = Finding(ReviewSeverity.Minor, 0.9);
        ReviewDecideSteps.ApprovalBody(1, [minor]).ShouldEndWith(
            "Approved over these open findings, below the approval bar (advice, not blocking):\n- F1 minor · `alerts/rule.yaml:4`: Gated on the wrong flag");
    }

    private static ReviewFinding Finding(ReviewSeverity severity, double confidence, ReviewFindingStatus status = ReviewFindingStatus.Open,
        bool bypass = false) => new()
    {
        Key = "F1",
        Severity = severity,
        Confidence = confidence,
        Status = status,
        BypassesRoundBar = bypass,
        FilePath = "alerts/rule.yaml",
        LineStart = 4,
        Title = "Gated on the wrong flag",
    };
}
