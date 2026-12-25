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

    /// <summary>
    /// The trigger of the iteration a back edge from <paramref name="from"/> starts (design 3.2). The base
    /// drift check is recognised by its step, not its node id, so an edited graph keeps the label (GH-62 S3, D-5).
    /// </summary>
    public static string IterationTrigger(WorkflowNode from, string? outcome) => outcome switch
    {
        "push" or "recheck" or "another-round" => outcome,
        "affected" when from.Run == BaseDriftRun => "base-moved",
        _ => outcome ?? "manual",
    };

    private const string BaseDriftRun = "BaseDriftCheck";

    public static string? FailureOutcome(WorkflowNode node) => node.StringParam("fallback");

    public static ReviewRunStatus? TerminalStatus(string? outcome) => outcome switch
    {
        "merge" => ReviewRunStatus.Merged,
        "close" => ReviewRunStatus.Closed,
        _ => null,
    };
}
