using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #81: an instance overlay over the default graph instead of a fork of it.</summary>
[Category("Unit")]
public class ReviewWorkflowOverlayTests
{
    private static readonly WorkflowDefinition Default = ReviewWorkflowYaml.LoadDefault();

    [Test]
    public void An_inserted_node_sits_on_its_edge_in_its_section_and_the_graph_stays_valid()
    {
        var result = ReviewWorkflowOverlay.Apply(Default, """
            extends: pr-review
            insert:
              - node: note-drift
                between: "packs -> review"
                section: intake
                definition: { kind: code, run: RecordBaseDrift, description: "A custom step between packs and review." }
            override:
              categorise: { description: "Categorise, tuned for this instance.", onFailure: stop }
            """);

        result.Conflicts.ShouldBeEmpty();
        result.Applied.ShouldBeTrue();
        var graph = result.Effective!;
        graph.Edges.ShouldContain(e => e.From == "packs" && e.To == "note-drift");
        graph.Edges.ShouldContain(e => e.From == "note-drift" && e.To == "review");
        graph.Edges.ShouldNotContain(e => e.From == "packs" && e.To == "review");
        var intake = graph.Sections.Single(s => s.Id == "intake").NodeIds.ToList();
        intake.IndexOf("note-drift").ShouldBe(intake.IndexOf("packs") + 1);
        graph.Node("note-drift")!.StringParam(ReviewWorkflowOverlay.OriginParam).ShouldBe("inserted");
        var categorise = graph.Node("categorise")!;
        categorise.Description.ShouldBe("Categorise, tuned for this instance.");
        categorise.StringParam("onFailure").ShouldBe("stop");
        categorise.StringParam("chain").ShouldBe("decisions-default", "keys the override leaves out keep the default's");
        categorise.StringParam(ReviewWorkflowOverlay.OriginParam).ShouldBe("overridden");

        var validation = ReviewWorkflowValidator.Validate(graph);
        validation.Valid.ShouldBeTrue(string.Join("; ", validation.Diagnostics.Select(d => d.Message)));
        graph.Hash().ShouldNotBe(Default.Hash());
        Default.Node("categorise")!.StringParam("onFailure").ShouldBe("continue", "the default is never changed");
    }

    [Test]
    public void Missing_anchors_are_conflicts_and_yield_no_graph()
    {
        var result = ReviewWorkflowOverlay.Apply(Default, """
            extends: pr-review
            remove: [no-such-node]
            insert:
              - { node: x, between: "packs -> publish", definition: { kind: code, run: RecordBaseDrift } }
            override:
              renamed-upstream: { description: "gone" }
            """);

        result.Applied.ShouldBeFalse();
        result.Effective.ShouldBeNull();
        result.Conflicts.ShouldBe(
        [
            "remove: node 'no-such-node' is not in the default.",
            "insert: 'x' goes between packs -> publish, which is not in the default.",
            "override: node 'renamed-upstream' is not in the default.",
        ]);

        ReviewWorkflowOverlay.Apply(Default, "extends: other-workflow").Conflicts.ShouldBe(["The overlay extends 'other-workflow', not 'pr-review'."]);
        ReviewWorkflowOverlay.Apply(Default, "add: {}").Conflicts.ShouldBe(["The overlay needs 'extends: <workflow>[@<hash>]'."]);
        ReviewWorkflowOverlay.Apply(Default, "extends: [unclosed").Applied.ShouldBeFalse();
    }

    [Test]
    public void An_overlay_written_against_an_older_default_is_reapplied_and_marked_rebased()
    {
        var current = ReviewWorkflowOverlay.Apply(Default, $"extends: pr-review@{Default.Hash()[..12]}\noverride:\n  publish: {{ description: x }}");
        current.Applied.ShouldBeTrue();
        current.Rebased.ShouldBeFalse();

        var older = ReviewWorkflowOverlay.Apply(Default, "extends: pr-review@0123456789ab\noverride:\n  publish: { description: x }");
        older.Applied.ShouldBeTrue("a clean three-way re-apply needs no person");
        older.Rebased.ShouldBeTrue();
        older.ExtendsHash.ShouldBe("0123456789ab");
    }

