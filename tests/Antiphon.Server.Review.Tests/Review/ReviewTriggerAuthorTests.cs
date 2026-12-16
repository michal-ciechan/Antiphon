using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #272: trigger rules that leave out (or only review) PRs by given authors.</summary>
[Category("Unit")]
public sealed class ReviewTriggerAuthorTests
{
    [Test]
    [Arguments("dependabot[bot]", "*[bot]", true)]
    [Arguments("Dependabot[bot]", "dependabot[bot]", true)]
    [Arguments("dependabot", "*[bot]", false)]
    [Arguments("copilot-swe-agent[bot]", "copilot-*", true)]
    [Arguments("abc", "a?c", true)]
    [Arguments("abbc", "a?c", false)]
    [Arguments("xxaxxbxx", "*a*b*", true)]
    [Arguments("xxbxxaxx", "*a*b", false)]
    [Arguments("renovate", "renovate", true)]
    [Arguments("renovate-fork", "renovate", false)]
    [Arguments("anyone", "*", true)]
    public void C272_patterns_match_the_whole_login_with_star_and_question_mark(string login, string pattern, bool expected) =>
        ReviewTriggerAuthors.Matches(login, pattern).ShouldBe(expected);

    [Test]
    public void C272_patterns_are_logins_with_wildcards_and_no_repeats()
    {
        ReviewTriggerAuthors.IsValid(null).ShouldBeTrue();
        ReviewTriggerAuthors.IsValid(["dependency-bot", "*[bot]", "svc_account.1?"]).ShouldBeTrue();
        ReviewTriggerAuthors.IsValid(["two words"]).ShouldBeFalse();
        ReviewTriggerAuthors.IsValid([""]).ShouldBeFalse();
        ReviewTriggerAuthors.IsValid(["bot", "BOT"]).ShouldBeFalse();
        ReviewTriggerAuthors.IsValid(["a/b"]).ShouldBeFalse();
    }

    [Test]
    public void C272_excluded_authors_get_no_automatic_review_but_commands_and_tracked_prs_still_work()
    {
        var org = Rule(ReviewTriggerScope.Org, "acme", new() { SkipAuthors = ["dependency-bot", "*[bot]"] });
        var bot = Decide("dependabot[bot]", ReviewTriggerEvent.Opened, ReviewTrackedState.None, org);
        bot.Result.ShouldBe(ReviewTriggerResult.Ignore);
        bot.Reason.ShouldBe("Not reviewed: author is excluded (org acme)");
        bot.DecidingRule.ShouldBe(org.Origin);
        Decide("dependency-bot", ReviewTriggerEvent.Opened, ReviewTrackedState.None, org).Result.ShouldBe(ReviewTriggerResult.Ignore);
        Decide("copilot-agent", ReviewTriggerEvent.Opened, ReviewTrackedState.None, org).Result.ShouldBe(ReviewTriggerResult.StartRun);
        Decide("dependabot[bot]", ReviewTriggerEvent.Review, ReviewTrackedState.None, org).Result.ShouldBe(ReviewTriggerResult.StartRun);
        Decide("dependabot[bot]", ReviewTriggerEvent.Synchronize, ReviewTrackedState.Open, org).Result
            .ShouldBe(ReviewTriggerResult.NewRound);

        // A more specific rule's list replaces the broader one; an empty list clears it.
        var team = Rule(ReviewTriggerScope.Team, "acme/payments", new() { SkipAuthors = [] }) with { IsLayerTeam = true };
        Decide("dependabot[bot]", ReviewTriggerEvent.Opened, ReviewTrackedState.None, org, team).Result.ShouldBe(ReviewTriggerResult.StartRun);
        var locked = org with { Settings = org.Settings with { LockedFields = ["skipAuthors"] } };
        var blocked = Decide("dependabot[bot]", ReviewTriggerEvent.Opened, ReviewTrackedState.None, locked, team);
        blocked.Result.ShouldBe(ReviewTriggerResult.Ignore);
        blocked.Blocked!.ShouldContain(field => field.Field == "skipAuthors");

        var only = Rule(ReviewTriggerScope.Repo, "widgets", new() { OnlyAuthors = ["copilot-*", "alice"] });
        var outsider = Decide("bob", ReviewTriggerEvent.Opened, ReviewTrackedState.None, only);
        outsider.Result.ShouldBe(ReviewTriggerResult.Ignore);
        outsider.Reason.ShouldBe("Not reviewed: author is not included (repo widgets)");
        Decide("Alice", ReviewTriggerEvent.Opened, ReviewTrackedState.None, only).Result.ShouldBe(ReviewTriggerResult.StartRun);
        Decide("copilot-agent", ReviewTriggerEvent.Opened, ReviewTrackedState.None, only).Result.ShouldBe(ReviewTriggerResult.StartRun);
        Decide("copilot-agent", ReviewTriggerEvent.Opened, ReviewTrackedState.None,
            only with { Settings = only.Settings with { SkipAuthors = ["copilot-agent"] } }).Reason
            .ShouldBe("Not reviewed: author is excluded (repo widgets)");
    }

    [Test]
    public void C272_the_repo_file_takes_author_filters_and_rejects_invalid_ones()
    {
        var file = ReviewTriggerRepoFile.Parse("one", "triggers: { skipAuthors: ['*[bot]'], onlyAuthors: [alice] }",
            DateTimeOffset.UnixEpoch, null);
        file.Error.ShouldBeNull();
        file.Triggers!.SkipAuthors.ShouldBe(["*[bot]"]);
        file.Triggers.OnlyAuthors.ShouldBe(["alice"]);
        var invalid = ReviewTriggerRepoFile.Parse("two", "triggers: { skipAuthors: ['two words'] }", DateTimeOffset.UnixEpoch, file);
        invalid.Error.ShouldNotBeNull().ShouldContain("skipAuthors");
        invalid.Triggers.ShouldBe(file.Triggers);
    }

    private static ReviewTriggerOutcome Decide(string author, ReviewTriggerEvent trigger, ReviewTrackedState tracked,
        params ReviewTriggerRule[] rules) =>
        ReviewTriggerResolver.Decide(true, tracked, new(author, false, "main", [], "head"), trigger, rules);

    private static ReviewTriggerRule Rule(ReviewTriggerScope scope, string key, ReviewTriggerRuleSettings settings) =>
        new(Guid.NewGuid(), new(scope, key, "database", 2), settings);
}
