using System.Text.Json.Nodes;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #160 follow-up: org and team policy layers in the bundle repo. With <c>Review:Layers:PolicyEdits</c> <c>pull-request</c> the
/// bundle's <c>policy.yaml</c> is the layer (the stored copy is not read by runs) and a write through the policy API opens a pull request
/// on the bundle that rewrites only its <c>policy:</c> section; the default (<c>database</c>) keeps today's stored layers.
/// </summary>
[Category("Unit")]
public sealed class ReviewPolicyBundleEditTests
{
    private const string Tip = "f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5f5";
    private const string BundleRepo = "acme/review-config";

    private const string TeamFile = """
        # Team payments review policy
        policy:
          # round 1 bar
          post:
            - round: 1
              minConfidence: 0.5
          showCost: footer

        # paths that raise the bar
        policyPaths:
          - match: ["services/payments/**"]
            name: payments
            policy:
              humanRequiredCategories: { $merge: [payments] }
        """;

    [Test]
    public void Only_the_policy_section_is_rewritten_and_every_other_section_and_comment_is_kept()
    {
        var policy = JsonNode.Parse("""
            { "post": [{ "round": 1, "minConfidence": 0.6 }, { "round": 2, "minSeverity": "major" }],
              "approval": { "blockAtLeast": "major" }, "humanRequiredCategories": { "$merge": ["payments", "auth"] }, "simpleChange": [] }
            """)!.AsObject();

        var text = ReviewPolicyBundleFile.WithPolicy(TeamFile, policy);

        text.ShouldStartWith("# Team payments review policy\npolicy:\n  post:\n    - round: 1\n      minConfidence: 0.6\n    - round: 2\n      minSeverity: \"major\"\n");
        text.ShouldContain("  approval:\n    blockAtLeast: \"major\"\n  humanRequiredCategories:\n    \"$merge\":\n      - \"payments\"\n      - \"auth\"\n  simpleChange: []\n");
        text.ShouldNotContain("# round 1 bar");
        text.ShouldNotContain("showCost");
        text.ShouldContain("\n\n# paths that raise the bar\npolicyPaths:\n  - match: [\"services/payments/**\"]\n");
        var read = ReviewTriggerRepoFile.ParsePolicy(text);
        read.Problem.ShouldBeNull();
        JsonNode.DeepEquals(read.Policy, policy).ShouldBeTrue(read.Policy!.ToJsonString());
        read.Paths.ShouldHaveSingleItem().Label!.Name.ShouldBe("payments");

        // A file with no policy section gets one at the end; no file starts with the header; an unreadable file is refused.
        var appended = ReviewPolicyBundleFile.WithPolicy("riskTiers:\n  - { match: [\"infra/**\"], tier: high }\n", policy);
        appended.ShouldStartWith("riskTiers:");
        ReviewTriggerRepoFile.ParsePolicy(appended).RiskTiers.ShouldHaveSingleItem().Tier.ShouldBe("high");
        ReviewPolicyBundleFile.WithPolicy(null, new JsonObject(), "written by the editor").ShouldBe("# written by the editor\npolicy: {}\n");
        Should.Throw<FormatException>(() => ReviewPolicyBundleFile.WithPolicy("policy: [1, 2]\n", policy));
    }

