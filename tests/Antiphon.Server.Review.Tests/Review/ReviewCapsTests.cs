using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Caps;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #303: cap warnings and their wording. A scope takes the strictest limit and USD threshold of its rules and every percentage;
/// a warning is due at each percentage of each limit reached and at the USD threshold; a rolling warning holds while the use stays at
/// its threshold; rule and profile settings check thresholds and targets.
/// </summary>
[Category("Unit")]
public sealed class ReviewCapsTests
{
    private static ReviewTriggerRule Rule(ReviewTriggerScope scope, string key, ReviewTriggerRuleSettings settings) =>
        new(Guid.NewGuid(), new ReviewRuleOrigin(scope, key, "database"), settings);

    [Test]
    public void C303_a_scope_warns_at_each_percentage_of_each_limit_and_at_its_usd_threshold()
    {
        var scopes = ReviewCaps.Scopes(
        [
            Rule(ReviewTriggerScope.Team, "acme/platform", new() { MaxRunsPerDay = 500, NotifyAtPercent = [80, 100],
                Notify = new() { Channel = "slack:COPS" } }),
            Rule(ReviewTriggerScope.Team, "acme/platform", new() { MaxRunsPerDay = 400, MaxUsdPerDay = 200m, NotifyAtUsd = 150m, NotifyAtPercent = [50],
                Notify = new() { Users = ["dana"] } }),
            Rule(ReviewTriggerScope.User, "dana", new() { MaxRunsPerDay = 1 }),
            Rule(ReviewTriggerScope.Org, "acme", new() { Reason = "no budget" }),
        ]);

        var team = scopes.ShouldHaveSingleItem("a user rule has no budget, and an org rule without one is no cap");
        (team.MaxRuns, team.MaxUsd, team.NotifyAtUsd).ShouldBe((400, 200m, 150m), "the strictest of the team's rules");
        team.Percents.ShouldBe([50, 80, 100]);
        team.Notify!.Channel.ShouldBe("slack:COPS");
        team.Notify.Users.ShouldBe(["dana"]);

        ReviewCaps.Warnings(team, runs: 319, rounds: 0, spent: 99m).ShouldBe([new("runs", "50%", 400, 319)]);
        ReviewCaps.Warnings(team, runs: 400, rounds: 0, spent: 150m).ShouldBe(
        [
            new("runs", "50%", 400, 400), new("usd", "50%", 200m, 150m), new("runs", "80%", 400, 400), new("runs", "100%", 400, 400),
            new("usd", "$150", 200m, 150m),
        ]);

        ReviewCaps.ProfileWarnings(200m, [80], 150m, 149.99m).ShouldBe([]);
        ReviewCaps.ProfileWarnings(200m, [80], 150m, 160m).ShouldBe([new("credentialSpend", "80%", 200m, 160m), new("credentialSpend", "$150", 200m, 160m)]);
        ReviewCaps.ProfileWarnings(null, [80], null, 1000m).ShouldBeEmpty("a percentage needs a cap");
        (ReviewCaps.ThresholdValue("80%", 200m), ReviewCaps.ThresholdValue("$150", null), ReviewCaps.ThresholdValue("80%", null))
            .ShouldBe((160m, 150m, (decimal?)null));
    }

    /// <summary>
    /// GitHub #303 follow-up: the instance rule's warnings and target are the defaults of every capped org, team and repo scope, field by
    /// field: a scope's own percentages, USD threshold and target win; a scope without a cap takes no default thresholds; a stored
    /// instance rule overrides the configured one.
    /// </summary>
    [Test]
    public void C303_the_instance_rule_sets_default_warnings_and_targets_for_every_capped_scope()
    {
        var scopes = ReviewCaps.Scopes(
        [
            Rule(ReviewTriggerScope.Instance, "default", new() { NotifyAtPercent = [100, 80], Notify = new() { Channel = "slack:CINST" } }),
            Rule(ReviewTriggerScope.Team, "acme/a", new() { MaxRunsPerDay = 10 }),
            Rule(ReviewTriggerScope.Team, "acme/b", new() { MaxUsdPerDay = 50m, NotifyAtPercent = [50], Notify = new() { Users = ["dana"] } }),
            Rule(ReviewTriggerScope.Repo, "R_1", new() { NotifyAtUsd = 5m }),
            Rule(ReviewTriggerScope.Org, "acme", new() { Reason = "no cap" }),
        ], configured: new() { NotifyAtPercent = [90], NotifyAtUsd = 40m, Notify = new() { Channel = "slack:CCONF" } });

        scopes.Select(s => s.Key).ShouldBe(["R_1", "acme/a", "acme/b"], "an org rule without a cap or threshold of its own stays out");
        var a = scopes.Single(s => s.Key == "acme/a");
        a.Percents.ShouldBe([80, 100], "the stored instance rule's percentages");
        (a.NotifyAtUsd, a.Notify!.Channel).ShouldBe((40m, "slack:CINST"), "its target, and the configured USD threshold where it sets none");
        var b = scopes.Single(s => s.Key == "acme/b");
        b.Percents.ShouldBe([50], "its own percentages win");
        (b.NotifyAtUsd, b.Notify!.Channel).ShouldBe((40m, (string?)null), "its own people win, so no default channel joins them");
        b.Notify.Users.ShouldBe(["dana"]);
        var repo = scopes.Single(s => s.Key == "R_1");
        repo.Percents.ShouldBeEmpty("no cap, so no default percentages");
        (repo.NotifyAtUsd, repo.Notify!.Channel).ShouldBe((5m, "slack:CINST"), "its own USD threshold; the target still defaults");

        ReviewCaps.Scopes([Rule(ReviewTriggerScope.Team, "acme/a", new() { MaxRunsPerDay = 10 })]).Single().Warns
            .ShouldBeFalse("without an instance default a cap alone warns as before");
    }

