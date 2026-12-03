using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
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
}
