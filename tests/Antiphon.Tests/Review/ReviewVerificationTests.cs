using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public class ReviewVerificationTests
{
    [Test]
    [Arguments(ReviewSeverity.Minor, false, 0.9, 0.1, "summary-only")]
    [Arguments(ReviewSeverity.Major, false, 0.9, 0.1, "kept")]
    [Arguments(ReviewSeverity.Blocker, false, 0.1, 0.9, "dropped")]
    [Arguments(ReviewSeverity.Minor, true, 0.1, 0.1, "kept")]
    [Arguments(ReviewSeverity.Minor, false, null, 0.1, "unverified")]
    [Arguments(ReviewSeverity.Minor, true, null, 0.1, "unverified")]
    [Arguments(ReviewSeverity.Minor, false, 0.9, null, "kept")]
    [Arguments(ReviewSeverity.Minor, false, 0.5, 0.5, "kept")]
    public void Facts_control_drops_and_worth_controls_minor_placement(
        ReviewSeverity severity, bool bypass, double? facts, double? worth, string expected)
    {
        ReviewReviewSteps.VerifyOutcome(severity, bypass, new(facts, worth, null, null), new ReviewPolicySettings())
            .ShouldBe(expected);
    }

    [Test]
    public void Repository_thresholds_override_independently_and_inherit_the_legacy_facts_fallback()
    {
        var settings = new ReviewPolicySettings { VerifyDropBelow = 0.6, WorthSummaryBelow = 0.3 };
        settings.Repos["acme/*"] = new() { FactsDropBelow = 0.4 };
        settings.Repos["acme/exact"] = new() { WorthSummaryBelow = 0.8 };
        var assessment = new ReviewVerification(0.55, 0.5, null, null);

        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Minor, false, assessment, settings.ForRepo("acme/exact").Policy)
            .ShouldBe("dropped");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Minor, false, assessment with { Facts = 0.6 }, settings.ForRepo("acme/exact").Policy)
            .ShouldBe("summary-only");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Minor, false, assessment, settings.ForRepo("acme/other").Policy)
            .ShouldBe("kept");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Minor, false, assessment, settings.ForRepo("other/repo").Policy)
            .ShouldBe("dropped");
    }

    [Test]
    public void Invalid_thresholds_report_their_configuration_keys()
    {
        var settings = new ReviewPolicySettings { FactsDropBelow = double.NaN, WorthSummaryBelow = 0 };
        settings.Repos["acme/repo"] = new() { FactsDropBelow = 1, WorthSummaryBelow = 1.1 };

        ReviewPolicySettingsValidator.Problems(settings).ShouldBe([
            "Review:Policy:FactsDropBelow must be between 0 and 1.",
            "Review:Policy:Repos:acme/repo:WorthSummaryBelow must be between 0 and 1.",
        ]);
    }

    [Test]
    public void C267_a_major_below_the_opt_in_worth_floor_is_advice_and_blockers_and_bypass_findings_are_kept()
    {
        var off = new ReviewPolicySettings();
        var on = new ReviewPolicySettings { WorthAdviceBelow = 0.3 };
        var intended = new ReviewVerification(0.85, 0.1, "holds", "The PR description says it is a stated design choice.");

        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Major, false, intended, off).ShouldBe("kept", "#108: off by default, a major whose facts hold is kept");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Major, false, intended, on).ShouldBe("advice");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Major, false, intended with { Worth = 0.3 }, on).ShouldBe("kept", "below, not at, the floor");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Blocker, false, intended, on).ShouldBe("kept");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Major, true, intended, on).ShouldBe("kept");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Minor, false, intended, on).ShouldBe("summary-only", "minors keep WorthSummaryBelow");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Major, false, intended with { Facts = 0.2 }, on).ShouldBe("dropped");

        var repo = new ReviewPolicySettings();
        repo.Repos["acme/policy"] = new() { WorthAdviceBelow = 0.2 };
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Major, false, intended, repo.ForRepo("acme/policy").Policy).ShouldBe("advice");
        ReviewReviewSteps.VerifyOutcome(ReviewSeverity.Major, false, intended, repo.ForRepo("acme/other").Policy).ShouldBe("kept");
    }

    [Test]
    public void C267_a_worth_advice_major_never_blocks_is_advice_and_its_placement_names_the_floor()
    {
        var policy = new ReviewPolicySettings { WorthAdviceBelow = 0.3 };
        var major = new ReviewFinding
        {
            Key = "F2", Severity = ReviewSeverity.Major, Confidence = 0.95, Status = ReviewFindingStatus.Open, FilePath = "policy.yaml",
            LineStart = 3, Title = "Settings move to tooling",
        };
        ReviewRoundsPolicy.IsBlocking(major, 2, policy).ShouldBeTrue("not flagged: an above-bar open major blocks");

        major.Flags.Add(ReviewRoundsPolicy.WorthAdviceFlag);
        ReviewRoundsPolicy.IsBlocking(major, 2, policy).ShouldBeFalse();
        ReviewRoundsPolicy.IsAdvice(major, 2, policy).ShouldBeTrue("posted and open, but advice");
        major.Status = ReviewFindingStatus.Dismissed;
        ReviewRoundsPolicy.IsBlocking(major, 2, policy).ShouldBeFalse();

        var verification = new ReviewVerification(0.85, 0.1, null, null);
        ReviewFindingPlacementView.WorthDemoted(major, policy, verification).ShouldBe((0.1, 0.3));
        ReviewFindingPlacementView.WorthDemoted(major, new ReviewPolicySettings(), verification).ShouldBeNull("off: a major is never demoted");
        ReviewFindingPlacementView.AdviceNote(major, new ReviewPolicySettings { WorthAdviceBelow = 0.3, WorthDemotedInline = true }, verification)
            .ShouldBe("Advice: the verifier rated it worth 0.10, below 0.30.");
    }

    [Test]
    public void C267_an_out_of_range_advice_floor_reports_its_key()
    {
        var settings = new ReviewPolicySettings { WorthAdviceBelow = 1.5 };
        settings.Repos["acme/repo"] = new() { WorthAdviceBelow = -0.1 };

        ReviewPolicySettingsValidator.Problems(settings).ShouldBe([
            "Review:Policy:WorthAdviceBelow must be between 0 and 1.",
            "Review:Policy:Repos:acme/repo:WorthAdviceBelow must be between 0 and 1.",
        ]);
    }
}
