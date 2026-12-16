using System.Text.Json.Nodes;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #178: the effective configuration view's pure parts: each check with what the layers did to it and the layer of every field,
/// prompt segments with the layer that set each (the patching layer over the writer), workflow nodes with the layer that added, changed
/// or skipped them, and the diff of two views value by value.
/// </summary>
[Category("Unit")]
public class ReviewEffectiveConfigTests
{
    private const string Team = "team acme/payments@0123456789ab";
    private const string Org = "org org@abcdefabcdef";
    private const string Repo = "repo@eeeeeeeeeeee";

    [Test]
    public void C2338_Effective_count_has_the_layer_that_set_the_highest_count()
    {
        var org = new ReviewBundle(ReviewLayerKinds.Org, "org", ReviewHost.GitHub, "acme/review", "org",
            new string('a', 40), true, null,
            new Dictionary<string, string> { ["models.yaml"] = "tiers: { audit: deep }\nreviewerCounts: { audit: 2 }" }, []);
        var team = new ReviewBundle(ReviewLayerKinds.Team, "team", ReviewHost.GitHub, "acme/review", "team",
            new string('b', 40), true, null,
            new Dictionary<string, string> { ["models.yaml"] = "reviewerCounts: { deep: 1, standard: 3 }" }, []);

        var preview = ReviewEffectiveConfig.Models(null, [org, team], new ReviewAgentSettings(), null, [],
            new Dictionary<string, ReviewEffectiveCheck>(), []);

        preview.Rules.Where(rule => rule.Section == "reviewerCounts").ShouldBe(
            [new ReviewEffectiveModelRule("reviewerCounts", "deep", "2", org.Label),
             new ReviewEffectiveModelRule("reviewerCounts", "standard", "3", team.Label)]);
        preview.Problems.ShouldBeEmpty();
    }

    [Test]
    public void C2338_No_bundles_keeps_the_bare_route_and_previously_stored_group()
    {
        var check = Check("SEED-A", "seed:correctness/SEED-A.md");
        var instance = new ReviewReviewerSettings { Categories = { ["correctness"] = new() { Tier = "standard" } } };
        var run = new ReviewRunReviewerOverrides { Categories = { ["correctness"] = new() { Tier = "cheap" } } };
        var storedGroup = new ReviewEffectiveModelGroup("correctness@deep", "deep", "tier deep from check", [check.Id]);
        var rows = new Dictionary<string, ReviewEffectiveCheck>();

        var preview = ReviewEffectiveConfig.Models(instance, [], new ReviewAgentSettings(), null, [check], rows, []);
        var runView = ReviewEffectiveConfig.Models(instance, [], new ReviewAgentSettings(), run, [check], rows, [storedGroup]);

        preview.Rules.ShouldHaveSingleItem().ShouldBe(new ReviewEffectiveModelRule("categories", "correctness", "tier standard", "instance"));
        runView.Rules.ShouldHaveSingleItem().ShouldBe(new ReviewEffectiveModelRule("categories", "correctness", "tier cheap", "run"));
        runView.Groups.ShouldHaveSingleItem().ShouldBeSameAs(storedGroup);
        var resolved = runView.Checks.ShouldHaveSingleItem();
        (resolved.Name, resolved.SetBy, resolved.Group).ShouldBe(("cheap", "run", storedGroup.Key));
    }

    private static ReviewCheck Check(string id, string source, string severity = "major") =>
        ReviewCheckParser.Parse($"""
            ---
            id: {id}
            title: Check {id}
            severity: {severity}
            flags: []
            status: active
            requiresHuman: false
            triggers: {"{}"}
            ---
            # @model: Prompt
            Look for {id}.
            """, source, "correctness").Check!;

