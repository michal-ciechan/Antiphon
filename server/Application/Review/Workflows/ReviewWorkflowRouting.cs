using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Workflows;

internal static class ReviewWorkflowRouting
{
    public static WorkflowNode? Entry(WorkflowDefinition workflow) =>
        workflow.Nodes.FirstOrDefault(node => node.Run == ReviewWalk.EntryRun) ?? workflow.Nodes.FirstOrDefault();

    public static WorkflowEdge? NextEdge(IEnumerable<WorkflowEdge> edges, string? outcome) =>
        (outcome is null ? null : edges.FirstOrDefault(edge => edge.Labels.Contains(outcome, StringComparer.Ordinal)))
            ?? edges.FirstOrDefault(edge => edge.Labels.Count == 0);

    /// <summary>The trigger of the iteration a back edge from <paramref name="from"/> starts (design 3.2).</summary>
    public static string IterationTrigger(WorkflowNode from, string? outcome) => (from.Id, outcome) switch
    {
        (_, "push") => "push",
        (_, "recheck") => "recheck",
        (_, "another-round") => "another-round",
        ("base-drift", "affected") => "base-moved",
        _ => outcome ?? "manual",
    };

    public static string? FailureOutcome(WorkflowNode node) => node.StringParam("fallback");

    public static ReviewRunStatus? TerminalStatus(string? outcome) => outcome switch
    {
        "merge" => ReviewRunStatus.Merged,
        "close" => ReviewRunStatus.Closed,
        _ => null,
    };
}
