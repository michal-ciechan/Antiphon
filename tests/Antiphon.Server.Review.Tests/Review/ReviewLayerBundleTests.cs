using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #174: layered configuration bundles: the layer stack resolved from org, team and repo bundles (with eval candidates),
/// every kind resolved through it (checks with patches, policy, prompts, models, the workflow overlay stack with set, skip, replace
/// and sub-path insert), and the agent re-merge of a layer whose upstream moved.
/// </summary>
[Category("Unit")]
public class ReviewLayerBundleTests
{
    private const string OrgTip = "a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0";
    private const string TeamPin = "b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1";
    private const string Candidate = "c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2";
    private const string BaseSha = "d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3";
    private const string OrgPin = "e4e4e4e4e4e4e4e4e4e4e4e4e4e4e4e4e4e4e4e4";

    private static readonly WorkflowDefinition Default = ReviewWorkflowYaml.LoadDefault();

    private const string CheckFile = """
        ---
        id: PAY-0001
        title: Money is never a float
        severity: major
        ---
        # @model: Selector
        Does the change handle money amounts?
        # @model: Prompt
        Flag float or double money amounts.
        """;

    private const string RegexCheckFile = """
        ---
        id: no-cr
        title: No CR on added lines
        severity: minor
        status: active
        kind: regex
        pattern: '\r$'
        ---
        # @humans: Why this check exists
        A file CR stays.
        """;

    [Test]
    public void The_workflow_overlay_stack_applies_set_skip_replace_and_a_sub_path_insert_in_layer_order_and_stops_at_a_conflict()
    {
        var stack = ReviewWorkflowOverlay.ApplyStack(Default,
        [
            ("org org@a0a0", """
                extends: pr-review
                set:
                  "verify.onFailure": stop
                  "categorise.description": "Categorise, as the org tunes it."
                skip: [conventions]
                """),
            ("team acme/payments@b1b1", """
                extends: pr-review
                replace:
                  publish: { kind: code, run: Publish, description: "Publish, team version." }
                insert:
                  - nodes: [lint-money, lint-units]
                    between: "packs -> review"
                    section: intake
                    definitions:
                      lint-money: { kind: code, run: RecordBaseDrift }
                      lint-units: { kind: code, run: RecordBaseDrift }
                """),
            ("repo@d3d3", "extends: pr-review\nskip: [simple-change]\n"),
        ], graph => ReviewWorkflowValidator.Validate(graph).Diagnostics.Where(d => d.Severity == WorkflowDiagnosticSeverity.Error)
            .Select(d => d.Message).ToList());

        stack.StoppedAt.ShouldBe("repo@d3d3", "simple-change has two outgoing edges, so it cannot be skipped");
        stack.Layers[2].Result.Conflicts.ShouldHaveSingleItem().ShouldContain("only a node with one successor can be skipped");
        stack.Notes[0].ShouldContain("applied");
        stack.Notes[2].ShouldContain("was left out");

        var graph = stack.Effective;
        var verify = graph.Node("verify").ShouldNotBeNull();
        verify.StringParam("onFailure").ShouldBe("stop");
        verify.StringParam(ReviewWorkflowOverlay.LayerParam).ShouldBe("org org@a0a0");
        graph.Node("categorise")!.Description.ShouldBe("Categorise, as the org tunes it.");
        graph.Node("conventions").ShouldBeNull();
        graph.Edges.ShouldContain(e => e.From == "thread-verdicts" && e.To == "regex-checks");
        graph.Sections.SelectMany(s => s.NodeIds).ShouldNotContain("conventions");

        var publish = graph.Node("publish").ShouldNotBeNull();
        publish.Description.ShouldBe("Publish, team version.");
        publish.StringParam(ReviewWorkflowOverlay.OriginParam).ShouldBe("replaced");
        publish.StringParam(ReviewWorkflowOverlay.LayerParam).ShouldBe("team acme/payments@b1b1");
        graph.Edges.ShouldContain(e => e.From == "packs" && e.To == "lint-money");
        graph.Edges.ShouldContain(e => e.From == "lint-money" && e.To == "lint-units");
        graph.Edges.ShouldContain(e => e.From == "lint-units" && e.To == "review");
        graph.Edges.ShouldNotContain(e => e.From == "packs" && e.To == "review");
        var intake = graph.Sections.Single(s => s.Id == "intake").NodeIds.ToList();
        intake.IndexOf("lint-money").ShouldBe(intake.IndexOf("packs") + 1);
        intake.IndexOf("lint-units").ShouldBe(intake.IndexOf("packs") + 2);
        var validation = ReviewWorkflowValidator.Validate(graph);
        validation.Valid.ShouldBeTrue(string.Join("; ", validation.Diagnostics.Select(d => d.Message)));

        // The #81 instance overlay alone (no layer) is unchanged: no layer param, unknown keys still ignored.
        var single = ReviewWorkflowOverlay.Apply(Default, "extends: pr-review\noverride:\n  publish: { description: x }\nunknownOp: 1\n");
        single.Applied.ShouldBeTrue();
        single.Effective!.Node("publish")!.Params.ContainsKey(ReviewWorkflowOverlay.LayerParam).ShouldBeFalse();
    }

