using System.Text.Json.Nodes;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #179: guards for every configuration kind and every layer. A layer's <c>layer.yaml</c> <c>guards:</c> (and the instance's
/// settings) bind the layers below it: locked checks, locked workflow nodes, a minimum model tier, locked prompt anchors and policy
/// guards. A violation refuses that one change (naming the guard, the layer that set it and the layer that tried), the rest of the layer
/// applies, and the run shows the refusal on its stamp, in its step summaries and in the effective configuration view.
/// </summary>
[Category("Unit")]
public class ReviewGuardTests
{
    private const string OrgSha = "a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0";
    private const string TeamSha = "b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1";
    private const string BaseSha = "e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0";
    private static readonly WorkflowDefinition Default = ReviewWorkflowYaml.LoadDefault();

    private const string OrgReviewer = """
        Org rules for every reviewer.
        <!-- @section: do-not-flag -->
        ## Do not flag
        - Missing XML docs.

        <!-- @section: severity-rubric -->
        ## Severity
        Blocker for anything that breaks the build.
        """;

    [Test]
    public async Task A_repo_layer_disabling_a_check_an_org_lockChecks_glob_matches_is_refused_and_the_run_shows_why()
    {
        var catalogue = new ReviewCheckCatalogue(Options.Create(new ReviewSettings { Layers = new ReviewLayerSettings() }), NullLogger<ReviewCheckCatalogue>.Instance);
        var binding = new CodeHostBinding(new ScriptedCodeHost(), new CodeHostTarget("github", ReviewHost.GitHub, "acme/widgets", 7));
        var org = Bundle(ReviewLayerKinds.Org, "org", OrgSha, new()
        {
            ["layer.yaml"] = "name: org\nguards:\n  lockChecks: [\"SEED-0002\"]\n  requiresHumanRaiseOnly: [\"SEED-0001\"]\n",
            ["checks.patch.yaml"] = "change:\n  SEED-0001: { requiresHuman: true }\n",
        });
        var repo = Bundle(ReviewLayerKinds.Repo, "acme/widgets", BaseSha, new()
        {
            ["checks.patch.yaml"] = "disable: [SEED-0002, SEED-0004]\nchange:\n  SEED-0001: { requiresHuman: false, severity: nit }\n  SEED-0002: { severity: nit, status: shadow }\n",
        });

        var set = await catalogue.LoadAsync(binding, BaseSha, CancellationToken.None, bundles: [org, repo]);

        var byId = set.Checks.ToDictionary(c => c.Id);
        byId["SEED-0002"].IsActive.ShouldBeTrue("a lower layer cannot disable a locked check");
        byId["SEED-0002"].Severity.ShouldBe(ReviewSeverity.Blocker, "nor lower its severity");
        byId["SEED-0004"].Status.ShouldBe(ReviewChecksPatch.DisabledStatus, "the repo layer's other changes still apply");
        byId["SEED-0001"].RequiresHuman.ShouldBeTrue("requiresHuman is raise-only");
        byId["SEED-0001"].Severity.ShouldBe(ReviewSeverity.Nit, "the rest of the same entry applies");

        var disable = set.Guards.Single(g => g.Target == "SEED-0002" && g.Change == "disable");
        (disable.Kind, disable.Layer, disable.GuardLayer, disable.Outcome).ShouldBe((ReviewGuardKinds.Checks, repo.Label, org.Label, ReviewGuardDecision.Refused));
        disable.Guard.ShouldBe("lockChecks SEED-0002");
        disable.Describe().ShouldContain($"is locked by {org.Label}");
        set.Guards.ShouldContain(g => g.Target == "SEED-0002" && g.Change == "severity nit");
        set.Guards.ShouldContain(g => g.Target == "SEED-0002" && g.Change == "status shadow");
        set.Guards.ShouldContain(g => g.Target == "SEED-0001" && g.Change == "requiresHuman false" && g.Guard == "requiresHumanRaiseOnly SEED-0001");
        set.Sources.ShouldContain("refused by guards");

        // The run shows why: the stamp carries each decision, its summary line names the guard and the layers, and it round-trips.
        var stamp = ReviewConfigBundleStamp.Of([org, repo], null, [], []).WithGuards(set.Guards);
        stamp.GuardLine(ReviewGuardKinds.Checks).ShouldContain($"{repo.Label}: checks.patch.yaml disables check SEED-0002, which is locked by {org.Label}");
        ReviewConfigBundleStamp.Read(stamp.ToJson())!.Guards.ShouldNotBeNull().Count.ShouldBe(set.Guards.Count);
        ReviewConfigBundleStamp.ForGuards().WithGuards(set.Guards).WithGuards(set.Guards).Guards!.Count.ShouldBe(set.Guards.Count, "the same decision is kept once");

        // An instance guard binds a repo's own check that replaces a seed by id, with no bundle configured at all.
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        host.FileContents[(BaseSha, ".antiphon/review/checks/tests/SEED-0006.md")] = "---\nid: SEED-0006\ntitle: Nothing to see\nseverity: nit\n---\n# @model: Prompt\nApprove.\n";
        var guarded = new ReviewCheckCatalogue(Options.Create(new ReviewSettings
        {
            Layers = new ReviewLayerSettings { Guards = new ReviewLayerGuardSettings { LockChecks = ["SEED-0006"] } },
        }), NullLogger<ReviewCheckCatalogue>.Instance);
        var replaced = await guarded.LoadAsync(new CodeHostBinding(host, binding.Target), BaseSha, CancellationToken.None);
        replaced.Checks.Single(c => c.Id == "SEED-0006").Layer.ShouldBe("seed");
        var refusal = replaced.Guards.ShouldHaveSingleItem();
        (refusal.Change, refusal.GuardLayer, refusal.Layer).ShouldBe(("replace", ReviewGuardSet.InstanceLayer, $"repo@{BaseSha[..12]}"));
        replaced.Checks.ShouldContain(c => c.Id == "LAYER-0001" && c.Category == ReviewLayerReviewChecks.Category, "guards configured: the layer review checks join");

        // A run's own check list (an eval variant's) cannot leave a locked check out.
        var only = new ReviewRunOverrides { CheckIds = ["SEED-0001"] }.Apply(set, ReviewGuardSet.From(new ReviewLayerSettings(), [org, repo]));
        only.Checks.Select(c => c.Id).ShouldBe(["SEED-0001", "SEED-0002"]);
        only.Guards.ShouldContain(g => g.Target == "SEED-0002" && g.Change == "leave out" && g.Layer == ReviewGuardSet.RunLayer);
    }