    [Test]
    public void Each_check_says_which_layer_added_replaced_patched_or_disabled_it_and_who_set_each_field()
    {
        var seed = Check("SEED-A", "seed:correctness/SEED-A.md");
        var replaced = Check("SEED-B", ".antiphon/review/checks/correctness/SEED-B.md", "minor");
        var patched = Check("SEED-C", "seed:correctness/SEED-C.md") with { Severity = ReviewSeverity.Minor, PatchedBy = [$"changed by {Team}"] };
        var disabled = Check("SEED-D", "seed:correctness/SEED-D.md") with { Status = ReviewChecksPatch.DisabledStatus, PatchedBy = [$"disabled by {Org}"] };
        var patch = new ReviewChecksPatch(Team, [], new Dictionary<string, ReviewCheckFieldPatch>(StringComparer.OrdinalIgnoreCase)
        {
            ["SEED-C"] = new(ReviewSeverity.Minor, null, null, null, null),
        });
        var orgPatch = new ReviewChecksPatch(Org, ["SEED-D"], new Dictionary<string, ReviewCheckFieldPatch>());
        var items = new List<ReviewLayerItemState>
        {
            new(Team, "checks.patch.yaml", ReviewLockItem.ChecksKind, ReviewDriftStates.DriftedTouched) { Parts = [new("SEED-C", "changed", "a", "b")] },
        };

        var rows = ReviewEffectiveConfig.Checks([seed, replaced, patched, disabled],
            id => id == "SEED-B" ? [("seed", -3), (Repo, 2)] : [("seed", -3)],
            [(Org, 0, orgPatch), (Team, 1, patch)],
            c => c.Layer == "repo" ? Repo : c.Layer,
            c => (c.Source, c.Layer == "repo" ? ReviewEffectiveConfig.FileLink(ReviewHost.GitHub, "acme/widgets", new string('e', 40), c.Source) : null),
            items).ToDictionary(r => r.Id);

        rows["SEED-A"].Action.ShouldBe("default");
        rows["SEED-A"].Fields.ShouldAllBe(f => f.SetBy == "seed");
        (rows["SEED-B"].Action, rows["SEED-B"].Layer, rows["SEED-B"].Replaced).ShouldBe(("replaced", Repo, "seed"));
        rows["SEED-B"].Link.ShouldBe($"https://github.com/acme/widgets/blob/{new string('e', 40)}/.antiphon/review/checks/correctness/SEED-B.md");
        rows["SEED-B"].Fields.Single(f => f.Field == "severity").ShouldBe(new ReviewEffectiveField("severity", "minor", Repo));
        (rows["SEED-C"].Action, rows["SEED-C"].Lock).ShouldBe(("patched", ReviewDriftStates.DriftedTouched));
        rows["SEED-C"].Fields.Single(f => f.Field == "severity").ShouldBe(new ReviewEffectiveField("severity", "minor", Team));
        rows["SEED-C"].Fields.Single(f => f.Field == "status").SetBy.ShouldBe("seed");
        rows["SEED-D"].Action.ShouldBe("disabled");
        rows["SEED-D"].Fields.Single(f => f.Field == "status").ShouldBe(new ReviewEffectiveField("status", "disabled", Org));

        ReviewEffectiveConfig.KindOf(Team).ShouldBe("team");
        ReviewEffectiveConfig.KindOf(Repo).ShouldBe("repo");
        ReviewEffectiveConfig.KindOf("built-in").ShouldBe("system");
        ReviewEffectiveConfig.KindOf("instance for acme/*").ShouldBe("instance");
        ReviewEffectiveConfig.PatcherLayer($"prompt patched by {Team} (append prompt)").ShouldBe(Team);
    }

    [Test]
    public void Reviewer_instruction_segments_join_to_the_section_and_a_patched_section_is_set_by_the_patching_layer()
    {
        var plain = ReviewReviewerInstructions.Compose([("instance", "Rule one."), ("repo", "Repo rule.")]);
        string.Concat(plain.Segments.Select(s => s.Text)).ShouldBe(plain.Section);
        plain.Segments.Select(s => s.Layer).ShouldBe(["built-in", "instance", "repo"]);

        var patch = ReviewPromptPatchFile.Parse("---\npatches: reviewer\n---\n@append do-not-flag\n- Team rule.\n", Team, 1, "prompts/p.patch.md");
        var anchored = ReviewReviewerInstructions.Compose(
            [("instance", "Rule one."), ($"layer {Org}", "Org text.\n<!-- @section: do-not-flag -->\n- Org rule.\n"), ($"layer {Team}", "")],
            ReviewPromptPatchSet.Of([patch]));
        string.Concat(anchored.Segments.Select(s => s.Text)).ShouldBe(anchored.Section);
        var section = anchored.Segments.Single(s => s.Anchor == "do-not-flag");
        (section.Layer, section.SetBy).ShouldBe((Org, Team));
        section.Text.ShouldContain("- Team rule.");
        anchored.Segments.ShouldContain(s => s.Layer == Org && s.Anchor == null && s.Text.Contains("Org text."));
    }