    [Test]
    public void C303_the_chat_text_names_the_scope_the_use_the_reset_and_the_skipped_prs()
    {
        var reached = new ReviewCapNotice
        {
            CapKind = "runs", Scope = "Team", Key = "acme/platform", Label = "acme/platform", Event = ReviewCapNotice.Reached, Window = "2026-12-16",
            WindowEnd = new DateTime(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc), Limit = 500, Used = 500, FirstRepo = "acme/widgets", FirstPr = 12,
        };
        ReviewCaps.Text(reached, "https://antiphon/reviews").ShouldBe("Review cap reached: team acme/platform used 500 of its 500 automatic runs "
            + "today (UTC). Automatic reviews wait until 00:00 UTC; `/antiphon review` still starts a review. First refused: acme/widgets#12. "
            + "https://antiphon/reviews");

        var warning = new ReviewCapNotice
        {
            CapKind = "credentialSpend", Scope = ReviewCaps.ProfileScope, Key = "automatic", Label = "automatic", Event = ReviewCapNotice.Warning,
            Threshold = "$150", Window = ReviewCapNotice.Rolling, Limit = 200m, Used = 151.5m,
        };
        ReviewCaps.Text(warning, "L").ShouldBe("Review cap warning: credential profile 'automatic' spent $151.50, past the $150 warning (cap $200.00). L");

        var skipped = Enumerable.Range(1, 12).Select(i => new ReviewCapSkippedPr("r1", "acme/widgets", i, "head", DateTimeOffset.UnixEpoch)).ToList();
        ReviewCaps.ResetText(reached, skipped, "L").ShouldBe("Review cap reset: team acme/platform's daily automatic runs budget starts again; "
            + "12 PRs were skipped: acme/widgets#1, acme/widgets#2, acme/widgets#3, acme/widgets#4, acme/widgets#5, acme/widgets#6, acme/widgets#7, "
            + "acme/widgets#8, acme/widgets#9, acme/widgets#10 and 2 more. Run them from L or with `/antiphon review`.");
        ReviewCaps.ResetText(warning, [], "L").ShouldBe("Review cap reset: credential profile 'automatic' is under its cap again.");
    }

    [Test]
    public void C303_profile_thresholds_and_notify_targets_are_checked()
    {
        var settings = new ReviewCredentialSettings
        {
            Profiles =
            {
                ["ok"] = new() { SpendCapUsd = 200m, NotifyAtPercent = [80, 100], NotifyAtUsd = 150m, Notify = new() { Channel = "slack:COPS" } },
                ["bad"] = new() { NotifyAtPercent = [0, 80, 80], NotifyAtUsd = 0m, Notify = new() { Channel = "nocolon" } },
            },
        };

        settings.Problems().ShouldBe(
        [
            "Review:Credentials:Profiles:bad:NotifyAtPercent lists distinct percentages from 1 to 100.",
            "Review:Credentials:Profiles:bad:NotifyAtPercent needs SpendCapUsd.",
            "Review:Credentials:Profiles:bad:NotifyAtUsd must be more than 0.",
            "Review:Credentials:Profiles:bad:notify.channel is provider:conversationId.",
        ]);
        new ReviewCapNotifyTargets { Users = [" "] }.Problem().ShouldBe("notify.users lists at most 20 logins, none blank.");
        new ReviewTriggerBudget("Team", "acme/platform", 5, new(ReviewTriggerScope.Team, "acme/platform", "database"))
            .CapKind.ShouldBe("runs");
        new ReviewTriggerBudget("Team", "k", 5, new(ReviewTriggerScope.Team, "k", "database")) { ReachedBy = "spend" }.CapKind.ShouldBe("usd");
    }
}
