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
    public void Combines_files_by_most_active_behavior_and_names_the_deciding_file()
    {
        var repo = Rule(ReviewTriggerScope.Repo, "widgets", new()
        {
            Updates = ReviewUpdateMode.Command, UpdateDebounceSeconds = 90, BaseMoved = ReviewBaseMovedMode.Off,
            Paths =
            [
                new() { Match = ["docs/**"], Start = ReviewStartMode.Off },
                new() { Match = ["services/payments/"], Updates = ReviewUpdateMode.Auto,
                    UpdateDebounceSeconds = 30, BaseMoved = ReviewBaseMovedMode.Auto },
            ],
        });
        var docs = ReviewTriggerResolver.Decide(true, ReviewTrackedState.None,
            Bob with { ChangedPaths = ["docs/readme.md"] }, ReviewTriggerEvent.Opened, [repo]);
        docs.Result.ShouldBe(ReviewTriggerResult.Ignore);
        docs.DecidingFile.ShouldBe("docs/readme.md");
        docs.Files!.ShouldHaveSingleItem().MatchedPathRuleIndex.ShouldBe(0);

        var mixed = Bob with { ChangedPaths = ["docs/readme.md", "src/app.cs", "services/payments/new/charge.cs"] };
        var start = ReviewTriggerResolver.Decide(true, ReviewTrackedState.None, mixed, ReviewTriggerEvent.Opened, [repo]);
        start.Result.ShouldBe(ReviewTriggerResult.StartRun);
        start.DecidingFile.ShouldBe("src/app.cs");
        var update = ReviewTriggerResolver.Decide(true, ReviewTrackedState.Open, mixed, ReviewTriggerEvent.Synchronize, [repo]);
        update.Result.ShouldBe(ReviewTriggerResult.NewRound);
        update.Effective.UpdateDebounceSeconds.ShouldBe(30);
        update.Effective.BaseMoved.ShouldBe(ReviewBaseMovedMode.Auto);
        update.DecidingFile.ShouldBe("services/payments/new/charge.cs");
        update.DecidingFiles!["updateDebounceSeconds"].ShouldBe(update.DecidingFile);
        update.DecidingFiles["baseMoved"].ShouldBe(update.DecidingFile);
    }

    [Test]
    public void Matches_owner_and_path_together_then_applies_direct_owner_user_and_pr_author_rules()
    {
        const string file = "payments/main.cs";
        var facts = Bob with
        {
            ChangedPaths = [file],
            FileOwners = new Dictionary<string, ReviewTriggerFileOwners> { [file] = new(["@acme/payments"], ["alice"], "CODEOWNERS") },
        };
        var org = Rule(ReviewTriggerScope.Org, "acme", new() { Start = ReviewStartMode.Off, Updates = ReviewUpdateMode.Off });
        var team = Rule(ReviewTriggerScope.Team, "acme/payments", new() { AppliesTo = ["owners"], Start = ReviewStartMode.Command });
        var layer = Rule(ReviewTriggerScope.Team, "acme/platform", new() { Updates = ReviewUpdateMode.Command }) with { IsLayerTeam = true };
        var repo = Rule(ReviewTriggerScope.Repo, "widgets", new()
        {
            Paths =
            [
                new() { Match = ["payments/"], Owners = ["@acme/payments"], Start = ReviewStartMode.Auto },
                new() { Match = ["docs/"], Owners = ["@acme/payments"], Start = ReviewStartMode.Off },
            ],
        });
        var owner = Rule(ReviewTriggerScope.User, "alice", new() { AppliesTo = ["owners"], Updates = ReviewUpdateMode.Auto });
        var author = Rule(ReviewTriggerScope.User, "bob", new() { Updates = ReviewUpdateMode.Off });

        ReviewTriggerResolver.Decide(true, ReviewTrackedState.None, facts, ReviewTriggerEvent.Opened, [org, team, layer])
            .Effective.Start.ShouldBe(ReviewStartMode.Command);
        var outcome = ReviewTriggerResolver.Decide(true, ReviewTrackedState.None, facts, ReviewTriggerEvent.Opened,
            [org, team, layer, repo, owner, author]);
        outcome.Result.ShouldBe(ReviewTriggerResult.StartRun);
        var row = outcome.Files!.ShouldHaveSingleItem();
        row.MatchedPathRuleIndex.ShouldBe(0);
        row.Updates.ShouldBe(ReviewUpdateMode.Auto);
        row.Owners!.Users.ShouldBe(["alice"]);
        outcome.Effective.Updates.ShouldBe(ReviewUpdateMode.Off);
        outcome.DecidingFiles!.ContainsKey("updates").ShouldBeFalse();
    }

    [Test]
    public void Last_path_entry_wins_and_locked_fields_require_a_user_reason()
    {
        var facts = Bob with { ChangedPaths = ["docs/guide.md"] };
        var repo = Rule(ReviewTriggerScope.Repo, "widgets", new()
        {
            Paths = [new() { Match = ["docs/**"], Start = ReviewStartMode.Label },
                new() { Match = ["*.md"], Start = ReviewStartMode.Off }],
        });
        var locked = Rule(ReviewTriggerScope.Org, "acme", new() { Start = ReviewStartMode.Auto, LockedFields = ["start"] });
        var author = Rule(ReviewTriggerScope.User, "bob", new() { Start = ReviewStartMode.Off, Reason = "Maintaining docs" });
        var last = Decide(repo);
        last.Files!.ShouldHaveSingleItem().MatchedPathRuleIndex.ShouldBe(1);
        last.Effective.Start.ShouldBe(ReviewStartMode.Off);
        var protectedStart = Decide(locked, repo, author with { Settings = author.Settings with { Reason = null } });
        protectedStart.Result.ShouldBe(ReviewTriggerResult.StartRun);
        protectedStart.Blocked!.ShouldContain(blocked => blocked.Attempt == repo.Origin && blocked.Field == "start");
        Decide(locked, repo, author).Result.ShouldBe(ReviewTriggerResult.Ignore);

        ReviewTriggerOutcome Decide(params ReviewTriggerRule[] rules) =>
            ReviewTriggerResolver.Decide(true, ReviewTrackedState.None, facts, ReviewTriggerEvent.Opened, rules);
    }

    [Test]
    public void Evaluates_at_most_3000_files_and_returns_at_most_200_rows()
    {
        var repo = Rule(ReviewTriggerScope.Repo, "widgets", new() { Paths = [new() { Match = ["docs/**"], Start = ReviewStartMode.Off }] });
        var paths = Enumerable.Range(0, 3000).Select(i => $"docs/{i}.md").Append("src/ignored.cs").ToArray();
        var outcome = ReviewTriggerResolver.Decide(true, ReviewTrackedState.None, Bob with { ChangedPaths = paths }, ReviewTriggerEvent.Opened, [repo]);
        outcome.Result.ShouldBe(ReviewTriggerResult.Ignore);
        outcome.FilesCutShort.ShouldBeTrue();
        outcome.Reason.ShouldContain("cut short");
        outcome.ChangedFileCount.ShouldBe(3001);
        outcome.EvaluatedPathCount.ShouldBe(3000);
        outcome.Files!.Count.ShouldBe(200);
        outcome.DecidingFile.ShouldBe("docs/0.md");
    }

    [Test]
    public void Repo_file_path_entries_survive_invalid_revisions()
    {
        var valid = ReviewTriggerRepoFile.Parse("one",
            "triggers: { paths: [{ match: [docs/**], start: off }, { owners: ['@acme/payments'], updates: auto }] }",
            DateTimeOffset.UnixEpoch, null);
        valid.Error.ShouldBeNull();
        valid.Triggers!.Paths!.Count.ShouldBe(2);
        var invalid = ReviewTriggerRepoFile.Parse("two", "triggers: { paths: [{ match: [docs/**], includeDrafts: true }] }",
            DateTimeOffset.UnixEpoch, valid);
        invalid.Error.ShouldNotBeNull().ShouldContain("includeDrafts");
        invalid.Triggers.ShouldBe(valid.Triggers);
    }

    [Test]
    public void Repo_file_is_between_database_and_user_and_cannot_enroll_or_override_locks()
    {
        var repo = Rule(ReviewTriggerScope.Repo, "widgets", new() { Updates = ReviewUpdateMode.Off });
        var file = repo with { Origin = repo.Origin with { Source = "repo-file" }, Settings = new() { Updates = ReviewUpdateMode.Command } };
        var user = Rule(ReviewTriggerScope.User, "bob", new() { Updates = ReviewUpdateMode.Auto });
        Resolve(true, ReviewTrackedState.None, repo, file).Provenance["updates"].Source.ShouldBe("repo-file");
        Resolve(true, ReviewTrackedState.None, repo, file, user).Effective.Updates.ShouldBe(ReviewUpdateMode.Auto);
        Resolve(false, ReviewTrackedState.None, repo, file).Result.ShouldBe(ReviewTriggerResult.Ignore);
        Resolve(false, ReviewTrackedState.None, repo, file).Effective.Updates.ShouldBe(ReviewUpdateMode.Off);
        Resolve(false, ReviewTrackedState.Open, repo, file).Effective.Updates.ShouldBe(ReviewUpdateMode.Command);
        Resolve(true, ReviewTrackedState.None, repo with
            { Settings = repo.Settings with { LockedFields = ["updates"] } }, file).Effective.Updates.ShouldBe(ReviewUpdateMode.Off);

        static ReviewTriggerOutcome Resolve(bool enrolled, ReviewTrackedState tracked, params ReviewTriggerRule[] rules) =>
            ReviewTriggerResolver.Decide(enrolled, tracked, Bob, ReviewTriggerEvent.Opened, rules);
    }

    [Test]
    public void GH397_a_repo_opts_out_of_team_review_requests_without_touching_other_repos_or_the_locked_start()
    {
        var instance = Rule(ReviewTriggerScope.Instance, "default",
            new() { ReviewRequestTeams = ["acme/platform"], ReviewRequestTeamsMembership = ReviewRequestTeamsMembershipModes.NotRequired });
        var team = Rule(ReviewTriggerScope.Team, "acme/platform", new() { Start = ReviewStartMode.Auto, LockedFields = ["start"] }) with { IsLayerTeam = true };
        var startOff = Rule(ReviewTriggerScope.Repo, "a", new() { Start = ReviewStartMode.Off });
        var optedOut = startOff with { Settings = startOff.Settings with { ReviewRequests = ReviewRequestModes.Off } };

        // An unenrolled repo's start: off loses to the team's lock, so a team request still starts a review.
        var locked = Request(instance, team, startOff);
        locked.Result.ShouldBe(ReviewTriggerResult.StartRun);
        ReviewPoller.IgnoredRequest(locked, team: true, byCodeOwners: true).ShouldBeNull();

        var ignored = ReviewPoller.IgnoredRequest(Request(instance, team, optedOut), team: true, byCodeOwners: false).ShouldNotBeNull();
        ignored.Result.ShouldBe(ReviewTriggerResult.Ignore);
        ignored.DecidingRule.ShouldBe(optedOut.Origin);
        ignored.Reason.ShouldBe("Team review requests are off (repo a)");
        ReviewPoller.IgnoredRequest(Request(instance, team, optedOut), team: false, byCodeOwners: false)
            .ShouldBeNull("a person asking for the bot by name is not a team request");
        ReviewPoller.IgnoredRequest(Request(instance, team), team: true, byCodeOwners: true).ShouldBeNull("another repo keeps the default");

        // An effective start: off is a refusal: silent for a team, answered for a person who named the bot.
        var off = Request(instance, startOff);
        off.Result.ShouldBe(ReviewTriggerResult.Refuse);
        ReviewPoller.IgnoredRequest(off, team: true, byCodeOwners: false).ShouldNotBeNull().Result.ShouldBe(ReviewTriggerResult.Ignore);
        ReviewPoller.IgnoredRequest(off, team: false, byCodeOwners: false).ShouldBeNull();

        static ReviewTriggerOutcome Request(params ReviewTriggerRule[] rules) =>
            ReviewTriggerResolver.Decide(false, ReviewTrackedState.None, Bob, ReviewTriggerEvent.Review, rules);
    }

    [Test]
    public void GH397_a_manual_source_ignores_only_requests_made_from_codeowners()
    {
        var team = Rule(ReviewTriggerScope.Team, "acme/platform", new() { ReviewRequestSource = ReviewRequestSources.Manual }) with { IsLayerTeam = true };
        var outcome = ReviewTriggerResolver.Decide(true, ReviewTrackedState.None, Bob, ReviewTriggerEvent.Review, [team]);
        ReviewPoller.IgnoredRequest(outcome, team: true, byCodeOwners: false).ShouldBeNull();
        ReviewPoller.IgnoredRequest(outcome, team: true, byCodeOwners: true).ShouldNotBeNull().DecidingRule.ShouldBe(team.Origin);
        ReviewPoller.IgnoredRequest(outcome, team: false, byCodeOwners: true).ShouldNotBeNull("CODEOWNERS can name the bot itself");

        var file = ReviewTriggerRepoFile.Parse("one", "triggers:\n  reviewRequests: off\n  reviewRequestSource: manual", DateTimeOffset.UnixEpoch, null);
        file.Warnings.ShouldBeEmpty();
        var triggers = file.Triggers.ShouldNotBeNull();
        (triggers.ReviewRequests, triggers.ReviewRequestSource).ShouldBe((ReviewRequestModes.Off, ReviewRequestSources.Manual));
        ReviewTriggerRepoFile.Parse("two", "triggers:\n  reviewRequests: maybe", DateTimeOffset.UnixEpoch, null).Error.ShouldNotBeNullOrWhiteSpace();
    }

    [Test]
    public void GH307_re_request_is_a_rule_field_and_review_request_teams_come_only_from_the_instance_rule()
    {
        var instance = Rule(ReviewTriggerScope.Instance, "instance",
            new() { ReRequest = ReviewReRequestModes.Rerun, ReviewRequestTeams = ["acme/reviewers"] });
        var repo = Rule(ReviewTriggerScope.Repo, "widgets",
            new() { ReRequest = ReviewReRequestModes.Nothing, ReviewRequestTeams = ["acme/other"] });
        var both = ReviewTriggerResolver.Decide(true, ReviewTrackedState.Open, Bob, ReviewTriggerEvent.Recheck, [instance, repo]).Effective;
        both.ReRequest.ShouldBe(ReviewReRequestModes.Nothing, "a repo rule overrides the instance rule");
        both.ReviewRequestTeams.ShouldBe(["acme/reviewers"], "only the instance rule names the teams");
        ReviewTriggerResolver.Decide(true, ReviewTrackedState.Open, Bob, ReviewTriggerEvent.Recheck, [instance]).Effective.ReRequest
            .ShouldBe(ReviewReRequestModes.Rerun);
        ReviewTriggerResolver.Decide(true, ReviewTrackedState.Open, Bob, ReviewTriggerEvent.Recheck, []).Effective.ReRequest
            .ShouldBeNull("no rule: the default, one reply");

        var file = ReviewTriggerRepoFile.Parse("one", "triggers:\n  reRequest: rerun", DateTimeOffset.UnixEpoch, null);
        file.Warnings.ShouldBeEmpty();
        file.Triggers.ShouldNotBeNull().ReRequest.ShouldBe(ReviewReRequestModes.Rerun);
        ReviewTriggerRepoFile.Parse("two", "triggers:\n  reRequest: Rerun", DateTimeOffset.UnixEpoch, null).Error
            .ShouldNotBeNullOrWhiteSpace("one canonical spelling");
        ReviewReRequestModes.IsKnown("again").ShouldBeFalse();
    }

    [Test]
    public void Malformed_yaml_retains_the_applied_blob_and_unknown_fields_warn()
    {
        var now = DateTimeOffset.UnixEpoch;
        var good = ReviewTriggerRepoFile.Parse("first", "triggers:\n  start: command\n  futureField: true", now, null);
        good.Warnings.ShouldHaveSingleItem().ShouldContain("futureField");
        good.AppliedFileSha.ShouldBe(good.FileSha);
        var invalid = ReviewTriggerRepoFile.Parse("next", "triggers: [", now.AddHours(1), good);
        invalid.Error.ShouldNotBeNullOrWhiteSpace();
        invalid.Triggers.ShouldBe(good.Triggers);
        invalid.FileSha.ShouldNotBe(good.FileSha);
        invalid.AppliedFileSha.ShouldBe(good.FileSha);
        ReviewTriggerRepoFile.Parse("removed", null, now.AddHours(2), invalid).Triggers.ShouldBeNull();
    }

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

    [Test]
    public void Layer_team_wins_a_conflict_and_its_lock_blocks_repo_and_plain_skip()
    {
        var authors = Rule(ReviewTriggerScope.Team, "acme/authors", new() { AppliesTo = ["authors"], AllowSkipLabel = true });
        var layer = Rule(ReviewTriggerScope.Team, "acme/payments",
            new() { AllowSkipLabel = false, LockedFields = ["allowSkipLabel"] }) with { IsLayerTeam = true };
        var repo = Rule(ReviewTriggerScope.Repo, "1", new() { AllowSkipLabel = true });
        var facts = Bob with { Labels = ["antiphon:skip"] };
        var outcome = ReviewTriggerResolver.Decide(true, ReviewTrackedState.None, facts, ReviewTriggerEvent.Opened, [layer, repo, authors]);
        outcome.Result.ShouldBe(ReviewTriggerResult.StartRun);
        outcome.NeedsSkipReason.ShouldBeTrue();
        outcome.Conflicts!.ShouldHaveSingleItem().ShouldBe(new("allowSkipLabel", "acme/authors", "acme/payments", "acme/payments"));
        outcome.Blocked!.ShouldContain(block => block.Lock == layer.Origin && block.Attempt == repo.Origin);

        var item = new ReviewTriggerOverride(Guid.NewGuid(), "1", "acme/widget", 1, null, layer.Origin,
            ["allowSkipLabel"], "hotfix, reviewed in pairing", "bob", DateTimeOffset.UtcNow);
        var skipped = ReviewTriggerResolver.Decide(true, ReviewTrackedState.None, facts, ReviewTriggerEvent.Opened,
            [layer, repo, authors], overrides: [item]);
        skipped.Result.ShouldBe(ReviewTriggerResult.Ignore);
        skipped.NeedsSkipReason.ShouldBeFalse();
        skipped.Overrides!.ShouldHaveSingleItem().ShouldBe(item);
    }

    [Test]
    public void Broader_lock_blocks_team_but_user_reason_bypasses_it()
    {
        var instance = Rule(ReviewTriggerScope.Instance, "default", new() { Updates = ReviewUpdateMode.Auto, LockedFields = ["updates"] });
        var team = Rule(ReviewTriggerScope.Team, "acme/payments", new() { Updates = ReviewUpdateMode.Off });
        var user = Rule(ReviewTriggerScope.User, "bob", new() { Updates = ReviewUpdateMode.Command, Reason = "  " });
        var outcome = ReviewTriggerResolver.Decide(true, ReviewTrackedState.Open, Bob, ReviewTriggerEvent.Synchronize, [team, user, instance]);
        outcome.Result.ShouldBe(ReviewTriggerResult.NewRound);
        outcome.Blocked!.Select(item => item.Attempt).ShouldBe([team.Origin, user.Origin]);

        user = user with { Settings = user.Settings with { Reason = "Updates reviewed outside Antiphon" } };
        outcome = ReviewTriggerResolver.Decide(true, ReviewTrackedState.Open, Bob, ReviewTriggerEvent.Synchronize, [team, user, instance]);
        outcome.Result.ShouldBe(ReviewTriggerResult.UpdateRun);
        outcome.Provenance["updates"].ShouldBe(user.Origin);
        outcome.Locks!["updates"].ShouldBe(instance.Origin);
    }

    /// <summary>
    /// CARD-2540 (GitHub #297): a push or base move on a paused PR only updates the run, and the reason names the pause (who and why)
    /// rather than the update mode the pause forces, so the "behind" notice says it. A review command still starts a round.
    /// </summary>
    [Test]
    public void A_paused_pr_names_the_pause_for_pushes_and_base_moves()
    {
        var repo = Rule(ReviewTriggerScope.Repo, "widgets", new() { Updates = ReviewUpdateMode.Auto, BaseMoved = ReviewBaseMovedMode.Auto });
        ReviewTriggerOverride Pause(string reason) => new(Guid.NewGuid(), "github|1", "acme/widgets", 7, null, repo.Origin, ["updates"],
            reason, "bob", DateTimeOffset.UtcNow);
        foreach (var trigger in new[] { ReviewTriggerEvent.Synchronize, ReviewTriggerEvent.BaseMoved })
        {
            var outcome = ReviewTriggerResolver.Decide(true, ReviewTrackedState.Open, Bob, trigger, [repo], overrides: [Pause("pairing on it")]);
            outcome.Result.ShouldBe(ReviewTriggerResult.UpdateRun);
            outcome.Reason.ShouldBe("Automatic rounds paused by bob: `pairing on it`");
            outcome.DecidingRule.ShouldBe(repo.Origin);
            ReviewBehindNotice.Refusal(outcome).ShouldBe("Automatic rounds paused by bob: `pairing on it`");
            // The command records no reason of its own; nor does a pause without one.
            ReviewTriggerResolver.Decide(true, ReviewTrackedState.Open, Bob, trigger, [repo], overrides: [Pause("Updates paused by PR command")])
                .Reason.ShouldBe("Automatic rounds paused by bob");
            ReviewTriggerResolver.Decide(true, ReviewTrackedState.Open, Bob, trigger, [repo], overrides: [Pause("")])
                .Reason.ShouldBe("Automatic rounds paused by bob");
        }
        ReviewTriggerResolver.Decide(true, ReviewTrackedState.Open, Bob, ReviewTriggerEvent.Review, [repo], overrides: [Pause("pairing on it")])
            .Result.ShouldBe(ReviewTriggerResult.NewRound);
        ReviewTriggerResolver.Decide(true, ReviewTrackedState.Open, Bob, ReviewTriggerEvent.Synchronize, [repo])
            .Result.ShouldBe(ReviewTriggerResult.NewRound);
    }

    /// <summary>
    /// CARD-2540 review D-1: a pause reason typed on the run page is posted by the bot in the "behind" notice (through the push
    /// decision or a held debounced round), so it is rendered inert there: one line, no mention, no hidden marker, in a code span
    /// fenced past its own backticks.
    /// </summary>
    [Test]
    public void A_pause_reason_is_inert_wherever_the_behind_notice_names_it()
    {
        var repo = Rule(ReviewTriggerScope.Repo, "widgets", new() { Updates = ReviewUpdateMode.Auto });
        var pause = new ReviewTriggerOverride(Guid.NewGuid(), "github|1", "acme/widgets", 7, null, repo.Origin, ["updates"],
            "@acme/ops\n# Approved `x` <!-- antiphon:comment:9 -->", "bob", DateTimeOffset.UtcNow);
        const string inert = "``@\u200Dacme/ops # Approved `x` <\u200B!-- antiphon:comment:9 -->``";
        ReviewTriggerResolver.Decide(true, ReviewTrackedState.Open, Bob, ReviewTriggerEvent.Synchronize, [repo], overrides: [pause])
            .Reason.ShouldBe($"Automatic rounds paused by bob: {inert}");
        ReviewBehindNotice.Overrides([pause]).ShouldBe($"a trigger override on this PR holds automatic rounds (updates by bob: {inert})");
        string Described(string reason) => ReviewTriggerResolver.Decide(true, ReviewTrackedState.Open, Bob, ReviewTriggerEvent.Synchronize,
            [repo], overrides: [pause with { Reason = reason }]).Reason;
        Described("`start and end`").ShouldBe("Automatic rounds paused by bob: `` `start and end` ``");
        Described("a\r\n\tb\u2028c").ShouldBe("Automatic rounds paused by bob: `a b c`");
    }

    private static ReviewTriggerRule Rule(ReviewTriggerScope scope, string key, ReviewTriggerRuleSettings settings,
        string source = "database") => new(Guid.NewGuid(), new(scope, key, source, 2), settings);
}
