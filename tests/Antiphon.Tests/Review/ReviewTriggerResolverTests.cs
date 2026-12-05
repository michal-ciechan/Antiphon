using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class ReviewTriggerResolverTests
{
    private static readonly ReviewTriggerFacts Bob = new("bob", false, "main", [], "head");

    [Test]
    [Arguments("widget", "bob", "main", true, ReviewTrackedState.None, ReviewTriggerEvent.Opened, ReviewTriggerResult.StartRun, "default")]
    [Arguments("widget", "bob", "main", true, ReviewTrackedState.Open, ReviewTriggerEvent.Synchronize, ReviewTriggerResult.NewRound, "default")]
    [Arguments("widget", "alice", "main", true, ReviewTrackedState.None, ReviewTriggerEvent.Opened, ReviewTriggerResult.StartRun, "default")]
    [Arguments("widget", "alice", "main", true, ReviewTrackedState.Open, ReviewTriggerEvent.Synchronize, ReviewTriggerResult.UpdateRun, "alice")]
    [Arguments("widget", "alice", "main", true, ReviewTrackedState.Open, ReviewTriggerEvent.Recheck, ReviewTriggerResult.NewRound, null)]
    [Arguments("widget", "bob", "release/1.2", true, ReviewTrackedState.None, ReviewTriggerEvent.Opened, ReviewTriggerResult.Ignore, "widget")]
    [Arguments("docs", "bob", "main", true, ReviewTrackedState.None, ReviewTriggerEvent.Opened, ReviewTriggerResult.Ignore, "docs")]
    [Arguments("docs", "bob", "main", true, ReviewTrackedState.None, ReviewTriggerEvent.Review, ReviewTriggerResult.StartRun, "docs")]
    [Arguments("tools", "bob", "main", false, ReviewTrackedState.None, ReviewTriggerEvent.Opened, ReviewTriggerResult.Ignore, null)]
    [Arguments("tools", "bob", "main", false, ReviewTrackedState.None, ReviewTriggerEvent.Review, ReviewTriggerResult.StartRun, "default")]
    [Arguments("tools", "bob", "main", true, ReviewTrackedState.Open, ReviewTriggerEvent.Synchronize, ReviewTriggerResult.NewRound, "default")]
    [Arguments("tools", "bob", "main", false, ReviewTrackedState.Open, ReviewTriggerEvent.Synchronize, ReviewTriggerResult.NewRound, "default")]
    [Arguments("tools", "bob", "main", false, ReviewTrackedState.Open, ReviewTriggerEvent.Closed, ReviewTriggerResult.UpdateRun, null)]
    [Arguments("widget", "bob", "main", true, ReviewTrackedState.None, ReviewTriggerEvent.Synchronize, ReviewTriggerResult.StartRun, "default")]
    [Arguments("widget", "bob", "main", true, ReviewTrackedState.None, ReviewTriggerEvent.Edited, ReviewTriggerResult.StartRun, "default")]
    [Arguments("widget", "bob", "main", true, ReviewTrackedState.None, ReviewTriggerEvent.Labeled, ReviewTriggerResult.StartRun, "default")]
    [Arguments("widget", "bob", "main", true, ReviewTrackedState.None, ReviewTriggerEvent.Closed, ReviewTriggerResult.Ignore, null)]
    public void Resolves_worked_example(string repo, string author, string branch, bool enrolled, ReviewTrackedState tracked,
        ReviewTriggerEvent trigger, ReviewTriggerResult result, string? decidingKey)
    {
        var rules = new List<ReviewTriggerRule>();
        if (repo == "widget")
            rules.Add(Rule(ReviewTriggerScope.Repo, repo, new() { BaseBranches = ["main"] }));
        if (repo == "docs")
            rules.Add(Rule(ReviewTriggerScope.Repo, repo, new() { Start = ReviewStartMode.Label }));
        if (author == "alice")
            rules.Add(Rule(ReviewTriggerScope.User, author, new() { Updates = ReviewUpdateMode.Command }));
        var outcome = ReviewTriggerResolver.Decide(enrolled, tracked, Bob with { AuthorLogin = author, BaseRef = branch }, trigger, rules);
        outcome.Result.ShouldBe(result);
        outcome.DecidingRule?.Key.ShouldBe(decidingKey);
    }

    [Test]
    public void Resolves_defaults_and_legacy_config_filters()
    {
        var defaults = ReviewTriggerResolver.Decide(true, ReviewTrackedState.None, Bob, ReviewTriggerEvent.Opened, []);
        defaults.Effective.UpdateDebounceSeconds.ShouldBe(120);
        defaults.Effective.OptInLabel.ShouldBe("antiphon:review");
        var config = new Antiphon.Server.Application.Settings.ReviewPollingRepo
        {
            Repo = "acme/widget", BaseBranches = ["main"], RequireLabel = " review-me ",
            IncludePaths = ["src/**"], ExcludePaths = ["**/*.md"],
        };
        var rule = ReviewTriggerSnapshot.ConfigRule(config, "1");
        foreach (var (facts, eligible) in new[]
        {
            (Bob with { Labels = ["review-me"], ChangedPaths = ["src/main.cs"] }, true),
            (Bob with { Labels = ["review-me"], ChangedPaths = ["src/app.md"] }, false),
            (Bob with { Labels = ["review-me"], ChangedPaths = [] }, false),
            (Bob with { IsDraft = true, Labels = ["review-me"] }, false),
            (Bob with { BaseRef = "release", Labels = ["review-me"] }, false),
            (Bob with { Labels = ["review-me", "ANTIPHON:SKIP"] }, false),
            (Bob, false),
        })
        {
            var outcome = ReviewTriggerResolver.Decide(true, ReviewTrackedState.None, facts, ReviewTriggerEvent.Opened, [rule]);
            (outcome.Result == ReviewTriggerResult.StartRun).ShouldBe(eligible);
        }
    }

    [Test]
    public void Resolves_field_provenance_and_alias_across_sources()
    {
        var user = Rule(ReviewTriggerScope.User, "bob", new() { Start = ReviewStartMode.Auto });
        var org = Rule(ReviewTriggerScope.Org, "acme", new() { Updates = ReviewUpdateMode.Off });
        var repo = Rule(ReviewTriggerScope.Repo, "1", new() { IncludeDrafts = true });
        var config = Rule(ReviewTriggerScope.Repo, "1", new() { RequireLabel = "legacy", IncludeDrafts = false }, "configuration");
        var outcome = ReviewTriggerResolver.Decide(true, ReviewTrackedState.None, Bob with { IsDraft = true },
            ReviewTriggerEvent.Opened, [user, repo, org, config]);
        outcome.Result.ShouldBe(ReviewTriggerResult.StartRun);
        outcome.Provenance["start"].ShouldBe(user.Origin);
        outcome.Provenance["updates"].ShouldBe(org.Origin);
        outcome.Provenance["includeDrafts"].ShouldBe(repo.Origin);
        outcome.Provenance["optInLabel"].ShouldBe(config.Origin);
        outcome.Provenance["baseMoved"].Source.ShouldBe("default");
        outcome.Contributions.ShouldBe([org, config, repo, user]);
    }

    [Test]
    public void Only_instance_disables_unenrolled_commands_and_off_refuses_untracked_commands()
    {
        var disabled = Rule(ReviewTriggerScope.Instance, "default", new() { CommandsOnUnenrolledRepos = false });
        var off = Rule(ReviewTriggerScope.Repo, "1", new() { Start = ReviewStartMode.Off, CommandsOnUnenrolledRepos = true });
        ReviewTriggerResolver.Decide(false, ReviewTrackedState.None, Bob, ReviewTriggerEvent.Review, [disabled, off])
            .Result.ShouldBe(ReviewTriggerResult.Ignore);
        ReviewTriggerResolver.Decide(true, ReviewTrackedState.None, Bob, ReviewTriggerEvent.Review, [disabled, off])
            .Result.ShouldBe(ReviewTriggerResult.Refuse);
        ReviewTriggerResolver.Decide(false, ReviewTrackedState.None, Bob, ReviewTriggerEvent.Review, [off])
            .Result.ShouldBe(ReviewTriggerResult.Refuse);
    }

    [Test]
    public void Tracked_pr_events_are_never_ignored_even_when_unenrolled_and_off()
    {
        var rule = Rule(ReviewTriggerScope.Instance, "default", new()
        {
            Start = ReviewStartMode.Off, Updates = ReviewUpdateMode.Off, CommandsOnUnenrolledRepos = false,
        });
        foreach (var trigger in Enum.GetValues<ReviewTriggerEvent>())
        foreach (var track in new[] { ReviewTrackedState.Open, ReviewTrackedState.ClosedWithPr })
            ReviewTriggerResolver.Decide(false, track, Bob, trigger, [rule]).Result
                .ShouldBeOneOf(ReviewTriggerResult.NewRound, ReviewTriggerResult.UpdateRun);
        ReviewTriggerResolver.Decide(false, ReviewTrackedState.ClosedWithPr, Bob, ReviewTriggerEvent.Reopened, [rule])
            .Result.ShouldBe(ReviewTriggerResult.NewRound);
    }

    private static ReviewTriggerRule Rule(ReviewTriggerScope scope, string key, ReviewTriggerRuleSettings settings,
        string source = "database") => new(Guid.NewGuid(), new(scope, key, source, 2), settings);
}
