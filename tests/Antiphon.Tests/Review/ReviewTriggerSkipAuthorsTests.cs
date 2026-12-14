using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2484 (GitHub #272): <c>skipAuthors</c> on org, team and repo trigger rules keeps automatic reviews off PRs
/// opened by excluded accounts, decided from the payload's author login alone.
/// </summary>
[Category("Unit")]
public sealed class ReviewTriggerSkipAuthorsTests
{
    private static ReviewTriggerFacts By(string login) => new(login, false, "main", [], "head");

    [Test]
    public void Excluded_author_is_not_reviewed_and_the_reason_names_the_rule()
    {
        var org = Rule(ReviewTriggerScope.Org, "acme", new() { SkipAuthors = ["dependency-bot", "*[bot]"] });

        var bot = Decide(By("dependabot[bot]"), org);
        bot.Result.ShouldBe(ReviewTriggerResult.Ignore);
        bot.Reason.ShouldBe("Not reviewed: author is excluded (org acme)");
        bot.DecidingRule.ShouldBe(org.Origin);

        Decide(By("Dependency-Bot"), org).Result.ShouldBe(ReviewTriggerResult.Ignore);
        Decide(By("ai-coder"), org).Result.ShouldBe(ReviewTriggerResult.StartRun);
        // "[bot]" is literal text, not a character class: "botanist" ends in "t" and must still be reviewed.
        Decide(By("botanist"), org).Result.ShouldBe(ReviewTriggerResult.StartRun);
        Decide(By("dependency-bot-2"), org).Result.ShouldBe(ReviewTriggerResult.StartRun);
    }

    [Test]
    public void Team_reason_and_a_repo_rule_replaces_the_inherited_list()
    {
        var team = Rule(ReviewTriggerScope.Team, "acme/payments", new() { SkipAuthors = ["renovate*"] }) with { IsLayerTeam = true };
        Decide(By("renovate-bot"), team).Reason.ShouldBe("Not reviewed: author is excluded (team acme/payments)");

        var repo = Rule(ReviewTriggerScope.Repo, "acme/widgets", new() { SkipAuthors = [] });
        var outcome = Decide(By("renovate-bot"), team, repo);
        outcome.Result.ShouldBe(ReviewTriggerResult.StartRun);
        outcome.Provenance["skipAuthors"].ShouldBe(repo.Origin);
    }

    [Test]
    public void A_review_command_still_starts_a_run_for_an_excluded_author()
    {
        var org = Rule(ReviewTriggerScope.Org, "acme", new() { SkipAuthors = ["*[bot]"] });
        ReviewTriggerResolver.Decide(true, ReviewTrackedState.None, By("dependabot[bot]"), ReviewTriggerEvent.Review, [org])
            .Result.ShouldBe(ReviewTriggerResult.StartRun);
    }

    [Test]
    public void Repo_file_reads_skipAuthors()
    {
        var file = ReviewTriggerRepoFile.Parse("head", "triggers:\n  skipAuthors: [dependency-bot, '*[bot]']",
            DateTimeOffset.UnixEpoch, null);
        file.Error.ShouldBeNull();
        file.Warnings.ShouldBeEmpty();
        file.Triggers!.SkipAuthors.ShouldBe(["dependency-bot", "*[bot]"]);
    }

    [Test]
    public void Settings_accept_org_team_and_repo_and_refuse_user_scope_and_blank_entries()
    {
        foreach (var scope in new[] { ReviewTriggerScope.Org, ReviewTriggerScope.Team, ReviewTriggerScope.Repo })
            Should.NotThrow(() => ReviewTriggerEndpoints.ValidateSettings(scope,
                new() { SkipAuthors = ["*[bot]"], LockedFields = ["skipAuthors"] }));

        Should.Throw<BadRequestException>(() => ReviewTriggerEndpoints.ValidateSettings(ReviewTriggerScope.User,
            new() { SkipAuthors = ["*[bot]"] }));
        Should.Throw<BadRequestException>(() => ReviewTriggerEndpoints.ValidateSettings(ReviewTriggerScope.Instance,
            new() { SkipAuthors = ["*[bot]"] }));
        Should.Throw<BadRequestException>(() => ReviewTriggerEndpoints.ValidateSettings(ReviewTriggerScope.Org,
            new() { SkipAuthors = ["dependency-bot", " "] }));
    }

    private static ReviewTriggerOutcome Decide(ReviewTriggerFacts facts, params ReviewTriggerRule[] rules) =>
        ReviewTriggerResolver.Decide(true, ReviewTrackedState.None, facts, ReviewTriggerEvent.Opened, rules);

    private static ReviewTriggerRule Rule(ReviewTriggerScope scope, string key, ReviewTriggerRuleSettings settings) =>
        new(Guid.NewGuid(), new(scope, key, "database", 1), settings);
}