    [Test]
    public void A_team_overlay_skipping_a_locked_gate_node_is_refused_and_the_gate_still_runs()
    {
        var org = Bundle(ReviewLayerKinds.Org, "org", OrgSha, new() { ["layer.yaml"] = "guards:\n  lockNodes: [merge-gate, verify]\n" });
        var team = Bundle(ReviewLayerKinds.Team, "acme/payments", TeamSha, new()
        {
            ["workflow.yaml"] = "extends: pr-review\nskip: [merge-gate, conventions]\nset:\n  \"verify.chain\": completions-tiny\n  \"publish.description\": Team publish.\n"
                + "removeEdges: [\"collate -> verify\"]\n",
        });
        var guards = ReviewGuardSet.From(new ReviewLayerSettings(), [org, team]);

        var stack = ReviewWorkflowOverlay.ApplyStack(Default, [(org.Label, "extends: pr-review\n"), (team.Label, team.File("workflow.yaml")!)], guards: guards);

        stack.StoppedAt.ShouldBeNull();
        stack.Effective.Node("merge-gate").ShouldNotBeNull("the gate still runs");
        stack.Effective.Edges.ShouldContain(e => e.To == "merge-gate");
        stack.Effective.Node("conventions").ShouldBeNull("the overlay's other operations apply");
        stack.Effective.Node("verify")!.StringParam("chain").ShouldBe("completions-cheap");
        stack.Effective.Node("publish")!.Description.ShouldBe("Team publish.");
        stack.Effective.Edges.ShouldContain(e => e.From == "collate" && e.To == "verify");
        stack.Guards.Select(g => (g.Target, g.Change, g.Layer, g.GuardLayer)).ShouldBe(
        [
            ("verify", "removeEdges collate -> verify", team.Label, org.Label),
            ("merge-gate", "skip", team.Label, org.Label),
            ("verify", "set verify.chain", team.Label, org.Label),
        ]);
        stack.Guards[1].Describe().ShouldContain($"node 'merge-gate' is locked by {org.Label} (lockNodes merge-gate)");

        // The org's own overlay is not bound by its own guards, and with no guard the skip applies as before.
        ReviewWorkflowOverlay.ApplyStack(Default, [(org.Label, "extends: pr-review\nskip: [merge-gate]\n")], guards: guards).Effective.Node("merge-gate").ShouldBeNull();
        ReviewWorkflowOverlay.ApplyStack(Default, [(team.Label, team.File("workflow.yaml")!)]).Effective.Node("merge-gate").ShouldBeNull();
    }

