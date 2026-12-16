using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2542 (GitHub #302): <c>queueFilters</c>, <c>queueSections</c> (GitHub #280, #281) and <c>chasers</c> (GitHub #284) are read only from the
/// instance settings and the stored org and team layers (GitHub #160). Set in a bundle's <c>policy.yaml</c> (GitHub #174) they changed nothing
/// yet showed in the merged policy with the bundle as their source; now each is a warning naming the bundle and the key and is left out of
/// the merged policy, while the bundle's other keys still apply.
/// </summary>
[Category("Unit")]
public sealed class ReviewBundleStoredOnlyKeysTests
{
    private const string Repo = "acme/widgets";
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";

    private const string OrgPolicy = """
        policy:
          showCost: footer
          queueFilters:
            - { name: Blockers, query: "blocker:>0", default: on }
          QueueSections:
            $replace:
              - { name: Mine, query: "author:@me" }
        """;

    private const string TeamPolicy = """
        policy:
          chasers:
            team: { channel: "slack:CPAY" }
        policyPaths:
          - match: ["src/**"]
            policy:
              approval:
                blockAtLeast: blocker
              queueFilters:
                - { name: Src, query: "repo:acme/widgets" }
        """;

    [Test]
    public async Task Bundle_viewer_and_chaser_keys_are_flagged_and_left_out_while_the_other_keys_apply()
    {
        var orgBundle = Bundle(ReviewLayerKinds.Org, ReviewLayerKinds.Org, "org", OrgPolicy);
        var teamBundle = Bundle(ReviewLayerKinds.Team, "acme/payments", "teams/payments", TeamPolicy);

        var resolved = await Resolve(orgBundle, teamBundle);

        resolved.Values.ShouldNotContain(v => v.Source != ReviewPolicyLayering.DefaultLayer && v.Source != ReviewPolicyLayering.InstanceLayer
            && (v.Path.StartsWith("queueFilters", StringComparison.OrdinalIgnoreCase) || v.Path.StartsWith("queueSections", StringComparison.OrdinalIgnoreCase)
                || v.Path.StartsWith("chasers", StringComparison.OrdinalIgnoreCase)));
        resolved.Values.Single(v => v.Path == "showCost").Source.ShouldBe(ReviewPolicyLayering.OrgLayer, "the bundle's other keys still apply");
        resolved.Values.Single(v => v.Path == "approval.blockAtLeast").Source.ShouldBe(ReviewPolicyLayering.TeamLayer);

        var org = $"{orgBundle.Label} policy.yaml";
        var team = $"{teamBundle.Label} policy.yaml";
        resolved.Warnings.ShouldContain(Note(org, "queueFilters"));
        resolved.Warnings.ShouldContain(Note(org, "QueueSections"));
        resolved.Warnings.ShouldContain(Note(team, "chasers"));
        resolved.Warnings.ShouldContain(Note($"{team} policyPaths[0] (src/**)", "queueFilters"));
        resolved.Warnings.Count(w => w.Contains("is read only from the stored org and team layers", StringComparison.Ordinal)).ShouldBe(4);
    }

    [Test]
    public void A_bundle_without_those_keys_gets_no_warning_and_keeps_its_layer()
    {
        var notes = new List<string>();

        var layer = ReviewPolicyResolver.BundleLayers(Bundle(ReviewLayerKinds.Team, "acme/payments", "teams/payments", "policy:\n  showCost: footer\n"),
            ReviewPolicyLayering.TeamLayer, [], notes).ShouldHaveSingleItem();

        notes.ShouldBeEmpty();
        layer.Policy.ContainsKey("showCost").ShouldBeTrue();
    }

    private static string Note(string detail, string key) =>
        $"{detail}: {key} is read only from the stored org and team layers (PUT /api/review-policy/layers), not from a bundle; it was left out.";

    private static ReviewBundle Bundle(string kind, string name, string root, string policy) =>
        new(kind, name, ReviewHost.GitHub, "acme/review-config", root, Sha, true, null, new Dictionary<string, string> { ["policy.yaml"] = policy }, []);

    private static Task<ReviewResolvedPolicy> Resolve(params ReviewBundle[] bundles) =>
        new ReviewPolicyResolver(Options.Create(new ReviewPolicySettings()), new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings())))
            .ResolveAsync(new ReviewPolicyResolver.Context(ReviewHost.GitHub, Repo, ChangedPaths: ["src/A.cs"], Bundles: bundles),
                CancellationToken.None);
}