    [Test]
    public void Removing_a_node_drops_its_edges_and_section_entries()
    {
        var result = ReviewWorkflowOverlay.Apply(Default, """
            extends: pr-review
            remove: [record-drift]
            removeEdges: ["await-fixes[base-moved] -> record-drift"]
            """);

        result.Conflicts.ShouldBe(["removeEdges: await-fixes[base-moved] -> record-drift is not in the default."],
            "removing the node already removed its edges");

        var clean = ReviewWorkflowOverlay.Apply(Default, "extends: pr-review\nremove: [record-drift]");
        clean.Applied.ShouldBeTrue();
        clean.Effective!.Edges.ShouldNotContain(e => e.From == "record-drift" || e.To == "record-drift");
        clean.Effective.Sections.SelectMany(s => s.NodeIds).ShouldNotContain("record-drift");
    }

    [Test]
    public void Add_puts_new_nodes_and_edges_in_and_a_duplicate_id_is_a_conflict()
    {
        var result = ReviewWorkflowOverlay.Apply(Default, """
            extends: pr-review
            add:
              nodes:
                audit-merge: { kind: code, run: RecordBaseDrift, description: "Records the merge for the audit log." }
              edges: [ "await-merge[merge] -> audit-merge" ]
            """);

        result.Conflicts.ShouldBeEmpty();
        var graph = result.Effective!;
        var added = graph.Node("audit-merge").ShouldNotBeNull();
        added.Description.ShouldBe("Records the merge for the audit log.");
        added.StringParam(ReviewWorkflowOverlay.OriginParam).ShouldBe("added");
        graph.Edges.ShouldContain(e => e.From == "await-merge" && e.Label == "merge" && e.To == "audit-merge");
        graph.Nodes.Count.ShouldBe(Default.Nodes.Count + 1);
        graph.Edges.Count.ShouldBe(Default.Edges.Count + 1);

        var duplicate = ReviewWorkflowOverlay.Apply(Default, """
            extends: pr-review
            add:
              nodes:
                publish: { kind: code, run: RecordBaseDrift }
            """);
        duplicate.Applied.ShouldBeFalse();
        duplicate.Effective.ShouldBeNull();
        duplicate.Conflicts.ShouldBe(["add: node 'publish' is already in the default."]);
    }

    /// <summary>A node id that is not a plain name is a conflict (the last good graph stays), never an exception.</summary>
    [Test]
    [Arguments("add:\n  nodes:\n    ? [a, b]\n    : { kind: code, run: RecordBaseDrift }\n")]
    [Arguments("override:\n  ? { publish: x }\n  : { description: y }\n")]
    public void A_node_id_that_is_not_a_plain_name_is_a_conflict(string operation)
    {
        var result = ReviewWorkflowOverlay.Apply(Default, "extends: pr-review\n" + operation);

        result.Applied.ShouldBeFalse();
        result.Effective.ShouldBeNull();
        result.Conflicts.ShouldHaveSingleItem().ShouldContain("must be a plain name");
    }

    /// <summary>
    /// CARD-2218: a malformed overlay that is not a YAML error is still a conflict (the last good graph stays), never an
    /// exception that fails every new run at creation: a non-scalar param key, a non-scalar key nested in a param value,
    /// a param value nested past the depth cap, and a chain where <c>between</c> needs one edge.
    /// </summary>
    [Test]
    [Arguments("override:\n  publish:\n    ? [a]\n    : x\n", "plain name")]
    [Arguments("override:\n  publish:\n    extra: { ? [a] : x }\n", "plain name")]
    [Arguments("deep", "nests deeper than")]
    [Arguments("insert:\n  - { node: x, between: \"packs -> review -> publish\", definition: { kind: code, run: RecordBaseDrift } }\n", "one edge")]
    public void A_malformed_overlay_that_is_not_a_yaml_error_is_a_conflict_not_an_exception(string operation, string conflict)
    {
        if (operation == "deep")
            operation = "override:\n  publish:\n    extra: " + new string('[', 70) + new string(']', 70) + "\n";

        var result = ReviewWorkflowOverlay.Apply(Default, "extends: pr-review\n" + operation);

        result.Applied.ShouldBeFalse();
        result.Effective.ShouldBeNull();
        result.Conflicts.ShouldContain(c => c.Contains(conflict), string.Join("; ", result.Conflicts));
    }

