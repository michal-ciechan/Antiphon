using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #277: the "review is behind" PR comment names why no round starts by itself when the trigger policy says (a manual update
/// mode with its scope, a skip, a budget, an override, a failed automatic round), and the edit once the next round starts names it.
/// </summary>
[Category("Unit")]
public class ReviewBehindNoticeTests
{
    [Test]
    public void The_notice_names_the_head_and_the_refusing_rule_and_the_edit_names_the_round()
    {
        ReviewBehindNotice.Comment(new string('a', 40), null).ShouldBe(
            "**Antiphon review is behind**\n\nNew commits since the review (`aaaaaaa`); comment `/antiphon recheck` to review them.");
        ReviewBehindNotice.Comment(new string('a', 40), "Review skipped: release freeze (team web).").ShouldBe(
            "**Antiphon review is behind**\n\nNew commits since the review (`aaaaaaa`). No round starts by itself: Review skipped: release freeze "
            + "(team web). Comment `/antiphon recheck` to review them.");
        ReviewBehindNotice.Comment(new string('a', 40), ReviewBehindNotice.RoundFailed)
            .ShouldContain("No round starts by itself: the automatic round for these commits did not start. Comment");
        ReviewBehindNotice.CaughtUp(3, new string('b', 40)).ShouldBe(
            "~~**Antiphon review is behind**~~\n\nRound 3 is reviewing the new commits (`bbbbbbb`); no recheck is needed.");

        ReviewBehindNotice.Refusal(Outcome("New commits update the tracked run (repo acme/widgets)", ReviewUpdateMode.Command))
            .ShouldBe("New commits update the tracked run (repo acme/widgets); updates: Command");
        ReviewBehindNotice.Refusal(Outcome("Review skipped: release freeze", ReviewUpdateMode.Off)).ShouldBe("Review skipped: release freeze");
        ReviewBehindNotice.Refusal(Outcome("Daily round budget reached", ReviewUpdateMode.Auto)).ShouldBe("Daily round budget reached");
        ReviewBehindNotice.Overrides([new(Guid.NewGuid(), "github|1", "acme/widgets", 7, null,
                new ReviewRuleOrigin(ReviewTriggerScope.Repo, "github|1", "api"), ["updates"], "until the migration lands", "ops", DateTimeOffset.UtcNow)])
            .ShouldBe("a trigger override on this PR holds automatic rounds (updates by ops: `until the migration lands`)");
    }

    private static ReviewTriggerOutcome Outcome(string reason, ReviewUpdateMode updates) =>
        new(ReviewTriggerResult.UpdateRun, reason, null, new ReviewTriggerRuleSettings { Updates = updates },
            new Dictionary<string, ReviewRuleOrigin>(), []);
}
