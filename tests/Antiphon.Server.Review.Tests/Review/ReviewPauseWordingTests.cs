using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #297: how a pause with an auto-resume time is worded (the trigger reason, the "paused" commit status, the auto-resume PR
/// comment) and the runs list's <c>paused:</c> qualifier.
/// </summary>
[Category("Unit")]
public sealed class ReviewPauseWordingTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    private static ReviewTriggerOverride Pause(string reason, DateTimeOffset? until = null) =>
        new(Guid.NewGuid(), "repo-1", "acme/api", 7, null, new(ReviewTriggerScope.Instance, "", "default", null), [ReviewPause.Field],
            reason, "bob", At.AddDays(-1), ExpiresAt: until);

    [Test]
    public void C297_the_reason_names_the_auto_resume_time_and_the_status_says_paused()
    {
        ReviewPause.When(At).ShouldBe("Thu 17 Dec 09:00 UTC");
        ReviewPause.Describe(Pause("pairing")).ShouldBe("Automatic rounds paused by bob: `pairing`");
        ReviewPause.Describe(Pause(ReviewPause.CommandReason, At)).ShouldBe("Automatic rounds paused by bob (until Thu 17 Dec 09:00 UTC)");

        ReviewPause.StatusDescriptionOf(ReviewPause.Describe(Pause("pairing", At)))
            .ShouldBe("Automatic review paused by bob; Review latest changes or /antiphon recheck");
        ReviewPause.StatusDescriptionOf("Updates are manual by the repo rule").ShouldBeNull("not a pause");
        ReviewPause.StatusDescriptionOf(null).ShouldBeNull();
        ReviewPause.StatusDescription(new string('x', 200)).Length.ShouldBe(140, "a commit status description is at most 140 characters");

        var comment = ReviewPoller.AutoResumeComment(Pause("pairing", At));
        comment.ShouldContain("Automatic review rounds resumed");
        comment.ShouldContain("The pause by bob ended at Thu 17 Dec 09:00 UTC");
    }

    [Test]
    public void C297_paused_filters_runs_whose_pull_request_is_paused()
    {
        var subject = ReviewRunQueryTests.Subject(1, "dana", "acme/api", "t");
        var paused = new ReviewRunSummaryDto
        {
            Id = Guid.NewGuid(), Subject = subject, Status = ReviewRunStatus.AwaitingFixes, Stage = ReviewStage.Review, Round = 1, BotOnlyRounds = 0,
            NeedsHumanApproval = null, OpenFindings = 0, OpenBlockers = 0, OpenMajors = 0, OpenNits = 0, Models = [], CostUsd = 0, CostActualUsd = 0,
            CostEstimatedUsd = 0, BlastRadius = null, StartedAt = At.UtcDateTime.AddHours(-1), UpdatedAt = At.UtcDateTime, WaitingOn = null,
            OpenGate = null, Paused = new ReviewRunPauseDto("bob", At, "pairing", At.AddHours(4)),
        };
        var running = ReviewRunQueryTests.Run(ReviewRunQueryTests.Subject(2, "dana", "acme/api", "u"), ReviewRunStatus.AwaitingFixes);
        var context = ReviewQueryContext.Empty(At.UtcDateTime);
        ReviewRunQuery.Parse("paused:true").Matches(paused, context).ShouldBeTrue();
        ReviewRunQuery.Parse("paused:true").Matches(running, context).ShouldBeFalse();
        ReviewRunQuery.Parse("paused:false").Matches(running, context).ShouldBeTrue();
        ReviewRunQuery.Parse("-paused:true").Matches(paused, context).ShouldBeFalse();
        ReviewRunQuery.Qualifiers.ShouldContain("paused");
    }
}