    [Test]
    public void Workflow_nodes_name_the_layer_that_added_changed_or_skipped_them()
    {
        var baseline = new WorkflowDefinition("wf", 1, [new WorkflowSection("main", "Main", ["a", "b", "c"], false)],
            [
                new WorkflowNode("a", ReviewNodeKind.Code, "Intake", null, new Dictionary<string, object?>()),
                new WorkflowNode("b", ReviewNodeKind.Code, "Conventions", null, new Dictionary<string, object?>()),
                new WorkflowNode("c", ReviewNodeKind.Code, "Publish", null, new Dictionary<string, object?>()),
            ],
            [new WorkflowEdge("a", "b", null, null, null, null), new WorkflowEdge("b", "c", null, null, null, null)]);
        const string overlay = "extends: wf\nskip: [b]\nset:\n  \"c.description\": Team publish\n";
        var stack = ReviewWorkflowOverlay.ApplyStack(baseline, [(Team, overlay)]);
        stack.StoppedAt.ShouldBeNull();

        var workflow = ReviewEffectiveConfig.Workflow(stack.Effective, stack.Effective.Hash(), null, ReviewEffectiveConfig.SystemLayer,
            ReviewWorkflowOverlay.Dropped(overlay).Select(d => (Team, d.Node, d.Change)).ToList(), baseline, stack.Notes,
            [new ReviewLayerItemState(Team, "workflow.yaml", ReviewLockItem.WorkflowKind, ReviewDriftStates.Unlocked) { Parts = [new("c", "unlocked", null, "h")] }]);

        var nodes = workflow.Nodes.ToDictionary(n => n.Id);
        (nodes["a"].Change, nodes["a"].Layer).ShouldBe(("default", "system"));
        (nodes["b"].Change, nodes["b"].Layer, nodes["b"].Run).ShouldBe(("skipped", Team, "Conventions"));
        (nodes["c"].Change, nodes["c"].Layer, nodes["c"].Description, nodes["c"].Lock).ShouldBe(("set", Team, "Team publish", ReviewDriftStates.Unlocked));
        workflow.Edges.ShouldBe(["a -> c"]);
    }

    [Test]
    public void A_diff_names_each_changed_value_with_the_layer_on_each_side()
    {
        var before = View(Check("SEED-A", "seed:correctness/SEED-A.md"), "Org rule.", Org);
        var after = View(Check("SEED-A", "seed:correctness/SEED-A.md") with { Severity = ReviewSeverity.Minor, PatchedBy = [$"changed by {Team}"] },
            "Org rule.\n- Team rule.", Team);

        ReviewEffectiveConfig.Diff(before, before).Same.ShouldBeTrue();
        var diff = ReviewEffectiveConfig.Diff(before, after);
        diff.Same.ShouldBeFalse();
        diff.Kinds.Where(k => k.Changed).Select(k => k.Kind).ShouldBe(["checks", "prompts"], ignoreOrder: true);
        var check = diff.Changes.Single(c => c.Kind == "checks" && c.Key == "SEED-A");
        (check.Change, check.LeftSetBy, check.RightSetBy).ShouldBe(("changed", "seed", "seed"));
        check.Right!.ShouldContain("severity minor");
        var section = diff.Changes.Single(c => c.Kind == "prompts" && c.Key == "reviewer#do-not-flag");
        (section.LeftSetBy, section.RightSetBy).ShouldBe((Org, Team));
    }

    private static ReviewEffectiveConfigDto View(ReviewCheck check, string doNotFlag, string setBy)
    {
        var rows = ReviewEffectiveConfig.Checks([check], _ => [("seed", -3)],
            check.PatchedBy is { Count: > 0 } ? [(Team, 1, new ReviewChecksPatch(Team, [], new Dictionary<string, ReviewCheckFieldPatch>(StringComparer.OrdinalIgnoreCase)
            {
                [check.Id] = new(check.Severity, null, null, null, null),
            }))] : [],
            c => c.Layer, c => (c.Source, null), []);
        var segment = new ReviewPromptSegment(doNotFlag, Org, "do-not-flag") { PatchedBy = setBy == Org ? [] : [$"append by {setBy}"] };
        var prompts = new List<ReviewEffectivePrompt> { ReviewEffectiveConfig.Prompt("reviewer", "Reviewer instructions", doNotFlag, [segment], null, []) };
        var workflow = new ReviewEffectiveWorkflow("wf", "h", null, [], [], []);
        var models = new ReviewEffectiveModels([], [], [], []);
        var policy = new ReviewEffectiveConfigPolicy("p", "instance", true, new JsonObject(), [], [], []);
        return new ReviewEffectiveConfigDto
        {
            Mode = ReviewEffectiveConfig.PreviewMode,
            Host = ReviewHost.GitHub,
            Repo = "acme/widgets",
            Layers = [],
            Hashes = ReviewEffectiveConfig.Hashes(rows, prompts, workflow, models, policy),
            Checks = rows,
            Prompts = prompts,
            Workflow = workflow,
            Models = models,
            Policy = policy,
        };
    }
}