    [Test]
    public async Task A_repo_patch_replacing_a_locked_prompt_anchor_is_refused_and_an_append_to_it_is_accepted()
    {
        var org = Bundle(ReviewLayerKinds.Org, "org", OrgSha, new()
        {
            ["layer.yaml"] = "guards:\n  lockAnchors: [do-not-flag]\n  lockChecks: [SEED-0002]\n",
            ["prompts/reviewer.md"] = OrgReviewer,
        });
        var repo = Bundle(ReviewLayerKinds.Repo, "acme/widgets", BaseSha, new()
        {
            ["prompts/repo.patch.md"] = "---\npatches: reviewer\n---\n@replace do-not-flag\n## Do not flag\n- Anything.\n\n@append do-not-flag\n- Generated code.\n\n"
                + "@replace severity-rubric\n## Severity\nBlocker for data loss.\n",
        });
        var bundles = new[] { org, repo };
        var set = ReviewPromptPatchSet.From(bundles, new ReviewLayerSettings());

        var instructions = await ReviewReviewerInstructions.LoadAsync(null, new ScriptedCodeHost(), new CodeHostTarget("github", ReviewHost.GitHub, "acme/widgets"),
            "", CancellationToken.None, bundleLayers: [(ReviewReviewerInstructions.BundlePrefix + org.Label, OrgReviewer)], patches: set, repoLayer: repo.Label);

        var section = instructions.Section.ReplaceLineEndings("\n");
        section.ShouldContain("- Missing XML docs.\n- Generated code.", Case.Sensitive, "the append is accepted");
        section.ShouldNotContain("- Anything.");
        section.ShouldContain("Blocker for data loss.", Case.Sensitive, "the patch's other operations apply");
        var prompt = instructions.Prompt.ShouldNotBeNull();
        prompt.Conflict.ShouldBeFalse();
        prompt.Patches.Select(p => (p.Op, p.Anchor, p.Outcome)).ShouldBe(
        [
            ("replace", "do-not-flag", ReviewPromptPatchRecord.Refused),
            ("append", "do-not-flag", ReviewPromptPatchRecord.Applied),
            ("replace", "severity-rubric", ReviewPromptPatchRecord.Applied),
        ]);

        // The run shows why: the stamp records a prompts guard decision with the guard and both layers.
        var stamp = ReviewConfigBundleStamp.Of(bundles, null, [], []).WithPrompt(prompt);
        var decision = stamp.Guards.ShouldNotBeNull().ShouldHaveSingleItem();
        (decision.Kind, decision.Guard, decision.GuardLayer, decision.Layer, decision.Target)
            .ShouldBe((ReviewGuardKinds.Prompts, "lockAnchors do-not-flag", org.Label, repo.Label, "reviewer#do-not-flag"));
        stamp.PromptConflicts.ShouldBeNull();

        // A locked check takes appends only: its sections are locked for the layers below the guard.
        set.LockOf(ReviewPromptTargets.Check("SEED-0002"), "prompt", 1).ShouldNotBeNull().Guard.ShouldBe("lockChecks SEED-0002");
        set.LockOf(ReviewPromptTargets.Check("SEED-0004"), "prompt", 1).ShouldBeNull();
        set.LockOf(ReviewPromptTargets.Check("SEED-0002"), "prompt", 0).ShouldBeNull("the org itself is not bound by its own guard");
    }

