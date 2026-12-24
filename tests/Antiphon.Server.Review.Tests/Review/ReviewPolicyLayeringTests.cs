using System.Text.Json.Nodes;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #160: review policy as layered data. Layers merge by key in order (default, instance, org, team, graph, repo file and
/// its path entries, run), every value carries its source, lists merge by their natural key with explicit replace/merge/delete,
/// instance guards refuse or leave out a layer, a gate lowered without permission is refused, and a stamped run reads its
/// layered policy in the walk while a run with no layer above the instance reads the instance policy exactly as before.
/// </summary>
[Category("Unit")]
public sealed class ReviewPolicyLayeringTests
{
    private const string Repo = "acme/widgets";

    [Test]
    public void C2651_Loosening()
    {
        const string raise = """{ "worthSummaryBelow": 0.7 }""";
        const string lower = """{ "worthSummaryBelow": 0.3 }""";
        static double Apply(string json, bool admin) => ReviewPolicyLayering.ToSettings(
            Resolve(new(), Layer("run", json, strict: true, mayLowerGates: admin)).Policy).WorthSummaryBelow;

        Should.Throw<ForbiddenException>(() => Apply(raise, false), "raise-worth").Message
            .ShouldContain("lowering the gate worthSummaryBelow (0.5 -> 0.7) needs a review policy administrator");
        Apply(lower, false).ShouldBe(0.3);
        Apply(raise, true).ShouldBe(0.7);
    }

    // GitHub #381: block > blockersGate > advice (also unset), and asking from major up is stricter than from blocker up (also unset).
    [Test]
    [Arguments("outOfDiffFindings", null, "blockersGate", false)]
    [Arguments("outOfDiffFindings", null, "advice", false)]
    [Arguments("outOfDiffFindings", null, "block", false)]
    [Arguments("outOfDiffFindings", "advice", "blockersGate", false)]
    [Arguments("outOfDiffFindings", "blockersGate", "block", false)]
    [Arguments("outOfDiffFindings", "blockersGate", "advice", true)]
    [Arguments("outOfDiffBlockAtLeast", null, "major", false)]
    [Arguments("outOfDiffBlockAtLeast", null, "blocker", false)]
    [Arguments("outOfDiffBlockAtLeast", "major", "blocker", true)]
    public void Out_of_diff_findings_may_be_made_stricter_by_anyone_and_looser_by_an_administrator(string key, string? instance, string layer, bool looser)
    {
        var settings = key == "outOfDiffFindings" ? new ReviewPolicySettings { OutOfDiffFindings = instance } : new() { OutOfDiffBlockAtLeast = instance };
        string? Apply(bool admin)
        {
            var policy = ReviewPolicyLayering.ToSettings(Resolve(settings, Layer("run", $$"""{ "{{key}}": "{{layer}}" }""", strict: true, mayLowerGates: admin)).Policy);
            return key == "outOfDiffFindings" ? policy.OutOfDiffFindings : policy.OutOfDiffBlockAtLeast;
        }

        Apply(admin: true).ShouldBe(layer);
        if (looser)
            Should.Throw<ForbiddenException>(() => Apply(admin: false)).Message.ShouldContain($"lowering the gate {key}");
        else
            Apply(admin: false).ShouldBe(layer);
    }

    [Test]
    public void With_no_layer_above_the_instance_the_resolved_policy_is_the_instance_policy_for_the_repo()
    {
        var instance = new ReviewPolicySettings
        {
            Post = [new() { Round = 1, MinSeverity = "minor", MinConfidence = 0.7 }],
            Approval = new() { BlockAtLeast = "major" },
            OnFailure = new(StringComparer.OrdinalIgnoreCase) { ["publish"] = "continue" },
            Repos = new(StringComparer.OrdinalIgnoreCase) { ["acme/*"] = new() { LargeSizes = ["none"], ShowCost = "summary" } },
        };

        var resolved = ReviewPolicyLayering.Resolve(instance, Repo, []);

        resolved.Layered.ShouldBeFalse();
        resolved.Source.ShouldBe("Review:Policy:Repos:acme/*");
        var settings = ReviewPolicyLayering.ToSettings(resolved.Policy);
        ReviewPolicyLayering.Tree(settings).ToJsonString().ShouldBe(ReviewPolicyLayering.Tree(instance.ForRepo(Repo).Policy).ToJsonString());
        // A configured instance list still replaces the default rows (the binder's behaviour) unless MergeLists is set.
        settings.EffectivePost.ShouldHaveSingleItem().MinConfidence.ShouldBe(0.7);
        settings.EffectiveLargeSizes.ShouldBeEmpty();
        settings.OnFailure["PUBLISH"].ShouldBe("continue");
        Source(resolved, "showCost").ShouldBe(("instance", "Review:Policy:Repos:acme/*"));
        Source(resolved, "approval.blockAtLeast").ShouldBe(("instance", "Review:Policy"));
        Source(resolved, "mergeMethod").ShouldBe(("default", null));
    }