    [Test]
    public async Task A_team_layer_write_opens_a_pull_request_on_the_team_bundle_and_runs_read_the_bundle_not_the_stored_copy()
    {
        var (host, router) = Host();
        host.FileContents[(Tip, "teams/payments/policy.yaml")] = TeamFile;
        var store = new MemoryPolicyStore();
        var instance = new ReviewPolicySettings { Guards = [new ReviewPolicyGuard { Path = "post[*].minConfidence", Min = 0.4 }] };
        var settings = Settings(ReviewLayerSettings.PolicyEditsPullRequest);
        var service = Service(instance, store, router, settings);

        var written = await service.WriteLayerAsync("team", "acme/payments",
            new ReviewPolicyLayerWriteRequest(JsonNode.Parse("""{ "post": [{ "round": 1, "minConfidence": 0.6 }] }""")!.AsObject(), "stricter round 1"),
            CancellationToken.None);

        var (target, draft) = host.OpenedPullRequests.ShouldHaveSingleItem();
        target.Repo.ShouldBe(BundleRepo);
        draft.BaseRef.ShouldBe("main");
        draft.Branch.ShouldStartWith("antiphon/policy-team-acme-payments-");
        draft.Title.ShouldBe("Review policy: team acme/payments");
        draft.Body.ShouldContain("by alice");
        draft.Body.ShouldContain("stricter round 1");
        draft.Body.ShouldContain("| `post[round=1].minConfidence` | `0.5` | `0.6` |");
        draft.Body.ShouldContain("| `showCost` | `\"footer\"` | (unset) |");
        var file = ReviewTriggerRepoFile.ParsePolicy(draft.Files.ShouldHaveSingleItem().Value);
        draft.Files.Single().Key.ShouldBe("teams/payments/policy.yaml");
        file.Policy!["post"]![0]!["minConfidence"]!.GetValue<double>().ShouldBe(0.6);
        file.Paths.ShouldHaveSingleItem("the policyPaths entry is kept");

        var bundle = written.Bundle.ShouldNotBeNull();
        (bundle.Repo, bundle.Path, bundle.BaseRef, bundle.BundleSha, bundle.PullRequestNumber)
            .ShouldBe((BundleRepo, "teams/payments/policy.yaml", "main", Tip, 9001));
        bundle.PullRequestUrl.ShouldBe($"https://github.com/{BundleRepo}/pull/9001");
        var stored = (await store.FindAsync("team", "acme/payments", CancellationToken.None)).ShouldNotBeNull();
        (stored.Revision, stored.UpdatedBy).ShouldBe((1, "alice"));
        stored.Reason.ShouldBe($"stricter round 1 (pull request https://github.com/{BundleRepo}/pull/9001)");
        (await service.ListLayersAsync(CancellationToken.None)).ShouldHaveSingleItem().Bundle!.Path.ShouldBe("teams/payments/policy.yaml");

        // Runs read the team bundle's policy.yaml, not the stored copy; with the default (database) the stored layer applies as before.
        var context = new ReviewPolicyResolver.Context(ReviewHost.GitHub, "acme/widgets", Team: "acme/payments", RepoFileContent: "");
        var bundleOwned = await Resolver(instance, store, router, settings).ResolveAsync(context, CancellationToken.None);
        bundleOwned.Layers.ShouldNotContain(l => l.Layer == ReviewPolicyLayering.TeamLayer);
        var database = await Resolver(instance, store, router, Settings(ReviewLayerSettings.PolicyEditsDatabase)).ResolveAsync(context, CancellationToken.None);
        database.Layers.ShouldContain(l => l.Layer == ReviewPolicyLayering.TeamLayer && l.Applied);
        ReviewPolicyLayering.ToSettings(database.Policy).EffectivePost[0].MinConfidence.ShouldBe(0.6);

        // The same checks as a stored write: a value outside the instance guard is a 400 and opens nothing.
        var refused = await Should.ThrowAsync<BadRequestException>(() => service.WriteLayerAsync("team", "acme/payments",
            new ReviewPolicyLayerWriteRequest(JsonNode.Parse("""{ "post": [{ "round": 1, "minConfidence": 0.3 }] }""")!.AsObject()), CancellationToken.None));
        refused.Message.ShouldContain("minimum 0.4");
        host.OpenedPullRequests.Count.ShouldBe(1);

        // A graph layer has no bundle and stays in the database.
        var graph = await service.WriteLayerAsync("graph", "pr-review", new ReviewPolicyLayerWriteRequest(new JsonObject { ["showCost"] = "footer" }),
            CancellationToken.None);
        graph.Bundle.ShouldBeNull();
        host.OpenedPullRequests.Count.ShouldBe(1);
    }