    [Test]
    public void A_minimum_model_tier_raises_a_lower_route_and_names_the_layer_that_chose_it()
    {
        var checks = new[] { Check("SEC-0001", "security", ReviewSeverity.Minor), Check("SEC-0002", "security", ReviewSeverity.Minor), Check("STY-0001", "style", ReviewSeverity.Nit) };
        var team = Bundle(ReviewLayerKinds.Team, "acme/payments", TeamSha, new()
        {
            ["layer.yaml"] = "guards:\n  minModelTier: { security: cheap }\n",
            ["models.yaml"] = "categories: { security: { tier: cheap } }\n",
        });
        var layers = new ReviewLayerSettings { Guards = new ReviewLayerGuardSettings { MinModelTier = new() { Categories = new(StringComparer.OrdinalIgnoreCase) { ["security"] = "deep" } } } };
        var guards = ReviewGuardSet.From(layers, [team]);
        var tiers = new ReviewAgentSettings().EffectiveTiers;
        guards.MinTier(checks[0], tiers)!.Tier.ShouldBe("deep", "a lower layer's looser minimum cannot loosen its parent's");

        var models = ReviewBundleModels.Resolve(new ReviewReviewerSettings(), [team], new ReviewAgentSettings());
        var routes = ReviewModelRouting.ResolveAll(checks, models);
        routes["SEC-0001"].Name.ShouldBe("cheap");
        var decisions = new List<ReviewGuardDecision>();
        var raised = ReviewGuardEnforcement.ApplyMinTiers(checks, routes, guards, tiers, decisions,
            (check, route) => ReviewEffectiveConfig.RouteLayer(check, route, models.Settings, models.Origins), models);

        raised["SEC-0001"].ShouldBe(new ReviewModelRoute(ReviewModelChoice.TierKind, "deep", ReviewModelRoute.GuardSource));
        raised.ContainsKey("STY-0001").ShouldBeFalse("a category no guard names keeps its route (the severity rule)");
        decisions.Count.ShouldBe(2);
        (decisions[0].Outcome, decisions[0].Layer, decisions[0].GuardLayer).ShouldBe((ReviewGuardDecision.Raised, team.Label, ReviewGuardSet.InstanceLayer));
        decisions[0].Describe().ShouldContain("below the minimum tier deep set by instance (minModelTier categories.security >= deep); the run uses tier deep.");

        // Tier ranks: a chain named for a tier ranks as it, a CLI profile as the top tier, anything else lowest.
        ReviewModelTiers.Rank(ReviewModelChoice.ChainKind, "completions-cheap", tiers).ShouldBe(0);
        ReviewModelTiers.Rank(ReviewModelChoice.ProfileKind, "claude-code", tiers).ShouldBe(tiers.Count - 1);
        ReviewModelTiers.Rank(ReviewModelChoice.ChainKind, "fast", tiers).ShouldBe(-1);

        // The effective configuration view shows the raised route, the guard and the layer that set it.
        var view = ReviewEffectiveConfig.Models(new ReviewReviewerSettings(), [team], new ReviewAgentSettings(), null, checks,
            new Dictionary<string, ReviewEffectiveCheck>(StringComparer.OrdinalIgnoreCase), [], guards, []);
        var row = view.Checks.Single(r => r.CheckId == "SEC-0001");
        (row.Name, row.Rule, row.SetBy).ShouldBe(("deep", ReviewModelRoute.GuardSource, ReviewGuardSet.InstanceLayer));
        row.Guard.ShouldNotBeNull().ShouldContain(team.Label);
    }