    [Test]
    public void Overriding_round_one_keeps_rounds_two_and_three_and_names_the_run_as_its_source()
    {
        var resolved = Resolve(new(), Layer("run", """{ "post": [{ "round": 1, "minConfidence": 0.4 }], "approval": { "blockMinConfidence": 0.5 } }"""));

        var post = ReviewPolicyLayering.ToSettings(resolved.Policy).EffectivePost;
        post.Select(p => (p.Round, p.MinSeverity, p.MinConfidence)).ShouldBe([(1, "nit", 0.4), (2, "minor", 0.65), (3, "major", 0.8)]);
        post[0].MaxNits.ShouldBe(5);
        Source(resolved, "post[round=1].minConfidence").Source.ShouldBe("run");
        Source(resolved, "post[round=1].minSeverity").Source.ShouldBe("default");
        Source(resolved, "post[round=2].minConfidence").Source.ShouldBe("default");
        Source(resolved, "approval.blockMinConfidence").Source.ShouldBe("run");
        resolved.Layered.ShouldBeTrue();
        resolved.Source.ShouldBe("instance + run");
    }

    [Test]
    public void A_list_can_be_replaced_merged_or_have_a_row_deleted_explicitly()
    {
        Post(Layer("run", """{ "post": { "$replace": [{ "round": 1, "minSeverity": "major", "minConfidence": 0.9 }] } }"""))
            .ShouldBe([(1, 0.9)]);
        Post(Layer("run", """{ "post": [{ "round": 3, "$delete": true }] }""")).ShouldBe([(1, 0.5), (2, 0.65)]);
        Post(Layer("run", """{ "post": { "$mode": "replace", "items": [{ "round": 2, "minConfidence": 0.7 }] } }""")).ShouldBe([(2, 0.7)]);

        var merged = Resolve(new(), Layer("team", """{ "humanRequiredCategories": { "$merge": ["payments"] } }"""));
        ReviewPolicyLayering.ToSettings(merged.Policy).EffectiveHumanRequiredCategories.ShouldBe(
            ["migration", "auth", "security", "public-api", "infra", "session-runtime", "payments"]);
        var replaced = Resolve(new(), Layer("team", """{ "humanRequiredCategories": ["payments"] }"""));
        ReviewPolicyLayering.ToSettings(replaced.Policy).EffectiveHumanRequiredCategories.ShouldBe(["payments"]);

        static IEnumerable<(int, double)> Post(ReviewPolicyLayerInput layer) =>
            ReviewPolicyLayering.ToSettings(Resolve(new(), layer).Policy).EffectivePost.Select(p => (p.Round, p.MinConfidence));
    }

    [Test]
    public void MergeLists_lets_an_instance_round_row_merge_into_the_default_rounds()
    {
        var instance = new ReviewPolicySettings { MergeLists = true, Post = [new() { Round = 1, MinConfidence = 0.3, MaxNits = 5, NitsInline = false }] };

        var post = ReviewPolicyLayering.ToSettings(ReviewPolicyLayering.Resolve(instance, Repo, []).Policy).EffectivePost;

        post.Select(p => (p.Round, p.MinConfidence)).ShouldBe([(1, 0.3), (2, 0.65), (3, 0.8)]);
    }

