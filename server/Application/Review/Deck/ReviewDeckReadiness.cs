using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>Decisions needed to use a per-PR deck in this iteration of the pinned workflow.</summary>
internal static class ReviewDeckReadiness
{
    internal static IReadOnlyList<string> MissingInputs(ReviewWalk walk)
    {
        var categorise = walk.LatestOf("Categorise");
        var select = walk.LatestOf(ReviewWorkflowSteps.SelectChecks);
        var route = SimpleRoute(walk);
        bool Requires(string step) => walk.Workflow.Nodes.Any(n => n.Run == step && (route is null || route.Contains(n.Id)));

        var missing = new List<string>();
        if ((categorise is not null || Requires("Categorise")) &&
            ReviewInputResolver.Read<CategorisationOutcome>(categorise) is not { ChangeKind.Length: > 0, Categories: not null })
            missing.Add("categorise");
        if ((select is not null || Requires(ReviewWorkflowSteps.SelectChecks)) &&
            ReviewInputResolver.Read<SelectOutput>(select) is not { Candidates: not null })
            missing.Add("select");
        return missing;
    }

    // The executor saves the outcome before creating the successor. Only exempt absent decisions
    // unreachable from that selected edge. A return to the entry node starts a different iteration.
    private static HashSet<string>? SimpleRoute(ReviewWalk walk)
    {
        if (walk.LatestOf("SimpleChange") is not { Status: ReviewNodeStatus.Succeeded, Outcome: "simple" } simple)
            return null;
        var edges = walk.Workflow.Edges.ToLookup(e => e.From);
        if (ReviewWorkflowRouting.NextEdge(edges[simple.NodeId], simple.Outcome) is not { } selected)
            return null;

        var entry = walk.EntryNodeId;
        var reachable = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<WorkflowEdge>();
        pending.Push(selected);
        while (pending.TryPop(out var edge))
        {
            Visit(edge.To);
            if (edge.Overflow is { } overflow)
                Visit(overflow);
        }
        return reachable;

        void Visit(string id)
        {
            if (id == entry || !reachable.Add(id))
                return;
            foreach (var next in edges[id])
                pending.Push(next);
        }
    }
}
