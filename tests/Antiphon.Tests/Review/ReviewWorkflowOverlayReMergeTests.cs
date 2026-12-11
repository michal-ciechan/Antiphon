using Antiphon.Server.Application.Review.Workflows;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>CARD-2164: a rebased instance overlay is a three-way merge, not a blind re-apply.</summary>
[Category("Unit")]
public class ReviewWorkflowOverlayReMergeTests
{
    [Test]
    public void C2164_Override_both_sides_is_a_conflict()
    {
        var graph = ReviewWorkflowYaml.LoadDefault();
        var oldBase = WithDescription(graph, "publish", "old upstream");
        var newBase = WithDescription(graph, "publish", "new upstream");
        var prefix = oldBase.Hash()[..12];

        var result = ReviewWorkflowOverlayReMerge.Classify(oldBase, newBase, Override(prefix, "instance"));
        result.Conflicts.ShouldContain("override: 'publish.description' changed on the default and in the overlay");
        result.Effective.ShouldBeNull();

        var set = ReviewWorkflowOverlayReMerge.Classify(oldBase, newBase,
            $"extends: pr-review@{prefix}\nset:\n  \"publish.description\": instance\n");
        set.Conflicts.ShouldContain("set: 'publish.description' changed on the default and in the overlay");
        set.Effective.ShouldBeNull();

        var missing = ReviewWorkflowOverlayReMerge.Classify(null, newBase, Override(prefix, "instance"));
        missing.Conflicts.ShouldContain(NotStored(prefix));
        missing.Effective.ShouldBeNull();

        var twoRows = new StoredWorkflowDefault[]
        {
            new(graph.Name, prefix + new string('1', 52), oldBase),
            new(graph.Name, prefix + new string('2', 52), oldBase),
        };
        var two = ReviewWorkflowOverlayReMerge.Classify(
            ReviewWorkflowOverlayReMerge.StoredOldBase(prefix, graph.Name, twoRows), newBase, Override(prefix, "instance"));
        two.Conflicts.ShouldContain(NotStored(prefix));
        two.Effective.ShouldBeNull();

        const string ShortPrefix = "abc";
        var shortRows = new StoredWorkflowDefault[] { new(graph.Name, ShortPrefix + new string('a', 61), oldBase) };
        var shortResult = ReviewWorkflowOverlayReMerge.Classify(
            ReviewWorkflowOverlayReMerge.StoredOldBase(ShortPrefix, graph.Name, shortRows), newBase, Override(ShortPrefix, "instance"));
        shortResult.Conflicts.ShouldContain(NotStored(ShortPrefix));
        shortResult.Effective.ShouldBeNull();

        const string MixedPrefix = "0123456789ag";
        var mixedRows = new StoredWorkflowDefault[] { new(graph.Name, MixedPrefix + new string('a', 52), oldBase) };
        var mixed = ReviewWorkflowOverlayReMerge.Classify(
            ReviewWorkflowOverlayReMerge.StoredOldBase(MixedPrefix, graph.Name, mixedRows), newBase, Override(MixedPrefix, "instance"));
        mixed.Conflicts.ShouldContain(NotStored(MixedPrefix));
        mixed.Effective.ShouldBeNull();

        var description = graph.Node("publish")!.Description;
        var oldRun = WithRun(graph, "publish", "Publish");
        var newRun = WithRun(graph, "publish", "RecordBaseDrift");
        var runOnly = ReviewWorkflowOverlayReMerge.Classify(oldRun, newRun,
            $"extends: pr-review@{oldRun.Hash()[..12]}\noverride:\n  publish: {{ description: \"{description}\" }}\n");
        runOnly.Conflicts.ShouldBeEmpty();
        runOnly.Effective.ShouldNotBeNull();
        runOnly.Effective!.Node("publish")!.Run.ShouldBe("RecordBaseDrift");

        var replaced = ReviewWorkflowOverlayReMerge.Classify(oldBase, newBase,
            $"extends: pr-review@{prefix}\nreplace:\n  publish: {{ kind: code, run: Publish, description: replaced }}\n");
        replaced.Conflicts.ShouldNotContain(conflict => conflict.Contains("changed on the default and in the overlay", StringComparison.Ordinal));
        replaced.Effective.ShouldNotBeNull();
    }

    private static string Override(string prefix, string description) =>
        $"extends: pr-review@{prefix}\noverride:\n  publish: {{ description: {description} }}\n";

    private static string NotStored(string prefix) =>
        $"The overlay extends pr-review@{prefix} and that default is not stored, so the re-merge cannot see the old base.";

    private static WorkflowDefinition WithDescription(WorkflowDefinition graph, string nodeId, string description) =>
        graph with { Nodes = graph.Nodes.Select(node => node.Id == nodeId ? node with { Description = description } : node).ToList() };

    private static WorkflowDefinition WithRun(WorkflowDefinition graph, string nodeId, string run) =>
        graph with { Nodes = graph.Nodes.Select(node => node.Id == nodeId ? node with { Run = run } : node).ToList() };
}