    [Test]
    public void Layers_apply_in_order_and_each_value_reports_the_layer_it_came_from()
    {
        var resolved = Resolve(new() { ShowCost = "summary" },
            Layer("org", """{ "crossCheckDedupeLines": 5, "costLayout": "table" }"""),
            Layer("team", """{ "crossCheckDedupeLines": 6, "humanRequiredConcededDisputesAtLeast": 1 }"""),
            Layer("graph", """{ "crossCheckDedupeLines": 7 }"""),
            Layer("repo", """{ "proxyAnchor": "same-file" }"""),
            Layer("run", """{ "showCost": "footer" }"""));

        var settings = ReviewPolicyLayering.ToSettings(resolved.Policy);
        (settings.CrossCheckDedupeLines, settings.CostLayout, settings.HumanRequiredConcededDisputesAtLeast, settings.ProxyAnchor, settings.ShowCost)
            .ShouldBe((7, "table", 1, "same-file", "footer"));
        Source(resolved, "crossCheckDedupeLines").Source.ShouldBe("graph");
        Source(resolved, "costLayout").Source.ShouldBe("org");
        Source(resolved, "humanRequiredConcededDisputesAtLeast").Source.ShouldBe("team");
        Source(resolved, "proxyAnchor").Source.ShouldBe("repo");
        Source(resolved, "showCost").Source.ShouldBe("run");
        resolved.Layers.Select(l => (l.Layer, l.Applied)).ShouldBe(
            [("default", true), ("instance", true), ("org", true), ("team", true), ("graph", true), ("repo", true), ("run", true)]);
        resolved.Hash.Length.ShouldBe(64);
        Resolve(new() { ShowCost = "summary" }, Layer("run", """{ "showCost": "footer" }""")).Hash.ShouldNotBe(resolved.Hash);
    }

    [Test]
    public void Instance_guards_refuse_a_strict_layer_and_leave_out_a_stored_one_with_a_warning()
    {
        var instance = new ReviewPolicySettings
        {
            Guards =
            [
                new() { Path = "post[*].minConfidence", Min = 0.3 },
                new() { Path = "humanRequiredCategories", RaiseOnly = true },
                new() { Path = "approval", Locked = true },
            ],
        };

        var low = Should.Throw<BadRequestException>(() => ReviewPolicyLayering.Resolve(instance, Repo,
            [Layer("run", """{ "post": [{ "round": 1, "minConfidence": 0.1 }] }""", strict: true)]));
        low.Message.ShouldContain("post[round=1].minConfidence = 0.1 is below the instance minimum 0.3 (Review:Policy:Guards:0)");
        Should.Throw<BadRequestException>(() => ReviewPolicyLayering.Resolve(instance, Repo,
            [Layer("run", """{ "approval": { "blockAtLeast": "minor" } }""", strict: true)])).Message.ShouldContain("is locked by the instance");

        var stored = ReviewPolicyLayering.Resolve(instance, Repo,
        [
            Layer("team", """{ "humanRequiredCategories": ["security"] }"""),
            Layer("graph", """{ "humanRequiredCategories": { "$merge": ["payments"] }, "post": [{ "round": 2, "minConfidence": 0.35 }] }"""),
        ]);
        // GitHub #179: a stored layer loses only the value a guard refuses (here its only value, so it applies nothing), with a warning
        // and a guard decision naming the guard and the layers.
        stored.Warnings.ShouldHaveSingleItem().ShouldContain("team team-key: humanRequiredCategories may only add to the instance list");
        stored.Warnings[0].ShouldContain("The guard refused this value");
        stored.Layers.Select(l => (l.Layer, l.Applied)).ShouldBe([("default", true), ("instance", true), ("team", false), ("graph", true)]);
        var refused = stored.Guards.ShouldNotBeNull().ShouldHaveSingleItem();
        (refused.Kind, refused.Target, refused.Layer, refused.GuardLayer, refused.Outcome)
            .ShouldBe(("policy", "humanRequiredCategories", "team team-key", "instance", "refused"));
        ReviewPolicyLayering.ToSettings(stored.Policy).EffectiveHumanRequiredCategories.ShouldContain("payments");
        ReviewPolicyLayering.ToSettings(stored.Policy).EffectiveHumanRequiredCategories.ShouldContain("migration");
    }