    [Test]
    public async Task With_the_default_database_mode_a_team_write_is_stored_and_opens_no_pull_request()
    {
        var (host, router) = Host();
        var store = new MemoryPolicyStore();
        var settings = Settings(ReviewLayerSettings.PolicyEditsDatabase);
        var written = await Service(new ReviewPolicySettings(), store, router, settings).WriteLayerAsync("team", "acme/payments",
            new ReviewPolicyLayerWriteRequest(new JsonObject { ["showCost"] = "footer" }, "why"), CancellationToken.None);

        written.Bundle.ShouldBeNull();
        written.Reason.ShouldBe("why");
        host.OpenedPullRequests.ShouldBeEmpty();
        new ReviewLayerSettings { PolicyEdits = "branch" }.Problems().ShouldContain(p => p.Contains("PolicyEdits"));
        settings.Value.Layers!.Problems().ShouldBeEmpty();
    }

    private static (ScriptedCodeHost Host, CodeHostRouter Router) Host()
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true, CanOpenPullRequests = true };
        host.RefComparisons[(BundleRepo, "main", "main")] = new CodeHostComparison("main", Tip, Tip, 0, 0, []);
        var router = new CodeHostRouter([host], Options.Create(new ReviewCodeHostSettings
        {
            Hosts = new(StringComparer.OrdinalIgnoreCase) { [ReviewCodeHostSettings.DefaultGitHubHostId] = new ReviewCodeHost() },
        }));
        return (host, router);
    }

    private static IOptions<ReviewSettings> Settings(string mode)
    {
        var layers = new ReviewLayerSettings { PolicyEdits = mode };
        layers.Teams[ReviewLayerSettings.DefaultTeam] = new ReviewBundleSourceSettings { Repo = BundleRepo, Path = "teams/{team}", Ref = "main" };
        return Options.Create(new ReviewSettings { Auth = { Mode = ReviewAuthModes.None }, Layers = layers });
    }

    private static ReviewPolicyResolver Resolver(ReviewPolicySettings instance, IReviewPolicyStore store, CodeHostRouter router, IOptions<ReviewSettings> settings) =>
        new(Options.Create(instance), router, store, review: settings);

    private static ReviewPolicyService Service(ReviewPolicySettings instance, IReviewPolicyStore store, CodeHostRouter router, IOptions<ReviewSettings> settings)
    {
        var runs = new InMemoryReviewStore();
        return new ReviewPolicyService(Resolver(instance, store, router, settings), store, runs, new ReviewReadScope(runs, settings, router),
            new ReviewViewer("alice", null, []), TimeProvider.System, router: router, settings: settings);
    }

    private sealed class MemoryPolicyStore : IReviewPolicyStore
    {
        private readonly List<ReviewPolicyLayer> _layers = [];

        public Task<IReadOnlyList<ReviewPolicyLayer>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewPolicyLayer>>(_layers.Where(l => !l.Deleted).ToList());

        public Task<ReviewPolicyLayer?> FindAsync(string scope, string key, CancellationToken ct) =>
            Task.FromResult(_layers.FirstOrDefault(l => l.Scope == scope && l.Key == key));

        public Task<ReviewPolicyLayer?> WriteAsync(string scope, string key, string? policyJson, string actor, string? reason, DateTime now,
            CancellationToken ct)
        {
            var layer = _layers.FirstOrDefault(l => l.Scope == scope && l.Key == key);
            if (layer is null)
                _layers.Add(layer = new ReviewPolicyLayer { Id = Guid.NewGuid(), Scope = scope, Key = key });
            layer.Revision++;
            layer.PolicyJson = policyJson ?? "{}";
            layer.Deleted = policyJson is null;
            layer.UpdatedBy = actor;
            layer.UpdatedAt = now;
            layer.Reason = reason;
            return Task.FromResult<ReviewPolicyLayer?>(layer);
        }

        public Task<IReadOnlyList<ReviewPolicyLayerRevision>> RevisionsAsync(string scope, string key, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewPolicyLayerRevision>>([]);
    }
}
