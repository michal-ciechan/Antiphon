using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Configuration;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary><c>Review:Policy:Repos</c> (GitHub #87): per-repo approval rules over the instance policy.</summary>
[Category("Unit")]
public class ReviewRepoPolicyTests
{
    private static ReviewPolicySettings Bind(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return configuration.GetSection(ReviewPolicySettings.SectionName).Get<ReviewPolicySettings>() ?? new();
    }

    [Test]
    public void A_repo_entry_replaces_the_rules_it_sets_and_keeps_the_rest()
    {
        var policy = Bind(new()
        {
            ["Review:Policy:HumanRequiredCategories:0"] = "migration",
            ["Review:Policy:HumanRequiredCategories:1"] = "infra",
            ["Review:Policy:HumanRequiredReversalAtLeast"] = "3",
            ["Review:Policy:Repos:owner/deployments:HumanRequiredCategories:0"] = "security",
            ["Review:Policy:Repos:owner/deployments:LargeSizes:0"] = "XL",
            ["Review:Policy:Repos:owner/deployments:HumanRequiredExternalContractAtLeast"] = "5",
        });

        var (deployments, source) = policy.ForRepo("Owner/Deployments");
        source.ShouldBe("Review:Policy:Repos:owner/deployments");
        deployments.EffectiveHumanRequiredCategories.ShouldBe(["security"]);
        deployments.EffectiveLargeSizes.ShouldBe(["XL"]);
        deployments.HumanRequiredExternalContractAtLeast.ShouldBe(5);
        deployments.HumanRequiredReversalAtLeast.ShouldBe(3, "an unset rule keeps the instance value");
        deployments.HumanRequiredConcededDisputesAtLeast.ShouldBe(2);

        var (app, appSource) = policy.ForRepo("owner/app");
        appSource.ShouldBe("instance");
        app.ShouldBeSameAs(policy);
        app.EffectiveHumanRequiredCategories.ShouldBe(["migration", "infra"]);
        app.EffectiveLargeSizes.ShouldBe(["L", "XL"]);

        policy.EffectiveHumanRequiredCategories.ShouldBe(["migration", "infra"], "resolving a repo leaves the instance policy alone");
    }

    [Test]
    public void An_exact_key_beats_a_glob_and_the_most_literal_glob_wins()
    {
        var policy = new ReviewPolicySettings
        {
            Repos = new(StringComparer.OrdinalIgnoreCase)
            {
                ["*"] = new() { LargeSizes = ["XL"] },
                ["owner/*"] = new() { LargeSizes = ["M"] },
                ["owner/deploy-*"] = new() { LargeSizes = ["S"] },
                ["owner/deploy-prod"] = new() { LargeSizes = ["XS"] },
            },
        };

        policy.ForRepo("owner/deploy-prod").Source.ShouldBe("Review:Policy:Repos:owner/deploy-prod");
        policy.ForRepo("owner/deploy-staging").Policy.EffectiveLargeSizes.ShouldBe(["S"]);
        policy.ForRepo("owner/app").Policy.EffectiveLargeSizes.ShouldBe(["M"]);
        policy.ForRepo("other/app").Source.ShouldBe("Review:Policy:Repos:*");
        policy.ForRepo("owner/deploy-?rod").Source.ShouldBe("Review:Policy:Repos:owner/deploy-*", "a repo name is never read as a pattern");
    }

    /// <summary>GitHub #145: a repo's <c>ShadowUntil</c> keeps its runs dry until that moment and lets them start live after it.</summary>
    [Test]
    public void ShadowUntil_makes_runs_dry_until_the_date_and_live_after_it()
    {
        var policy = Bind(new()
        {
            ["Review:Policy:Repos:owner/new-repo:ShadowUntil"] = "2026-12-11",
            ["Review:Policy:Repos:owner/timed:ShadowUntil"] = "2026-12-11T09:30:00Z",
            ["Review:Policy:Repos:owner/shadowed:DryRun"] = "true",
            ["Review:Policy:Repos:owner/shadowed:ShadowUntil"] = "2026-12-01",
        });

        var shadowed = policy.ForRepo("owner/new-repo").Policy;
        shadowed.IsDryRunAt(Utc(2026, 12, 10, 23, 59)).ShouldBeTrue("before the date the repo is shadowed");
        shadowed.IsDryRunAt(Utc(2026, 12, 11, 0, 0)).ShouldBeFalse("a bare date is midnight UTC; from then on runs are live");
        shadowed.IsDryRunAt(Utc(2027, 1, 1, 0, 0)).ShouldBeFalse();

        var timed = policy.ForRepo("owner/timed").Policy;
        timed.IsDryRunAt(Utc(2026, 12, 11, 9, 29)).ShouldBeTrue();
        timed.IsDryRunAt(Utc(2026, 12, 11, 9, 30)).ShouldBeFalse("a time with an offset is that instant");

        policy.ForRepo("owner/shadowed").Policy.IsDryRunAt(Utc(2027, 1, 1, 0, 0)).ShouldBeTrue("DryRun keeps every run dry whatever the date");
        policy.ForRepo("owner/other").Policy.IsDryRunAt(Utc(2026, 12, 10, 0, 0)).ShouldBeFalse("no ShadowUntil, no DryRun: live");
    }

    [Test]
    public void ShadowUntil_set_on_the_instance_applies_to_every_repo_unless_a_repo_sets_its_own()
    {
        var policy = new ReviewPolicySettings
        {
            ShadowUntil = new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc),
            Repos = new(StringComparer.OrdinalIgnoreCase) { ["owner/early"] = new() { ShadowUntil = new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc) } },
        };

        policy.ForRepo("owner/any").Policy.IsDryRunAt(Utc(2026, 12, 8, 0, 0)).ShouldBeTrue();
        policy.ForRepo("owner/early").Policy.IsDryRunAt(Utc(2026, 12, 8, 0, 0)).ShouldBeFalse();
    }

    private static DateTime Utc(int year, int month, int day, int hour, int minute) => new(year, month, day, hour, minute, 0, DateTimeKind.Utc);
}