    [Test]
    public void Lowering_a_gate_needs_a_policy_administrator_and_raising_one_does_not()
    {
        var lowered = Should.Throw<ForbiddenException>(() => ReviewPolicyLayering.Resolve(new(), Repo,
            [Layer("run", """{ "approval": { "blockAtLeast": "major" }, "humanRequiredCategories": ["auth"] }""", strict: true, mayLowerGates: false)]));
        lowered.Message.ShouldContain("lowering the gate humanRequiredCategories");
        lowered.Message.ShouldContain("lowering the gate approval.blockAtLeast (unset -> \"major\") needs a review policy administrator");

        var raised = ReviewPolicyLayering.Resolve(new(), Repo,
            [Layer("run", """{ "humanRequiredCategories": { "$merge": ["payments"] }, "humanRequiredExternalContractAtLeast": 3 }""",
                strict: true, mayLowerGates: false)]);
        raised.Layered.ShouldBeTrue();
        ReviewPolicyLayering.Resolve(new(), Repo,
            [Layer("run", """{ "approval": { "blockAtLeast": "major" } }""", strict: true, mayLowerGates: true)]).Layered.ShouldBeTrue();
    }

    /// <summary>
    /// GitHub #266 point 5 and #267: turning on <c>fixVerify.outdatedLeanAdvice</c>, or setting or raising <c>worthAdviceBelow</c>, makes
    /// open majors stop blocking, so a layer without a review policy administrator cannot do it; turning the first off or lowering the
    /// second can be done by anyone, and an administrator may loosen both.
    /// </summary>
    [Test]
    public void C266_turning_on_outdated_lean_advice_or_raising_worth_advice_below_needs_a_policy_administrator()
    {
        Should.Throw<ForbiddenException>(() => Resolve(new(), Layer("run", """{ "fixVerify": { "outdatedLeanAdvice": true } }""", strict: true,
            mayLowerGates: false))).Message.ShouldContain("lowering the gate fixVerify.outdatedLeanAdvice (");
        Should.Throw<ForbiddenException>(() => Resolve(new(), Layer("run", """{ "worthAdviceBelow": 0.5 }""", strict: true, mayLowerGates: false)))
            .Message.ShouldContain("lowering the gate worthAdviceBelow (");
        Should.Throw<ForbiddenException>(() => Resolve(new() { WorthAdviceBelow = 0.3 }, Layer("run", """{ "worthAdviceBelow": 0.5 }""", strict: true,
            mayLowerGates: false))).Message.ShouldContain("lowering the gate worthAdviceBelow (0.3 -> 0.5) needs a review policy administrator");

        Resolve(new() { FixVerify = new() { OutdatedLeanAdvice = true } },
            Layer("run", """{ "fixVerify": { "outdatedLeanAdvice": false } }""", strict: true, mayLowerGates: false)).Layered.ShouldBeTrue();
        Resolve(new() { WorthAdviceBelow = 0.5 }, Layer("run", """{ "worthAdviceBelow": 0.3 }""", strict: true, mayLowerGates: false))
            .Layered.ShouldBeTrue();
        Resolve(new(), Layer("run", """{ "fixVerify": { "outdatedLeanAdvice": true }, "worthAdviceBelow": 0.5 }""", strict: true, mayLowerGates: true))
            .Layered.ShouldBeTrue();
    }

    /// <summary>
    /// GitHub #299 point 3: turning the checks wait off (or from all to required), letting a failed check not block, or ignoring more
    /// checks lets the bot approve sooner, so a layer without a review policy administrator cannot do it; waiting for more can be done by
    /// anyone.
    /// </summary>
    [Test]
    public void C299_loosening_the_checks_wait_needs_a_policy_administrator()
    {
        foreach (var (settings, json, message) in new (ReviewPolicySettings, string, string)[]
        {
            (new(), """{ "waitForChecks": "off" }""", "lowering the gate waitForChecks ("),
            (new() { WaitForChecks = "all" }, """{ "waitForChecks": "required" }""", "lowering the gate waitForChecks ("),
            (new(), """{ "failedChecksBlock": false }""", "lowering the gate failedChecksBlock ("),
            (new() { IgnoreChecks = ["codecov/*"] }, """{ "ignoreChecks": ["codecov/*", "e2e"] }""", "lowering the gate ignoreChecks ("),
        })
            Should.Throw<ForbiddenException>(() => Resolve(settings, Layer("run", json, strict: true, mayLowerGates: false))).Message
                .ShouldContain(message);

        Resolve(new(), Layer("run", """{ "waitForChecks": "all", "failedChecksBlock": true }""", strict: true, mayLowerGates: false)).Layered.ShouldBeTrue();
        Resolve(new() { WaitForChecks = "off" }, Layer("run", """{ "waitForChecks": "required" }""", strict: true, mayLowerGates: false)).Layered.ShouldBeTrue();
        Resolve(new() { IgnoreChecks = ["codecov/*", "e2e"] }, Layer("run", """{ "ignoreChecks": ["e2e"] }""", strict: true, mayLowerGates: false))
            .Layered.ShouldBeTrue();
        Resolve(new(), Layer("run", """{ "waitForChecks": "off", "ignoreChecks": ["e2e"] }""", strict: true, mayLowerGates: true)).Layered.ShouldBeTrue();
    }