    /// <summary>CARD-2218: a param value whose alias contains itself is a conflict, not a stack overflow that ends the server.</summary>
    [Test]
    public void A_param_alias_that_contains_itself_is_a_conflict()
    {
        var result = ReviewWorkflowOverlay.Apply(Default, "extends: pr-review\noverride:\n  publish:\n    extra: &x [1, *x]\n");

        result.Applied.ShouldBeFalse();
        result.Effective.ShouldBeNull();
        // CARD-2222: SafeYaml refuses the cycle before YamlStream.Load, so the reason names the alias.
        result.Conflicts.ShouldContain(c => c.Contains("an alias that contains itself"), string.Join("; ", result.Conflicts));
    }

    /// <summary>
    /// A real upstream change: the default gains a node after the overlay was written. Applying the overlay to the new
    /// default keeps both the upstream node and the overlay's changes, and the result is marked rebased.
    /// </summary>
    [Test]
    public void An_overlay_reapplied_to_a_changed_default_keeps_the_upstream_change_and_its_own()
    {
        var upstreamResult = ReviewWorkflowOverlay.Apply(Default, """
            extends: pr-review
            insert:
              - node: upstream-check
                between: "verify -> publish"
                section: review
                definition: { kind: code, run: RecordBaseDrift, description: "Added upstream." }
            """);
        upstreamResult.Conflicts.ShouldBeEmpty();
        // The new default as shipped: the same graph with no overlay marks.
        var upstream = upstreamResult.Effective! with
        {
            Nodes = upstreamResult.Effective!.Nodes.Select(n => n with
            {
                Params = n.Params.Where(p => p.Key != ReviewWorkflowOverlay.OriginParam).ToDictionary(p => p.Key, p => p.Value),
            }).ToList(),
        };
        upstream.Hash().ShouldNotBe(Default.Hash());

        var overlay = $$"""
            extends: pr-review@{{Default.Hash()[..12]}}
            insert:
              - node: note-drift
                between: "packs -> review"
                definition: { kind: code, run: RecordBaseDrift }
            override:
              publish: { description: "Publish, as this instance tunes it." }
            """;
        ReviewWorkflowOverlay.Apply(Default, overlay).Rebased.ShouldBeFalse("written against this default");

        var result = ReviewWorkflowOverlay.Apply(upstream, overlay);

        result.Conflicts.ShouldBeEmpty();
        result.Rebased.ShouldBeTrue();
        result.BaseHash.ShouldBe(upstream.Hash());
        var graph = result.Effective!;
        graph.Node("upstream-check").ShouldNotBeNull().StringParam(ReviewWorkflowOverlay.OriginParam).ShouldBeNull("upstream, not overlay");
        graph.Edges.ShouldContain(e => e.From == "verify" && e.To == "upstream-check");
        graph.Edges.ShouldContain(e => e.From == "upstream-check" && e.To == "publish");
        graph.Edges.ShouldContain(e => e.From == "packs" && e.To == "note-drift");
        graph.Edges.ShouldContain(e => e.From == "note-drift" && e.To == "review");
        graph.Node("publish")!.Description.ShouldBe("Publish, as this instance tunes it.");
        var validation = ReviewWorkflowValidator.Validate(graph);
        validation.Valid.ShouldBeTrue(string.Join("; ", validation.Diagnostics.Select(d => d.Message)));
    }

    private static ReviewWorkflowService Service(string? overlayPath) => new(
        Options.Create(new ReviewDecisionSettings()), Options.Create(new ReviewCompletionSettings()), Options.Create(new ReviewPolicySettings()),
        Options.Create(new ReviewSettings { WorkflowOverlayPath = overlayPath }), NullLogger<ReviewWorkflowService>.Instance);

