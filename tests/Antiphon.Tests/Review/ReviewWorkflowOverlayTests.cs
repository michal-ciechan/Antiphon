using Antiphon.Server.Application.Review.Workflows;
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
}
