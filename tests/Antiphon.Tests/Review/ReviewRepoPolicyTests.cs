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
}