    [Test]
    public void An_overlay_that_applies_but_fails_validation_is_a_conflict_and_yields_no_graph()
    {
        var path = Path.Combine(Path.GetTempPath(), $"antiphon-overlay-{Guid.NewGuid():N}.yaml");
        try
        {
            File.WriteAllText(path, "extends: pr-review\nadd:\n  edges: [ \"publish -> ghost-node\" ]\n");
            ReviewWorkflowOverlay.Apply(Default, File.ReadAllText(path)).Applied.ShouldBeTrue("no anchor is missing");

            var (workflow, name, overlay) = Service(path).ResolveEffective();

            workflow.ShouldBeNull();
            name.ShouldStartWith("pr-review+overlay ");
            overlay.ShouldNotBeNull().Conflicts.ShouldNotBeEmpty();
            overlay.Conflicts.ShouldContain(c => c.Contains("ghost-node"), string.Join("; ", overlay.Conflicts));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>GitHub #81 follow-up: <c>set</c> takes dotted param paths, so a layer changes one value without restating the node.</summary>
    [Test]
    public void Set_takes_dotted_param_paths_into_nested_params_without_restating_the_node()
    {
        var result = ReviewWorkflowOverlay.Apply(Default, """
            extends: pr-review
            set:
              "review.params.maxReviewers": 4
              "verify.params.model": deep
              "verify.onFailure": stop
              "reviewer.params.runner.labels": [review, gpu]
              "reviewer.params.runner.pool.size": 2
            """, "team acme/payments");

        result.Conflicts.ShouldBeEmpty();
        var graph = result.Effective!;
        graph.Node("review")!.Params["maxReviewers"].ShouldBe(4L);
        graph.Node("review")!.StringParam("over").ShouldBe("groups", "the node's other params are kept");
        var verify = graph.Node("verify")!;
        verify.StringParam("model").ShouldBe("deep");
        verify.StringParam("onFailure").ShouldBe("stop", "a plain node.field still sets that param");
        verify.StringParam("chain").ShouldBe("completions-cheap");
        verify.StringParam(ReviewWorkflowOverlay.OriginParam).ShouldBe("set");
        var runner = graph.Node("reviewer")!.Params["runner"].ShouldBeAssignableTo<IReadOnlyDictionary<string, object?>>()!;
        runner["labels"].ShouldBeAssignableTo<IEnumerable<object?>>()!.ShouldBe(["review", "gpu"]);
        runner["pool"].ShouldBeAssignableTo<IReadOnlyDictionary<string, object?>>()!["size"].ShouldBe(2L, "a missing mapping on the path is created");
        var defaultRunner = Default.Node("reviewer")!.Params["runner"].ShouldBeAssignableTo<IReadOnlyDictionary<string, object?>>()!;
        defaultRunner["labels"].ShouldBeAssignableTo<IEnumerable<object?>>()!.ShouldBe(["review"], "the default is never changed");
        defaultRunner.ContainsKey("pool").ShouldBeFalse();
        var validation = ReviewWorkflowValidator.Validate(graph);
        validation.Valid.ShouldBeTrue(string.Join("; ", validation.Diagnostics.Select(d => d.Message)));

        ReviewWorkflowOverlay.Apply(Default, "extends: pr-review\nset:\n  \"verify.chain.tier\": deep\n").Conflicts
            .ShouldHaveSingleItem().ShouldContain("'chain', which is not a mapping");
        ReviewWorkflowOverlay.Apply(Default, "extends: pr-review\nset:\n  \"verify.params\": 1\n").Conflicts
            .ShouldHaveSingleItem().ShouldContain("needs a param name");
        ReviewWorkflowOverlay.Apply(Default, "extends: pr-review\nset:\n  \"verify.params.kind\": code\n").Conflicts
            .ShouldHaveSingleItem().ShouldContain("not a param");
    }

    /// <summary>
    /// GitHub #81 follow-up: a run's own overlay is the last layer (<c>run</c>) of the stack, under every layer's guards and with no lock item;
    /// each node an applied layer skipped is named with its layer, and a run overlay that conflicts stops the stack at <c>run</c>.
    /// </summary>
    [Test]
    public void The_run_layer_goes_last_under_the_guards_and_every_skipped_node_is_named_with_its_layer()
    {
        var guards = ReviewGuardSet.From(new ReviewLayerSettings { Guards = new ReviewLayerGuardSettings { LockNodes = ["verify"] } }, []);
        var locks = new Dictionary<string, ReviewLayerLock>(StringComparer.Ordinal);
        const string Team = "team acme/payments@b1b1";

        var layered = Service(null).ResolveLayered(Default,
        [
            (Team, "extends: pr-review\nskip: [conventions]\n"),
            (ReviewGuardSet.RunLayer, "extends: pr-review\nskip: [context-plan]\nset:\n  \"verify.params.chain\": completions-deep\n  \"publish.description\": Run publish.\n"),
        ], locks, guards);

        layered.StoppedAt.ShouldBeNull(string.Join("; ", layered.StopConflicts));
        layered.Skipped.Select(s => (s.Node, s.Layer, s.Next)).ShouldBe(
            [("conventions", Team, "simple-change"), ("context-plan", ReviewGuardSet.RunLayer, "group")]);
        layered.Workflow.Node("conventions").ShouldBeNull();
        layered.Workflow.Node("context-plan").ShouldBeNull();
        layered.Workflow.Edges.ShouldContain(e => e.From == "select" && e.To == "group");
        layered.Workflow.Node("publish")!.Description.ShouldBe("Run publish.");
        layered.Workflow.Node("publish")!.StringParam(ReviewWorkflowOverlay.LayerParam).ShouldBe(ReviewGuardSet.RunLayer);
        layered.Workflow.Node("verify")!.StringParam("chain").ShouldBe("completions-cheap", "the instance guard locks verify for the run layer");
        layered.Guards.ShouldHaveSingleItem().Layer.ShouldBe(ReviewGuardSet.RunLayer);
        layered.Items.Select(i => i.Layer).ShouldBe([Team], "the run layer is not a bundle file, so no lock records it");

        var conflicted = Service(null).ResolveLayered(Default,
            [(Team, "extends: pr-review\nskip: [conventions]\n"), (ReviewGuardSet.RunLayer, "extends: pr-review\nremove: [renamed-upstream]\n")], locks, guards);

        conflicted.StoppedAt.ShouldBe(ReviewGuardSet.RunLayer);
        conflicted.StopConflicts.ShouldHaveSingleItem().ShouldContain("renamed-upstream");
        conflicted.Workflow.Node("conventions").ShouldBeNull("the graph of the layers below the run layer");
        conflicted.Skipped.Select(s => s.Node).ShouldBe(["conventions"], "only applied layers' skips are recorded");
    }

    /// <summary>GitHub #81 follow-up: the run's stamp keeps the skipped nodes across storage and names them in one intake line.</summary>
    [Test]
    public void The_run_stamp_records_the_skipped_nodes_and_names_them_in_one_line()
    {
        var stamp = ReviewConfigBundleStamp.ForGuards() with
        {
            SkippedNodes = [new WorkflowSkippedNode("conventions", "simple-change", "team acme/payments@b1b1"), new WorkflowSkippedNode("context-plan", "group", "run")],
        };

        var read = ReviewConfigBundleStamp.Read(stamp.ToJson()).ShouldNotBeNull();

        read.SkippedNodes.ShouldNotBeNull().ShouldBe(stamp.SkippedNodes!);
        read.SkippedLine().ShouldBe("Skipped nodes: conventions (by team acme/payments@b1b1; edges go to simple-change); context-plan (by run; edges go to group).");
        ReviewConfigBundleStamp.ForGuards().SkippedLine().ShouldBeEmpty();
        ReviewConfigBundleStamp.Read(ReviewConfigBundleStamp.ForGuards().ToJson())!.SkippedNodes.ShouldBeNull();
    }

    [Test]
    public void An_unreadable_overlay_path_yields_no_graph_and_no_overlay()
    {
        var path = Path.Combine(Path.GetTempPath(), $"antiphon-overlay-missing-{Guid.NewGuid():N}.yaml");

        var (workflow, name, overlay) = Service(path).ResolveEffective();

        workflow.ShouldBeNull("the caller keeps the last good graph");
        name.ShouldBe("pr-review+overlay");
        overlay.ShouldBeNull();
        var none = Service(null);
        none.ResolveEffective().Workflow.ShouldBeSameAs(none.Default, "no overlay path: the default itself");
    }
}