    [Test]
    public async Task Bundle_checks_and_patches_layer_between_the_instance_and_the_repo_and_no_bundle_changes_nothing()
    {
        var catalogue = new ReviewCheckCatalogue(Options.Create(new ReviewSettings()), NullLogger<ReviewCheckCatalogue>.Instance);
        var host = new ScriptedCodeHost();
        var binding = new CodeHostBinding(host, new CodeHostTarget("github", ReviewHost.GitHub, "acme/widgets", 7));

        var plain = await catalogue.LoadAsync(binding, BaseSha, CancellationToken.None);
        var empty = await catalogue.LoadAsync(binding, BaseSha, CancellationToken.None, bundles: []);
        empty.Sources.ShouldBe(plain.Sources);
        empty.Checks.Select(c => (c.Id, c.Severity, c.Status)).ShouldBe(plain.Checks.Select(c => (c.Id, c.Severity, c.Status)));

        var org = Bundle(ReviewLayerKinds.Org, "org", OrgTip, new()
        {
            ["checks/payments/PAY-0001.md"] = CheckFile,
            ["checks.patch.yaml"] = "change:\n  SEED-0001: { severity: minor }\n",
        });
        var team = Bundle(ReviewLayerKinds.Team, "acme/payments", TeamPin, new()
        {
            ["checks.patch.yaml"] = "disable: [SEED-0002, NOPE-0001]\nchange:\n  PAY-0001: { requiresHuman: true, triggers: { globs: [\"src/**\"] } }\n",
        });
        var repo = Bundle(ReviewLayerKinds.Repo, "acme/widgets", BaseSha, new()
        {
            ["checks.patch.yaml"] = "change:\n  SEED-0004: { model: deep }\n",
        });

        var set = await catalogue.LoadAsync(binding, BaseSha, CancellationToken.None, bundles: [org, team, repo]);

        var byId = set.Checks.ToDictionary(c => c.Id);
        byId["SEED-0001"].Severity.ShouldBe(ReviewSeverity.Minor);
        byId["SEED-0001"].PatchedBy.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe($"changed by org org@{OrgTip[..12]}");
        byId["SEED-0002"].Status.ShouldBe(ReviewChecksPatch.DisabledStatus);
        byId["SEED-0002"].IsActive.ShouldBeFalse();
        var pay = byId["PAY-0001"];
        pay.Layer.ShouldBe($"org org@{OrgTip[..12]}");
        pay.Category.ShouldBe("payments");
        pay.RequiresHuman.ShouldBeTrue();
        pay.Triggers.Globs.ShouldBe(["src/**"]);
        ReviewModelRouting.FolderOf(pay).ShouldBe("payments");
        byId["SEED-0004"].Model.ShouldBe(ReviewModelChoice.Tier("deep"));
        set.Problems.ShouldContain(p => p.Contains("NOPE-0001") && p.Contains("no lower layer defines"));
        set.Sources.ShouldContain($"1 from org org@{OrgTip[..12]}");
        set.Sources.ShouldContain("4 patched by layers (1 disabled)");
    }

    [Test]
    public async Task A_disable_stays_when_the_same_layer_appends_the_prompt()
    {
        var org = Bundle(ReviewLayerKinds.Org, "org", OrgTip, new()
        {
            ["checks/general/no-cr.md"] = RegexCheckFile,
            ["checks.patch.yaml"] = "disable: [no-cr]\n",
            ["prompts/no-cr.patch.md"] = "---\npatches: check:no-cr\n---\n@append why-this-check-exists\nStill a file CR.\n",
        });

        var patched = (await LoadBundles(org)).Checks.Single(c => c.Id == "no-cr");

        patched.HumansWhy.ShouldContain("Still a file CR.");
        patched.Status.ShouldBe(ReviewChecksPatch.DisabledStatus);
        patched.IsActive.ShouldBeFalse();
        patched.PatchedBy.ShouldNotBeNull().ShouldContain($"disabled by {org.Label}");
        patched.PatchedBy.ShouldContain($"prompt patched by {org.Label} (append why-this-check-exists)");
        patched.Kind.ShouldBe(ReviewCheck.RegexKind);
        patched.Pattern.ShouldBe("\\r$");
        patched.CompiledPattern.ShouldNotBeNull().IsMatch("x\r").ShouldBeTrue();
    }