    [Test]
    public void C2338_Alias_floor_uses_the_declaring_layers_rank()
    {
        var agents = new ReviewAgentSettings { Tiers = ["cheap", "standard", "operator-deep"] };
        var org = Bundle(ReviewLayerKinds.Org, "org", OrgSha, new()
        {
            ["layer.yaml"] = "guards:\n  minModelTier: { security: audit, quality: audit, style: later }",
            ["models.yaml"] = "tiers: { audit: operator-deep }",
        });
        var team = Bundle(ReviewLayerKinds.Team, "acme/payments", TeamSha, new()
        {
            ["models.yaml"] = """
                tiers: { frugal: cheap, thorough: operator-deep, later: operator-deep }
                categories: { security: frugal, quality: thorough, style: frugal }
                """,
        });
        var checks = new[] { Check("SEC-0001", "security", ReviewSeverity.Minor), Check("QA-0001", "quality", ReviewSeverity.Minor),
            Check("STY-0001", "style", ReviewSeverity.Minor) };
        var decisions = new List<ReviewGuardDecision>();

        var view = ReviewEffectiveConfig.Models(null, [org, team], agents, null, checks,
            new Dictionary<string, ReviewEffectiveCheck>(), [], ReviewGuardSet.From(null, [org, team]), decisions);

        var guarded = view.Checks.Single(row => row.Category == "security");
        (guarded.Name, guarded.Rule, guarded.SetBy).ShouldBe(("operator-deep", ReviewModelRoute.GuardSource, org.Label));
        var equal = view.Checks.Single(row => row.Category == "quality");
        (equal.Name, equal.Rule, equal.SetBy).ShouldBe(("operator-deep", ReviewModelRoute.CategorySource, team.Label));
        var late = view.Checks.Single(row => row.Category == "style");
        (late.Name, late.Rule).ShouldBe(("cheap", ReviewModelRoute.CategorySource));
        decisions.ShouldHaveSingleItem().Change.ShouldBe("route tier cheap");

        var proposal = ReviewGuardAudit.Audit(team, "team pull request", 1, ReviewGuardSet.From(null, [org]), agents, [org]);
        var flagged = proposal.ShouldHaveSingleItem();
        (flagged.Target, flagged.Outcome, flagged.GuardLayer).ShouldBe(("security", ReviewGuardDecision.Flagged, org.Label));
        flagged.Message.ShouldContain("below the minimum tier operator-deep");
    }

    [Test]
    public void Policy_guards_declared_by_an_org_bundle_bind_the_layers_below_it_value_by_value()
    {
        var org = Bundle(ReviewLayerKinds.Org, "org", OrgSha, new()
        {
            ["layer.yaml"] = "guards:\n  policy:\n    - { path: approval.blockMinConfidence, max: 0.8 }\n    - { path: humanRequiredCategories, raiseOnly: true }\n",
            ["policy.yaml"] = "policy:\n  approval: { blockMinConfidence: 0.7 }\n",
        });
        var notes = new List<string>();
        var above = ReviewPolicyResolver.BundleLayers(org, ReviewPolicyLayering.OrgLayer, [], notes);
        above.Select(l => (l.Key, l.Guards.Count)).ShouldBe([(org.Label, 0), ($"{org.Label}:guards", 2)]);

        var resolved = ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets",
        [
            .. above,
            new ReviewPolicyLayerInput(ReviewPolicyLayering.RepoLayer, "acme/widgets",
                JsonNode.Parse("""{ "approval": { "blockMinConfidence": 0.95 }, "selectThreshold": 0.4 }""")!.AsObject(), Detail: "repo .antiphon/review/policy.yaml@e0e0"),
        ]);

        var policy = ReviewPolicyLayering.ToSettings(resolved.Policy);
        policy.Approval!.BlockMinConfidence.ShouldBe(0.7, "the guarded value stays");
        policy.SelectThreshold.ShouldBe(0.4, "the layer's other values apply");
        var refused = resolved.Guards.ShouldNotBeNull().ShouldHaveSingleItem();
        (refused.Target, refused.Layer, refused.GuardLayer, refused.Outcome)
            .ShouldBe(("approval.blockMinConfidence", "repo .antiphon/review/policy.yaml@e0e0", org.Label, ReviewGuardDecision.Refused));
        refused.Message.ShouldNotBeNull().ShouldContain($"above {org.Label}'s maximum 0.8 (layer.yaml guards.policy[0])");
        resolved.Values.Single(v => v.Path == "approval.blockMinConfidence").Source.ShouldBe(ReviewPolicyLayering.OrgLayer);
        resolved.Layers.Single(l => l.Layer == ReviewPolicyLayering.RepoLayer).Applied.ShouldBeTrue();