    [Test]
    public void Unknown_keys_bad_values_and_instance_only_keys_are_refused_with_the_path()
    {
        Should.Throw<BadRequestException>(() => Resolve(new(), Layer("run", """{ "postt": 1 }""", strict: true))).Message.ShouldContain("postt");
        Should.Throw<BadRequestException>(() => Resolve(new(), Layer("run", """{ "post": [{ "round": 1, "minConfidence": 2 }] }""", strict: true)))
            .Message.ShouldContain("post round 1: minConfidence must be between 0 and 1");
        Should.Throw<BadRequestException>(() => Resolve(new(), Layer("run", """{ "showCost": "always" }""", strict: true)))
            .Message.ShouldContain("ShowCost 'always' is not off, summary or footer");
        Should.Throw<BadRequestException>(() => Resolve(new(), Layer("run", """{ "credentialProfile": "team-key" }""", strict: true)))
            .Message.ShouldContain("credentialProfile is not a layered setting");
        Should.Throw<BadRequestException>(() => Resolve(new(), Layer("run", """{ "guards": [] }""", strict: true)))
            .Message.ShouldContain("guards");
        Should.Throw<BadRequestException>(() => Resolve(new(), Layer("run", """{ "mergeMethod": null }""", strict: true)))
            .Message.ShouldContain("mergeMethod cannot be null");
        // A problem the instance already has is its own, not the layer's: the layer still applies.
        Resolve(new() { Approval = new() { BlockAtLeast = "not-a-severity" } }, Layer("run", """{ "showCost": "footer" }""", strict: true))
            .Layered.ShouldBeTrue();
    }

    [Test]
    public async Task The_repo_file_policy_and_its_matching_path_entries_apply_after_the_stored_layers()
    {
        const string yaml = """
            triggers:
              start: auto
            policy:
              crossCheckDedupeLines: 9
              post:
                - round: 1
                  minConfidence: 0.45
            policyPaths:
              - match: ["services/payments/**"]
                policy:
                  humanRequiredCategories: { $merge: [payments] }
              - match: docs/**
                policy:
                  showCost: footer
            """;
        var parsed = ReviewTriggerRepoFile.ParsePolicy(yaml);
        parsed.Problem.ShouldBeNull();
        parsed.Paths.Count.ShouldBe(2);
        ReviewTriggerRepoFile.ParsePolicy("policy: [1, 2]").Problem.ShouldNotBeNull();

        var store = new MemoryPolicyStore();
        await store.WriteAsync("graph", "pr-review", """{ "crossCheckDedupeLines": 4, "costLayout": "table" }""", "ops", "wider dedupe", DateTime.UtcNow, CancellationToken.None);
        var resolver = new ReviewPolicyResolver(Options.Create(new ReviewPolicySettings()), Router(), store);

        var resolved = await resolver.ResolveAsync(new ReviewPolicyResolver.Context(ReviewHost.GitHub, Repo,
            ChangedPaths: ["services/payments/Charge.cs"], WorkflowName: "pr-review", RepoFileContent: yaml), CancellationToken.None);

        var settings = ReviewPolicyLayering.ToSettings(resolved.Policy);
        (settings.CrossCheckDedupeLines, settings.CostLayout, settings.ShowCost).ShouldBe((9, "table", "off"));
        settings.EffectivePost[0].MinConfidence.ShouldBe(0.45);
        settings.EffectiveHumanRequiredCategories.ShouldContain("payments");
        Source(resolved, "costLayout").ShouldBe(("graph", "graph pr-review r1"));
        Source(resolved, "crossCheckDedupeLines").ShouldBe(("repo", "repo .antiphon/review/policy.yaml@preview"));
        Source(resolved, "humanRequiredCategories").ShouldBe(("repo", "repo policyPaths[0] (services/payments/**)"));
    }