    [Test]
    public async Task A_severity_change_stays_when_the_same_layer_appends_the_prompt()
    {
        var org = Bundle(ReviewLayerKinds.Org, "org", OrgTip, new()
        {
            ["checks.patch.yaml"] = "change:\n  SEED-0001: { severity: minor }\n",
            ["prompts/seed.patch.md"] = "---\npatches: check:SEED-0001\n---\n@append prompt\nTeam money note.\n",
        });

        var seed = (await LoadBundles(org)).Checks.Single(c => c.Id == "SEED-0001");

        seed.Section(ReviewCheck.ModelAudience, "Prompt")!.Body.ShouldContain("Team money note.");
        seed.Severity.ShouldBe(ReviewSeverity.Minor);
        seed.PatchedBy.ShouldNotBeNull().ShouldContain($"changed by {org.Label}");
        seed.PatchedBy.ShouldContain($"prompt patched by {org.Label} (append prompt)");
    }

    [Test]
    public async Task A_lower_layer_field_patch_stays_under_a_higher_layer_prompt_patch()
    {
        var org = Bundle(ReviewLayerKinds.Org, "org", OrgTip, new()
        {
            ["checks.patch.yaml"] = "change:\n  SEED-0004: { severity: nit }\n",
        });
        var team = Bundle(ReviewLayerKinds.Team, "acme/payments", TeamPin, new()
        {
            ["prompts/seed.patch.md"] = "---\npatches: check:SEED-0004\n---\n@append prompt\nHigher layer note.\n",
        });

        var seed = (await LoadBundles(org, team)).Checks.Single(c => c.Id == "SEED-0004");

        seed.Section(ReviewCheck.ModelAudience, "Prompt")!.Body.ShouldContain("Higher layer note.");
        seed.Severity.ShouldBe(ReviewSeverity.Nit);
        seed.PatchedBy.ShouldNotBeNull().ShouldContain($"changed by {org.Label}");
        seed.PatchedBy.ShouldContain($"prompt patched by {team.Label} (append prompt)");
    }

