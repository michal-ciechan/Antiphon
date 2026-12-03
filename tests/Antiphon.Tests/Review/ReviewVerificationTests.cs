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
    public void Facts_control_drops_and_worth_controls_minor_placement(
        ReviewSeverity severity, bool bypass, double? facts, double? worth, string expected)
    {
        ReviewReviewSteps.VerifyOutcome(severity, bypass, new(facts, worth, null, null), new ReviewPolicySettings())
            .ShouldBe(expected);
    }
}