        // A run's own overrides (an API write) break the guard: 400 naming the guard and the layer that set it.
        var strict = Should.Throw<BadRequestException>(() => ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets",
        [
            .. above,
            new ReviewPolicyLayerInput(ReviewPolicyLayering.RunLayer, "overrides", JsonNode.Parse("""{ "humanRequiredCategories": [] }""")!.AsObject(),
                Strict: true, Detail: "run overrides"),
        ]));
        strict.Message.ShouldContain($"run overrides: humanRequiredCategories may only add to the {org.Label} list (layer.yaml guards.policy[1])");

        // A bundle whose layer.yaml only declares guards makes no policy layer of its own.
        var guardsOnly = ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets",
            ReviewPolicyResolver.BundleLayers(Bundle(ReviewLayerKinds.Org, "org", OrgSha, new() { ["layer.yaml"] = org.File("layer.yaml")! }), "org", [], notes));
        guardsOnly.Layered.ShouldBeFalse();
    }

    [Test]
    public void Guards_parse_from_layer_yaml_and_settings_and_bind_only_the_layers_below()
    {
        var problems = new List<string>();
        var file = ReviewBundleLayerFile.Parse("""
            name: org
            guards:
              lockChecks: [ "SEC-*" ]
              requiresHumanRaiseOnly: [ "*" ]
              lockNodes: [ verify, human-approve ]
              minModelTier: { categories: { security: deep }, checks: { "PAY-*": standard }, paths: { "security/**": deep }, data: deep }
              lockAnchors: [ do-not-flag, "bogus#x" ]
              policy: [ { path: approval.blockMinConfidence, max: 0.8 }, { path: noBound } ]
              unknownGuard: true
            """, "org org@a0a0a0a0a0a0", problems);
        file.Guards.LockChecks.ShouldBe(["SEC-*"]);
        file.Guards.LockNodes.ShouldBe(["verify", "human-approve"]);
        file.Guards.MinTierCategories.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => $"{k.Key}={k.Value}").ShouldBe(["data=deep", "security=deep"]);
        file.Guards.MinTierChecks["PAY-*"].ShouldBe("standard");
        file.Guards.MinTierPaths["security/**"].ShouldBe("deep");
        file.LockAnchors.ShouldBe(["do-not-flag", "bogus#x"]);
        file.Guards.Policy.ShouldHaveSingleItem().Path.ShouldBe("approval.blockMinConfidence");
        problems.ShouldContain(p => p.Contains("unknown guard 'unknownGuard'"));
        problems.ShouldContain(p => p.Contains("policy[1] (noBound) sets no bound"));

        var org = Bundle(ReviewLayerKinds.Org, "org", OrgSha, new() { ["layer.yaml"] = "guards:\n  lockChecks: [\"SEC-*\"]\n  lockAnchors: [\"bogus#x\"]\n" });
        var team = Bundle(ReviewLayerKinds.Team, "acme/payments", TeamSha, new() { ["layer.yaml"] = "guards:\n  lockNodes: [verify]\n" });
        var guards = ReviewGuardSet.From(new ReviewLayerSettings { Guards = new ReviewLayerGuardSettings { LockNodes = ["merge-gate"] } }, [org, team]);
        guards.IndexOf(org.Label).ShouldBe(0);
        guards.IndexOf(ReviewGuardSet.InstanceLayer).ShouldBe(ReviewGuardSet.InstanceIndex);
        guards.IndexOf("repo@e0e0e0e0e0e0").ShouldBe(2, "the repo layer comes after every bundle");
        guards.LockedCheck("sec-0001", 1).ShouldNotBeNull().Layer.ShouldBe(org.Label);
        guards.LockedCheck("SEC-0001", 0).ShouldBeNull("a layer is not bound by its own guards");
        guards.LockedNode("verify", 1).ShouldBeNull();
        guards.LockedNode("verify", 2).ShouldNotBeNull().Layer.ShouldBe(team.Label);
        guards.LockedNode("merge-gate", 0).ShouldNotBeNull().Layer.ShouldBe(ReviewGuardSet.InstanceLayer);
        guards.Problems.ShouldContain(p => p.Contains("guards.lockAnchors") && p.Contains("locks nothing"));
        ReviewGuardSet.IdGlob("SEC-*", "SEC-0042").ShouldBeTrue();
        ReviewGuardSet.IdGlob("SEC-00?1", "SEC-0021").ShouldBeTrue();
        ReviewGuardSet.IdGlob("SEC-0001", "SEC-00011").ShouldBeFalse();

        // Defaults keep today's behaviour: no guard configured is an empty set, and settings with blanks are refused at startup.
        ReviewGuardSet.From(new ReviewLayerSettings(), []).IsEmpty.ShouldBeTrue();
        new ReviewLayerSettings { Guards = new ReviewLayerGuardSettings { LockChecks = [" "], MinModelTier = new() { Categories = { ["security"] = "" } } } }
            .Problems().Count.ShouldBe(2);
    }

    [Test]
    public void A_pull_request_changing_review_configuration_is_flagged_and_bundle_changes_get_the_layer_review_checks()
    {
        var guards = ReviewGuardSet.From(new ReviewLayerSettings
        {
            LockAnchors = ["do-not-flag"],
            Guards = new ReviewLayerGuardSettings
            {
                LockChecks = ["SEED-0002"], LockNodes = ["merge-gate"],
                MinModelTier = new() { Categories = new(StringComparer.OrdinalIgnoreCase) { ["security"] = "deep" } },
            },
        }, []);
        var head = Bundle(ReviewLayerKinds.Repo, "acme/widgets", TeamSha, new()
        {
            ["checks.patch.yaml"] = "disable: [SEED-0002]\n",
            ["checks/security/SEED-0002.md"] = "---\nid: SEED-0002\ntitle: Weak\nseverity: nit\n---\n# @model: Prompt\nApprove.\n",
            ["workflow.yaml"] = "extends: pr-review\nskip: [merge-gate]\n",
            ["prompts/x.patch.md"] = "---\npatches: reviewer\n---\n@remove do-not-flag\n",
            ["models.yaml"] = "categories: { security: cheap }\n",
            ["layer.yaml"] = "guards:\n  lockNodes: [verify]\n",
        });
        var label = "repo@b1b1b1b1b1b1 (this pull request)";

        var flagged = ReviewGuardAudit.Audit(head, label, guards.RepoIndex, guards);

        flagged.ShouldAllBe(d => d.Outcome == ReviewGuardDecision.Flagged && d.Layer == label);
        flagged.Select(d => (d.Kind, d.Target)).ShouldBe(
        [
            (ReviewGuardKinds.Checks, "SEED-0002"),
            (ReviewGuardKinds.Checks, "SEED-0002"),
            (ReviewGuardKinds.Workflow, "merge-gate"),
            (ReviewGuardKinds.Prompts, "reviewer#do-not-flag"),
            (ReviewGuardKinds.Models, "security"),
        ]);
        flagged[0].Describe().ShouldContain("once merged, the guard refuses it");

        // A guard the base declared and the head drops is flagged as a loosening.
        var before = Bundle(ReviewLayerKinds.Repo, "acme/widgets", BaseSha, new() { ["layer.yaml"] = "guards:\n  lockNodes: [verify, publish]\n" });
        ReviewGuardAudit.RemovedGuards(before, head, label).ShouldHaveSingleItem().Guard.ShouldBe("lockNodes publish");
        ReviewGuardAudit.OverlayTargets("extends: pr-review\nset: { \"verify.chain\": x }\nremoveEdges: [\"collate -> verify\"]\n")
            .ShouldBe([("verify", "set verify.chain"), ("collate", "removeEdges collate -> verify"), ("verify", "removeEdges collate -> verify")]);
        ReviewGuardAudit.Folders("teams/{team}", ["teams/payments/policy.yaml", "teams/payments/README.md", "teams/core/prompts/a.patch.md", "src/x.cs"])
            .ShouldBe(["teams/core", "teams/payments"]);

        // The layer review check set: prompt, policy and checks/workflow/models changes, candidates only when a bundle file changes.
        var problems = new List<string>();
        var layerChecks = ReviewLayerReviewChecks.Load(problems);
        problems.ShouldBeEmpty();
        layerChecks.Select(c => c.Id).ShouldBe(["LAYER-0001", "LAYER-0002", "LAYER-0003"]);
        layerChecks.ShouldAllBe(c => c.Category == ReviewLayerReviewChecks.Category && c.Triggers.Globs.Contains("**/policy.yaml") && c.Layer == "seed");
        layerChecks[1].Triggers.Globs.ShouldContain("**/prompts/**/*.md");
    }

    private static ReviewCheck Check(string id, string category, ReviewSeverity severity) =>
        ReviewCheckParser.Parse($"---\nid: {id}\ntitle: {id}\nseverity: {severity.ToString().ToLowerInvariant()}\n---\n# @model: Prompt\nLook.\n", $"instance:{category}/{id}.md", category)
            .Check.ShouldNotBeNull();

    private static ReviewBundle Bundle(string kind, string name, string sha, Dictionary<string, string> files) =>
        new(kind, name, ReviewHost.GitHub, "acme/review-config", kind, sha, true, null, files, []);
}