    [Test]
    public async Task The_resolver_reads_the_org_and_the_repos_layer_team_bundles_at_their_commits_stamps_them_and_takes_an_eval_candidate()
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        host.RefComparisons[("acme/review-config", "main", "main")] = new CodeHostComparison("main", OrgTip, OrgTip, 0, 0, []);
        host.RefComparisons[("acme/review-config", "candidate", "candidate")] = new CodeHostComparison("candidate", Candidate, Candidate, 0, 0, []);
        host.FileContents[(OrgTip, "company/layer.yaml")] = "name: company\n";
        host.FileContents[(OrgTip, "company/prompts/reviewer.md")] = "Org rule: name the money type.";
        host.FileContents[(OrgTip, "company/facets/csharp/layer.yaml")] = "name: csharp\nselectors: { languages: [csharp] }\n";
        host.FileContents[(OrgTip, "company/README.md")] = "not part of the layout";
        host.FileContents[(TeamPin, "teams/payments/checks/payments/PAY-0001.md")] = CheckFile;
        host.FileContents[(TeamPin, "teams/payments/workflow.yaml")] = "extends: pr-review\nskip: [conventions]\n";
        host.FileContents[(TeamPin, "teams/other/checks/OTHER-0001.md")] = CheckFile;
        host.FileContents[(Candidate, "teams/payments/prompts/reviewer.md")] = "Candidate team rule.";
        host.FileContents[(BaseSha, ".antiphon/review/models.yaml")] = "categories: { security: { tier: deep } }\n";
        var settings = new ReviewSettings
        {
            Layers = new ReviewLayerSettings
            {
                Org = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "company", Ref = "main" },
                Teams = new(StringComparer.OrdinalIgnoreCase)
                {
                    [ReviewLayerSettings.DefaultTeam] = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "teams/{team}", Sha = TeamPin },
                },
            },
        };
        using var services = Services(host);
        await using var scope = services.CreateAsyncScope();
        var resolver = new ReviewLayerResolver(Options.Create(settings), scope.ServiceProvider.GetRequiredService<CodeHostRouter>(),
            facetSelector: new NoReviewFacetSelector());
        var context = new ReviewLayerResolver.Context(ReviewHost.GitHub, "acme/widgets", null, 7, null, null, BaseSha, ["src/Pay.cs"], Team: "acme/payments");

        var layers = await resolver.ResolveAsync(context, CancellationToken.None);

        layers.Bundles.Select(b => b.Kind).ShouldBe([ReviewLayerKinds.Org, ReviewLayerKinds.Team, ReviewLayerKinds.Repo]);
        var stamp = layers.Stamp.ShouldNotBeNull();
        stamp.Team.ShouldBe("acme/payments");
        stamp.Facets.ShouldBeEmpty("the no-op selector picks none on its own (GitHub #175's selection is the default elsewhere)");
        var orgEntry = stamp.Bundles[0];
        (orgEntry.Repo, orgEntry.Path, orgEntry.Sha, orgEntry.Pinned, orgEntry.Ref).ShouldBe(("acme/review-config", "company", OrgTip, false, "main"));
        orgEntry.Files.ShouldBe(2, "README.md is not part of the bundle layout and facets/ is named, not read");
        layers.Bundles[0].FacetNames.ShouldBe(["csharp"]);
        var teamEntry = stamp.Bundles[1];
        (teamEntry.Path, teamEntry.Sha, teamEntry.Pinned).ShouldBe(("teams/payments", TeamPin, true));
        teamEntry.Selected.ShouldBe("team acme/payments");
        layers.Bundles[1].CheckFiles.Select(c => c.Relative).ShouldBe(["payments/PAY-0001.md"]);
        layers.WorkflowOverlays.ShouldHaveSingleItem().Layer.ShouldBe($"team acme/payments@{TeamPin[..12]}");
        stamp.Bundles[2].Sha.ShouldBe(BaseSha);
        layers.Bundles[2].File(ReviewBundleLayout.ModelsFile).ShouldNotBeNull();
        stamp.Hash.Length.ShouldBe(64);

        // The stamp round-trips, and the run reads the same bundles again at the stamped commits.
        var read = ReviewConfigBundleStamp.Read(stamp.ToJson()).ShouldNotBeNull();
        read.Bundles.Select(b => (b.Kind, b.Sha, b.Hash)).ShouldBe(stamp.Bundles.Select(b => (b.Kind, b.Sha, b.Hash)));
        var problems = new List<string>();
        var again = await resolver.LoadAsync(read, scope.ServiceProvider.GetRequiredService<CodeHostRouter>()
            .Resolve(ReviewHost.GitHub, "acme/widgets", 7, null, null), BaseSha, problems, CancellationToken.None);
        problems.ShouldBeEmpty();
        again.Select(b => b.Hash).ShouldBe(layers.Bundles.Select(b => b.Hash));

        // GitHub #174 point 8: an eval variant's team candidate is read from its ref and marked as a candidate.
        var withCandidate = await resolver.ResolveAsync(context with
        {
            Overrides = [new ReviewBundleOverride { Layer = "team", Ref = "candidate" }],
        }, CancellationToken.None);
        var candidate = withCandidate.Bundles.Single(b => b.Kind == ReviewLayerKinds.Team);
        (candidate.Sha, candidate.Pinned, candidate.Candidate).ShouldBe((Candidate, false, true));
        candidate.File(ReviewBundleLayout.ReviewerPrompt).ShouldBe("Candidate team rule.");
        withCandidate.Stamp!.Bundles[1].Candidate.ShouldBe(true);
        withCandidate.Bundles[0].Sha.ShouldBe(OrgTip, "the other layers stay as configured");

        // Nothing configured: nothing is read and nothing is stamped.
        host.SourceReads.Clear();
        var none = await new ReviewLayerResolver(Options.Create(new ReviewSettings()), scope.ServiceProvider.GetRequiredService<CodeHostRouter>())
            .ResolveAsync(context, CancellationToken.None);
        none.ShouldBe(ReviewResolvedLayers.None);
        host.SourceReads.ShouldBeEmpty();
    }

    [Test]
    public async Task Bundle_policy_prompts_and_models_layer_in_order_over_the_instance()
    {
        var org = Bundle(ReviewLayerKinds.Org, "org", OrgTip, new()
        {
            ["policy.yaml"] = "policy:\n  selectThreshold: 0.4\n",
            ["prompts/reviewer.md"] = "Org rule.",
            ["models.yaml"] = "categories:\n  security: { tier: deep }\n",
        });
        var team = Bundle(ReviewLayerKinds.Team, "acme/payments", TeamPin, new()
        {
            ["policy.yaml"] = "policy:\n  selectThreshold: 0.6\npolicyPaths:\n  - { match: [\"docs/**\"], policy: { selectThreshold: 0.9 } }\n",
            ["prompts/reviewer.md"] = "Team rule.",
            ["models.yaml"] = "paths:\n  \"style/**\": cheap\n",
        });
        var broken = Bundle(ReviewLayerKinds.Facet, "csharp", Candidate, new() { ["models.yaml"] = "categories:\n  security: { tier: enormous }\n" });

        using var services = Services(new ScriptedCodeHost());
        await using var scope = services.CreateAsyncScope();
        var resolver = new ReviewPolicyResolver(Options.Create(new ReviewPolicySettings()), scope.ServiceProvider.GetRequiredService<CodeHostRouter>());
        var policy = await resolver.ResolveAsync(new ReviewPolicyResolver.Context(ReviewHost.GitHub, "acme/widgets", ChangedPaths: ["src/Pay.cs"],
            RepoFileContent: "", Bundles: [org, team, broken]), CancellationToken.None);
        policy.Policy["selectThreshold"]!.GetValue<double>().ShouldBe(0.6);
        policy.Values.Single(v => v.Path == "selectThreshold").Source.ShouldBe(ReviewPolicyLayering.TeamLayer);
        policy.Layers.Where(l => l.Applied).Skip(2).Select(l => l.Key).ShouldBe([$"org org@{OrgTip[..12]}", $"team acme/payments@{TeamPin[..12]}"],
            "the policyPaths entry matches no changed file");
        policy.Layered.ShouldBeTrue();

        var instructions = await ReviewReviewerInstructions.LoadAsync(null, new ScriptedCodeHost(), new CodeHostTarget("github", ReviewHost.GitHub, "acme/widgets"),
            "", CancellationToken.None, trustContext: "Trust.",
            bundleLayers: [(ReviewReviewerInstructions.BundlePrefix + org.Label, "Org rule."), (ReviewReviewerInstructions.BundlePrefix + team.Label, "Team rule.")]);
        instructions.Layers.ShouldBe([ReviewReviewerInstructions.TrustContextLayer, "layer " + org.Label, "layer " + team.Label]);
        instructions.Section.IndexOf("Org rule.", StringComparison.Ordinal).ShouldBeLessThan(instructions.Section.IndexOf("Team rule.", StringComparison.Ordinal));
        instructions.Section.ShouldContain($"## Layer team acme/payments@{TeamPin[..12]}");

        var instance = new ReviewReviewerSettings { Categories = new(StringComparer.OrdinalIgnoreCase) { ["security"] = new() { Tier = "standard" } } };
        var models = ReviewBundleModels.Resolve(instance, [org, team, broken], new ReviewAgentSettings());
        var routes = models.Settings.ShouldNotBeNull();
        routes.Categories["security"].Tier.ShouldBe("deep");
        routes.Paths["style/**"].Tier.ShouldBe("cheap");
        models.Problems.ShouldHaveSingleItem().ShouldContain("enormous");
        instance.Categories["security"].Tier.ShouldBe("standard", "the instance settings are never changed");
    }

    [Test]
    public async Task A_moved_layer_upstream_is_re_merged_and_approved_without_a_person_only_with_no_conflict_and_enough_confidence()
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        host.FileContents[(TeamPin, "layer.yaml")] = "name: payments\nparent: org\n";
        host.FileContents[(TeamPin, "sources.lock")] = "parents:\n  org: { repo: acme/review-config, path: company, ref: main, sha: " + OrgPin + " }\n";
        host.FileContents[(TeamPin, "checks.patch.yaml")] = "change:\n  ORG-0001: { severity: minor }\n";
        host.FileContents[(OrgPin, "company/checks/ORG-0001.md")] = "old org check";
        host.FileContents[(OrgTip, "company/checks/ORG-0001.md")] = "new org check";
        host.RefComparisons[("acme/review-config", OrgPin, "main")] = new CodeHostComparison(OrgPin, OrgTip, OrgPin, 2, 0,
            [new("company/checks/ORG-0001.md", CodeHostFileStatus.Modified, 1, 1)]);
        host.RefComparisons[("acme/review-config", OrgTip, "main")] = new CodeHostComparison(OrgTip, OrgTip, OrgTip, 0, 0, []);
        host.RangeDiffs[("acme/review-config", OrgPin, OrgTip)] =
            "diff --git a/company/checks/ORG-0001.md b/company/checks/ORG-0001.md\n--- a/company/checks/ORG-0001.md\n+++ b/company/checks/ORG-0001.md\n@@ -1 +1 @@\n-old org check\n+new org check\n";
        var settings = new ReviewSettings
        {
            Layers = new ReviewLayerSettings
            {
                Teams = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["acme/payments"] = new ReviewBundleSourceSettings { Repo = "acme/payments-review", Path = ".", Sha = TeamPin },
                },
            },
        };
        const string name = "layer-team-acme-payments-from-org";

        // Confident and clean: approved without a person, recorded with the proposal, and the upstream reads as current.
        var agent = new FakeMergeAgent(new ReviewLayerMergeProposal(new Dictionary<string, string> { ["checks.patch.yaml"] = "change:\n  ORG-0001: { severity: nit }\n" },
            0.93, [], "Upstream reworded ORG-0001; the patch still applies."));
        var pins = new MemoryPinStore();
        using (var services = Services(host, agent, pins))
        {
            var watcher = new ReviewSourceWatcher(services.GetRequiredService<IServiceScopeFactory>(), Options.Create(settings), TimeProvider.System,
                NullLogger<ReviewSourceWatcher>.Instance);
            var status = (await watcher.CheckAsync(CancellationToken.None)).ShouldHaveSingleItem();
            (status.Name, status.State, status.Mode, status.PinnedSha, status.UpstreamSha).ShouldBe((name, "moved", ReviewLayerWatch.LayerMode, OrgPin, OrgTip));

            (await watcher.ReMergeMovedAsync(CancellationToken.None)).ShouldBe(1);

            var request = agent.Requests.ShouldHaveSingleItem();
            (request.Layer, request.Parent, request.FromSha, request.ToSha, request.Chain)
                .ShouldBe(("team acme/payments", "org", OrgPin, OrgTip, ReviewLayerSettings.DefaultMergeChain));
            request.Base["checks/ORG-0001.md"].ShouldBe("old org check");
            request.Theirs["checks/ORG-0001.md"].ShouldBe("new org check");
            request.Ours.Keys.ShouldContain("checks.patch.yaml");
            var accepted = pins.Events.ShouldHaveSingleItem();
            (accepted.SourceName, accepted.Action, accepted.Actor, accepted.DraftOrigin, accepted.FromSha, accepted.ToSha)
                .ShouldBe((name, ReviewSourcePins.Accepted, ReviewLayerReMerge.Actor, ReviewLayerReMerge.DraftOrigin, OrgPin, OrgTip));
            accepted.Draft.ShouldNotBeNull().ShouldContain("severity: nit");
            accepted.Draft.ShouldContain($"sha: {OrgTip}", Case.Sensitive, "Antiphon writes sources.lock with the new parent pin");
            accepted.FlaggedOutputs.ShouldNotBeNull().ShouldBe(["checks.patch.yaml", "sources.lock"]);
            watcher.Status.ShouldHaveSingleItem().State.ShouldBe("current");
        }

        // A conflict keeps the gate with a person: no decision is recorded and the proposal waits on the moved source.
        var conflicted = new FakeMergeAgent(new ReviewLayerMergeProposal(new Dictionary<string, string>(), 0.97, ["ORG-0001 was split upstream"], "Split."));
        var gatePins = new MemoryPinStore();
        using (var services = Services(host, conflicted, gatePins))
        {
            var watcher = new ReviewSourceWatcher(services.GetRequiredService<IServiceScopeFactory>(), Options.Create(settings), TimeProvider.System,
                NullLogger<ReviewSourceWatcher>.Instance);
            await watcher.CheckAsync(CancellationToken.None);
            var draft = await watcher.ReMergeAsync(name, CancellationToken.None);

            (draft.Method, draft.Gate).ShouldBe((ReviewLayerReMerge.Method, ReviewLayerReMerge.HumanGate));
            draft.Conflicts.ShouldNotBeNull().ShouldContain("ORG-0001 was split upstream");
            draft.Files.ShouldNotBeNull().Keys.ShouldBe(["sources.lock"]);
            gatePins.Events.ShouldBeEmpty();
            var status = watcher.Status.ShouldHaveSingleItem();
            status.State.ShouldBe("moved");
            status.Draft.ShouldNotBeNull().Gate.ShouldBe(ReviewLayerReMerge.HumanGate);
            (await watcher.ReMergeMovedAsync(CancellationToken.None)).ShouldBe(0, "a proposal is made once per upstream commit");
        }

        // The default agent with no merge chain configured proposes nothing and says why.
        var unconfigured = CompletionReviewLayerMergeAgent.Parse("not json");
        unconfigured.Conflicts.ShouldHaveSingleItem().ShouldContain("not the JSON proposal");
        var parsed = CompletionReviewLayerMergeAgent.Parse("Here you go:\n{\"files\": {\"models.yaml\": \"x\"}, \"confidence\": 1.5, \"conflicts\": [], \"summary\": \"ok\"}");
        (parsed.Confidence, parsed.Files["models.yaml"], parsed.Summary).ShouldBe((1.0, "x", "ok"));
    }

    [Test]
    public void An_eval_variant_carries_candidate_bundles_to_its_case_runs_and_bad_candidates_are_named()
    {
        var variant = new ReviewEvalVariantDefinition
        {
            Bundles = [new ReviewBundleOverride { Layer = "team", Name = "payments", Ref = "feature/stricter-money" }, new ReviewBundleOverride()],
        };

        var stored = ReviewEvalVariantDefinition.Read(variant.ToJson());
        var overrides = stored.RunOverrides().ShouldNotBeNull();
        overrides.IsEmpty.ShouldBeFalse();
        var bundle = overrides.Bundles.ShouldNotBeNull().ShouldHaveSingleItem();
        (bundle.Kind, bundle.Name, bundle.Ref, bundle.Problem()).ShouldBe(("team", "payments", "feature/stricter-money", null));
        variant.ToJson().ShouldNotContain("isEmpty");
        ReviewRunOverrides.Read(overrides.ToJson())!.Bundles!.Single().Ref.ShouldBe("feature/stricter-money");

        var source = new ReviewBundleOverride { Layer = "team", Sha = Candidate }.Over(new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "teams/{team}", Ref = "main" })!;
        (source.Repo, source.Path, source.Sha, source.Ref).ShouldBe(("acme/review-config", "teams/{team}", Candidate, null));
        new ReviewBundleOverride { Layer = "repo", Ref = "x" }.Problem().ShouldNotBeNull().ShouldContain("is not one of org, team, facet");
        new ReviewBundleOverride { Layer = "facet", Ref = "x" }.Problem().ShouldNotBeNull().ShouldContain("facet's name");
        new ReviewBundleOverride { Layer = "org" }.Problem().ShouldNotBeNull().ShouldContain("names no repo");
    }

    [Test]
    public async Task C2338_Alias_backs_route_fallback_and_provenance()
    {
        var org = Bundle(ReviewLayerKinds.Org, "org", OrgTip, new()
        {
            ["models.yaml"] = """
                categories:
                  security: audit
                  money: audit
                  style: { chain: scripted-chain }
                chainFallback: audit
                tiers: { audit: deep }
                """,
        });
        var team = Bundle(ReviewLayerKinds.Team, "acme/payments", TeamPin, new()
        {
            ["models.yaml"] = "categories: { money: cheap }",
        });
        var checks = new[] { "security", "money", "style" }.Select(category =>
            ReviewCheckParser.Parse(CheckFile.Replace("PAY-0001", category.ToUpperInvariant() + "-0001", StringComparison.Ordinal),
                $"seed:{category}/check.md", category).Check!).ToArray();
        var agents = new ReviewAgentSettings { Cli = { Models = { ["deep"] = "audit-physical-model" } } };
        var profile = ReviewCliProfiles.Find("claude-code")!;
        var models = ReviewEffectiveConfig.Models(null, [org, team], agents, null, checks,
            new Dictionary<string, ReviewEffectiveCheck>(), []);

        var direct = models.Checks.Single(row => row.Category == "security");
        (direct.Name, direct.Rule).ShouldBe(("deep", ReviewModelRoute.CategorySource), "the alias route must reach its canonical tier");
        agents.CliModelFor(profile, direct.Name).Value.ShouldBe("audit-physical-model");
        agents.TierLadder(direct.Name).ShouldBe(agents.TierLadder("deep"));
        var teamRoute = models.Checks.Single(row => row.Category == "money");
        (teamRoute.Name, teamRoute.SetBy).ShouldBe(("cheap", team.Label));
        models.Rules.ShouldContain(new ReviewEffectiveModelRule("tiers", "audit", "deep", org.Label));
        models.Problems.ShouldBeEmpty();

        var chainRoute = models.Checks.Single(row => row.Category == "style");
        var completions = Options.Create(new ReviewCompletionSettings
        {
            Providers = { ["scripted"] = new ReviewCompletionProvider { Dialect = "scripted", Model = "chain-model" } },
            Chains = { ["scripted-chain"] = [new ReviewDecisionChainEntry { Provider = "scripted" }] },
        });
        var chain = new CompletionChain([new UnusableReviewAnswer()], completions, NullLogger<CompletionChain>.Instance);
        var recipient = new RecordingTierReviewer(agents, profile);
        var runner = new ChainReviewAgentRunner(recipient, chain, agents);
        var request = new ReviewAgentRequest(Guid.NewGuid(), 1, 1, "style", "review pack", "hash", [chainRoute.CheckId],
            "acme/widgets", 7, BaseSha, 1, Tier: "standard", Chain: chainRoute.Name, ChainFallbackTier: chainRoute.Fallback);

        var outcome = await runner.RunTracedAsync(request, CancellationToken.None);

        (recipient.Requests.ShouldHaveSingleItem().Tier, outcome.Trace?.FallbackTier, recipient.Model)
            .ShouldBe(("deep", "deep", "audit-physical-model"));
    }

    private sealed class UnusableReviewAnswer : ICompletionModel
    {
        public bool Serves(string dialect) => dialect == "scripted";

        public Task<CompletionResult> CompleteAsync(CompletionRequest request, CompletionOptions options, CancellationToken ct) =>
            Task.FromResult(new CompletionResult("not a findings document", new DecisionUsage(1, 1), 0m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", options.Model)));
    }

    private sealed class RecordingTierReviewer(ReviewAgentSettings agents, ReviewCliProfile profile) : IReviewAgentRunner
    {
        public List<ReviewAgentRequest> Requests { get; } = [];
        public string? Model { get; private set; }

        public Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            Model = agents.CliModelFor(profile, request.Tier).Value;
            return Task.FromResult(ReviewAgentResult.Completed("reviewed"));
        }
    }

    [Test]
    [Arguments("' ': deep", "keys must start")]
    [Arguments("empty: ' '", "must name a configured tier directly")]
    [Arguments("audit-copy: deep, ' AUDIT-COPY ': deep", "more than once")]
    [Arguments("DEEP: cheap", "collides with a configured tier")]
    [Arguments("indirect: audit", "must name a configured tier directly")]
    [Arguments("first: second, second: first", "must name a configured tier directly")]
    [Arguments("self: self", "must name a configured tier directly")]
    public void C2338_Invalid_alias_never_enters_effective_tiers(string declaration, string problem)
    {
        var org = Bundle(ReviewLayerKinds.Org, "org", OrgTip, new() { ["models.yaml"] = "tiers: { audit: deep }\ncategories: { security: audit }" });
        var team = Bundle(ReviewLayerKinds.Team, "acme/payments", TeamPin, new()
        {
            ["models.yaml"] = $"categories: {{ money: cheap }}\ntiers: {{ another: cheap, {declaration} }}",
        });

        var models = ReviewBundleModels.Resolve(null, [org, team], new ReviewAgentSettings());

        var (name, alias) = models.Aliases.ShouldHaveSingleItem();
        (name, alias.Tier, alias.Layer).ShouldBe(("audit", "deep", org.Label));
        models.Settings!.Categories.ShouldHaveSingleItem().Value.Tier.ShouldBe("deep");
        models.Problems.ShouldHaveSingleItem().ShouldContain(problem);
    }

    [Test]
    public void C2338_Alias_rebinding_preserves_the_inherited_target()
    {
        var org = Bundle(ReviewLayerKinds.Org, "org", OrgTip, new() { ["models.yaml"] = "tiers: { audit: deep }\ncategories: { security: audit }" });
        var team = Bundle(ReviewLayerKinds.Team, "acme/payments", TeamPin, new()
        {
            ["models.yaml"] = "tiers: { ' Audit ': DEEP }\ncategories: { security: standard }",
        });
        var repo = Bundle(ReviewLayerKinds.Repo, "acme/widgets", BaseSha, new()
        {
            ["models.yaml"] = "tiers: { audit: cheap }\ncategories: { security: audit }",
        });

        var models = ReviewBundleModels.Resolve(null, [org, team, repo], new ReviewAgentSettings());

        (models.Aliases["audit"].Tier, models.Aliases["audit"].Layer).ShouldBe(("deep", org.Label));
        (models.Settings!.Categories["security"].Tier, models.Origins[("categories", "security")]).ShouldBe(("standard", team.Label));
        models.Problems.ShouldHaveSingleItem().ShouldContain("cannot rebind");
    }

    private static ReviewBundle Bundle(string kind, string name, string sha, Dictionary<string, string> files) =>
        new(kind, name, ReviewHost.GitHub, "acme/review-config", kind, sha, true, null, files, []);

    private static Task<ReviewCheckSet> LoadBundles(params ReviewBundle[] bundles)
    {
        var catalogue = new ReviewCheckCatalogue(Options.Create(new ReviewSettings()), NullLogger<ReviewCheckCatalogue>.Instance);
        var binding = new CodeHostBinding(new ScriptedCodeHost(), new CodeHostTarget("github", ReviewHost.GitHub, "acme/widgets", 7));
        return catalogue.LoadAsync(binding, BaseSha, CancellationToken.None, bundles: bundles);
    }

    private static ServiceProvider Services(ScriptedCodeHost host, IReviewLayerMergeAgent? agent = null, IReviewSourcePinStore? pins = null)
    {
        var services = new ServiceCollection()
            .AddSingleton<ICodeHost>(host)
            .AddSingleton(Options.Create(new ReviewCodeHostSettings
            {
                Hosts = new(StringComparer.OrdinalIgnoreCase) { [ReviewCodeHostSettings.DefaultGitHubHostId] = new ReviewCodeHost() },
            }))
            .AddScoped<CodeHostRouter>();
        if (agent is not null)
            services.AddSingleton(agent);
        if (pins is not null)
            services.AddSingleton(pins);
        return services.BuildServiceProvider();
    }

    private sealed class FakeMergeAgent(ReviewLayerMergeProposal proposal) : IReviewLayerMergeAgent
    {
        public List<ReviewLayerMergeRequest> Requests { get; } = [];

        public Task<ReviewLayerMergeProposal> MergeAsync(ReviewLayerMergeRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(proposal with { Model = "top-tier" });
        }
    }

    private sealed class MemoryPinStore : IReviewSourcePinStore
    {
        public List<ReviewSourcePinEvent> Events { get; } = [];

        public Task<IReadOnlyList<ReviewSourcePinEvent>> EventsForAsync(IReadOnlyCollection<string> sourceNames, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewSourcePinEvent>>(Events.Where(e => sourceNames.Contains(e.SourceName)).ToList());

        public Task<IReadOnlyList<ReviewSourcePinEvent>> HistoryAsync(string sourceName, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewSourcePinEvent>>(Events.Where(e => e.SourceName == sourceName).OrderByDescending(e => e.At).ToList());

        public Task AddAsync(ReviewSourcePinEvent pinEvent, CancellationToken ct)
        {
            Events.Add(pinEvent);
            return Task.CompletedTask;
        }
    }
}