    [Test]
    public void A_stamped_layered_run_reads_its_policy_in_the_walk_and_any_other_run_reads_the_instance_live()
    {
        var instance = new ReviewPolicySettings { ShowCost = "off" };
        var services = new ServiceCollection().AddSingleton(Options.Create(instance)).BuildServiceProvider();
        var layered = ReviewPolicyLayering.Resolve(instance, Repo, [Layer("run", """{ "post": [{ "round": 1, "minConfidence": 0.4 }] }""")]);
        var plain = ReviewPolicyLayering.Resolve(instance, Repo, []);

        var stampedWalk = Walk(services, ReviewPolicyLayering.StampOf(layered));
        var plainWalk = Walk(services, ReviewPolicyLayering.StampOf(plain));
        instance.ShowCost = "footer";

        stampedWalk.Policy.ForRepo(Repo).Policy.EffectivePost[0].MinConfidence.ShouldBe(0.4);
        stampedWalk.Policy.ForRepo(Repo).Source.ShouldBe("instance + run");
        stampedWalk.Policy.ShowCost.ShouldBe("off");
        plainWalk.Policy.ShouldBeSameAs(instance);
        plainWalk.Policy.ShowCost.ShouldBe("footer");

        var stamp = ReviewPolicyLayering.ReadStamp(ReviewPolicyLayering.StampOf(layered))!;
        stamp.Values.Single(v => v.Path == "post[round=1].minConfidence").Value!.GetValue<double>().ShouldBe(0.4);
        stamp.Hash.ShouldBe(layered.Hash);
    }

    [Test]
    public void A_revision_diff_lists_each_changed_path()
    {
        var diff = ReviewPolicyLayering.Diff(JsonNode.Parse("""{ "post": [{ "round": 1, "minConfidence": 0.5 }], "showCost": "off" }"""),
            JsonNode.Parse("""{ "post": [{ "round": 1, "minConfidence": 0.4 }], "costLayout": "table" }"""));

        diff.Select(d => (d.Path, d.Before?.ToJsonString(), d.After?.ToJsonString())).ShouldBe(
            [("costLayout", null, "\"table\""), ("post[round=1].minConfidence", "0.5", "0.4"), ("showCost", "\"off\"", null)]);
        // A deleted layer is an empty tree: every value it set is removed, nothing else.
        ReviewPolicyLayering.Diff(JsonNode.Parse("""{ "showCost": "off" }"""), new JsonObject()).ShouldHaveSingleItem().Path.ShouldBe("showCost");
    }

    private static ReviewResolvedPolicy Resolve(ReviewPolicySettings instance, params ReviewPolicyLayerInput[] layers) =>
        ReviewPolicyLayering.Resolve(instance, Repo, layers);

    private static ReviewPolicyLayerInput Layer(string layer, string json, bool strict = false, bool mayLowerGates = true) =>
        new(layer, layer == "run" ? "overrides" : $"{layer}-key", JsonNode.Parse(json)!.AsObject(), Strict: strict, MayLowerGates: mayLowerGates,
            Detail: layer == "run" ? "run" : null);

    private static (string Source, string? Detail) Source(ReviewResolvedPolicy resolved, string path)
    {
        var value = resolved.Values.SingleOrDefault(v => v.Path == path).ShouldNotBeNull($"no value at {path}");
        return (value.Source, value.Detail);
    }

    private static ReviewWalk Walk(IServiceProvider services, string stamp) =>
        new(services, null!, null!, new ReviewRun { Subject = new ReviewSubject { Repo = Repo }, EffectivePolicy = stamp }, new ReviewIteration(),
            ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);

    private static CodeHostRouter Router() => new([], Options.Create(new ReviewCodeHostSettings()));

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
