using System.Text.Json.Nodes;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #218: the <c>deck.generation</c> setting (lazy, auto, never) resolves through the policy layers with the most specific winning,
/// a viewer's preference may only lower it, guards pin it (never &lt; lazy &lt; auto), the preview always lists it with its layer, and an
/// unknown value stops startup. The deck prompt version is stable and part of the cache key.
/// </summary>
[Category("Unit")]
public sealed class ReviewDeckGenerationTests
{
    private static ReviewPolicyLayerInput Layer(string layer, string key, string json) =>
        new(layer, key, JsonNode.Parse(json)!.AsObject());

    private static ReviewDeckGenerationSetting Effective(ReviewResolvedPolicy resolved, string? user = null) =>
        ReviewDeckGeneration.Resolve(ReviewPolicyLayering.ToSettings(resolved.Policy, resolved.Source), ReviewPolicyLayering.StampOf(resolved),
            ReviewDeckSteps.ReviewerKind, user);

    [Test]
    public void Unset_is_lazy_from_the_default_and_the_preview_lists_it()
    {
        var resolved = ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets", []);
        var setting = Effective(resolved);
        (setting.Mode, setting.Source, setting.Set).ShouldBe(("lazy", "default", false));
        resolved.Values.ShouldNotContain(v => v.Path.StartsWith("deck.", StringComparison.Ordinal), "unset, it stays out of the tree and the hash");
        var preview = ReviewDeckGeneration.WithDefault(resolved).Values.Single(v => v.Path == "deck.generation");
        (preview.Value!.GetValue<string>(), preview.Source).ShouldBe(("lazy", "default"));
    }

    [Test]
    public void A_repo_never_overrides_a_team_auto_and_a_user_lazy_cannot_lift_it()
    {
        var resolved = ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets",
        [
            Layer(ReviewPolicyLayering.TeamLayer, "platform", """{"deck":{"generation":"auto"}}"""),
            Layer(ReviewPolicyLayering.RepoLayer, ".antiphon/review/policy.yaml", """{"deck":{"generation":"never"}}"""),
        ]);
        var setting = Effective(resolved, user: "lazy");
        (setting.Mode, setting.Source, setting.PolicyMode).ShouldBe(("never", "repo", "never"));
        var preview = ReviewDeckGeneration.WithDefault(resolved).Values.Single(v => v.Path == "deck.generation");
        (preview.Value!.GetValue<string>(), preview.Source).ShouldBe(("never", "repo"));

        var teamOnly = ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets",
            [Layer(ReviewPolicyLayering.TeamLayer, "platform", """{"deck":{"generation":"auto"}}""")]);
        (Effective(teamOnly).Mode, Effective(teamOnly).Source).ShouldBe(("auto", "team"));
        var lowered = Effective(teamOnly, user: "never");
        (lowered.Mode, lowered.Source, lowered.PolicyMode, lowered.PolicySource).ShouldBe(("never", "user", "auto", "team"));
        Effective(teamOnly, user: "lazy").Mode.ShouldBe("lazy", "a user may lower auto to lazy (on demand only)");
        Effective(ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets", []), user: "auto").Mode
            .ShouldBe("lazy", "a preference never raises the policy");
    }

    [Test]
    public void A_deck_kind_overrides_the_general_setting()
    {
        var policy = new ReviewPolicySettings
        {
            Deck = new ReviewDeckPolicySettings { Generation = "auto", Kinds = new() { ["reviewer"] = "lazy", ["summary-card"] = "auto" } },
        };
        ReviewDeckGeneration.Resolve(policy, null, "reviewer", null).Mode.ShouldBe("lazy");
        ReviewDeckGeneration.Resolve(policy, null, "summary-card", null).Mode.ShouldBe("auto");
        // GitHub #219: a general auto writes only the reviewer deck; another kind without its own deck.kinds entry opens lazily.
        ReviewDeckGeneration.Resolve(policy, null, "other", null).Mode.ShouldBe("lazy");
    }

    [Test]
    public void Guards_pin_the_setting_by_its_order()
    {
        var instance = new ReviewPolicySettings
        {
            Deck = new ReviewDeckPolicySettings { Generation = "lazy" },
            Guards = [new ReviewPolicyGuard { Path = "deck.generation", LowerOnly = true }],
        };
        var raised = ReviewPolicyLayering.Resolve(instance, "acme/widgets",
            [Layer(ReviewPolicyLayering.RepoLayer, "file", """{"deck":{"generation":"auto"}}""")]);
        Effective(raised).Mode.ShouldBe("lazy", "lowerOnly refuses auto above the instance's lazy");
        raised.Warnings.ShouldContain(w => w.Contains("deck.generation", StringComparison.Ordinal));
        var lowered = ReviewPolicyLayering.Resolve(instance, "acme/widgets",
            [Layer(ReviewPolicyLayering.RepoLayer, "file", """{"deck":{"generation":"never"}}""")]);
        Effective(lowered).Mode.ShouldBe("never");

        instance.Guards = [new ReviewPolicyGuard { Path = "deck.generation", Locked = true }];
        Effective(ReviewPolicyLayering.Resolve(instance, "acme/widgets",
            [Layer(ReviewPolicyLayering.RepoLayer, "file", """{"deck":{"generation":"never"}}""")])).Mode.ShouldBe("lazy", "locked");
    }

    [Test]
    public void An_unknown_value_stops_startup_and_the_prompt_version_is_stable()
    {
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { Deck = new() { Generation = "eager" } })
            .ShouldHaveSingleItem().ShouldContain("Deck:Generation 'eager'");
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { Deck = new() { Kinds = new() { ["reviewer"] = "Lazy" } } })
            .ShouldHaveSingleItem().ShouldContain("Deck:Kinds:reviewer");
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { Deck = new() { Generation = "never" } }).ShouldBeEmpty();
        ReviewDeckBuilder.PromptVersion.ShouldMatch("^v1-[0-9a-f]{12}$");
        ReviewDeckBuilder.SlideRequestMarker.Contains(ReviewDeckBuilder.RequestMarker, StringComparison.Ordinal).ShouldBeFalse();
    }
}
