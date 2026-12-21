using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Workflows;

internal enum ReviewChainFamily
{
    Decision,
    Completion,
}

internal sealed record ReviewWorkflowChainNames(IReadOnlySet<string> Decisions, IReadOnlySet<string> Completions)
{
    public bool Contains(ReviewChainFamily family, string name) =>
        (family == ReviewChainFamily.Decision ? Decisions : Completions).Contains(name);
}

internal sealed record ReviewStepChain(ReviewChainFamily Family, string Default, bool EmptyUsesDefault = false)
{
    public WorkflowPolicyValue<string> Resolve(WorkflowNode node)
    {
        var authored = node.StringParam("chain");
        return authored is null || (EmptyUsesDefault && authored.Length == 0)
            ? new(Default, WorkflowPolicySource.StepDefault)
            : new(authored, WorkflowPolicySource.WorkflowRevision);
    }
}

internal sealed record ReviewStepContract(
    ReviewNodeKind Kind,
    IReadOnlyList<string> Outputs,
    ReviewStepChain? Chain = null,
    bool AcceptsInputs = false,
    IReadOnlyList<string>? RequiredSteps = null,
    Func<WorkflowNode, IReadOnlyList<string>>? ControlOutcomes = null,
    IReadOnlyList<string>? OptionalOutputs = null)
{
    /// <summary>
    /// The outcomes the node needs a route for. GitHub #365: an optional output (simple-change's <c>lane</c>) needs one only when the
    /// node declares it in <c>outputs</c>; the step emits it only when the workflow has its edge, so an older graph still validates.
    /// </summary>
    public IEnumerable<string?> Outcomes(WorkflowNode node) => ControlOutcomes is not null
        ? ControlOutcomes(node)
        : Outputs.Count > 0
            ? Outputs.Where(o => OptionalOutputs?.Contains(o, StringComparer.Ordinal) != true || node.ListParam("outputs").Contains(o, StringComparer.Ordinal))
            : new string?[] { null };
}

internal static class ReviewWorkflowSteps
{
    internal const string SelectChecks = "SelectChecks";
    internal const string GroupChecks = "GroupChecks";
    internal const string BuildPacks = "BuildPacks";
    internal const string CollateFindings = "CollateFindings";

    internal delegate Task<NodeResult> Handler(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct);

    internal sealed record Registration(ReviewStepContract Contract, Handler Run);

    private static readonly ReviewStepChain Decision = new(ReviewChainFamily.Decision, ReviewCategorisation.DefaultChain);
    private static readonly ReviewStepChain DecisionWithEmptyDefault = Decision with { EmptyUsesDefault = true };

    private static readonly Dictionary<ReviewNodeKind, Registration> ControlSteps = new()
    {
        [ReviewNodeKind.Gate] = new(new(ReviewNodeKind.Gate, [], ControlOutcomes: ReviewDecideSteps.GateEdgeOutcomes), ReviewDecideSteps.GateAsync),
        [ReviewNodeKind.Wait] = new(new(ReviewNodeKind.Wait, [], ControlOutcomes: ReviewDecideSteps.WaitOutcomes), ReviewDecideSteps.WaitAsync),
        [ReviewNodeKind.FanOut] = new(new(ReviewNodeKind.FanOut, [], RequiredSteps: [GroupChecks, BuildPacks]), ReviewReviewSteps.FanOutAsync),
        [ReviewNodeKind.Extension] = new(new(ReviewNodeKind.Extension, [], AcceptsInputs: true), ReviewExtensionSteps.RunAsync),
        // CARD-2424: an allowlisted executable on the pinned head; refused unless both command flags are on.
        [ReviewNodeKind.Command] = new(new(ReviewNodeKind.Command, []), ReviewCommandSteps.RunAsync),
        [ReviewNodeKind.Prompt] = new(new(ReviewNodeKind.Prompt, [],
            new(ReviewChainFamily.Completion, ReviewCompletionSettings.DefaultChain), AcceptsInputs: true), ReviewPromptSteps.PromptAsync),
    };

    private static readonly Dictionary<string, Registration> Steps = new(StringComparer.Ordinal)
    {
        ["Intake"] = new(new(ReviewNodeKind.Code, []), ReviewIntakeSteps.IntakeAsync),
        ["Delta"] = new(new(ReviewNodeKind.Code, ["incremental", "full"], Decision), ReviewIntakeSteps.DeltaAsync),
        [ReviewFixVerifySteps.Step] = new(new(ReviewNodeKind.Code, [], Decision), ReviewFixVerifySteps.FixVerifyAsync),
        // CARD-2154: other reviewers' threads judged on a reviewed push (Review:Policy:AutoThreadVerdicts, off by default).
        [ReviewThreadVerdictSteps.Step] = new(new(ReviewNodeKind.Code, []), ReviewThreadVerdictSteps.ThreadVerdictsAsync),
        ["SimpleChange"] = new(new(ReviewNodeKind.Code, ["simple", ReviewIntakeSteps.LaneOutcome, "normal"],
            OptionalOutputs: [ReviewIntakeSteps.LaneOutcome]), ReviewIntakeSteps.SimpleChangeAsync),
        ["Categorise"] = new(new(ReviewNodeKind.Decision, ReviewCategorisation.ChangeKinds, DecisionWithEmptyDefault), ReviewIntakeSteps.CategoriseAsync),
        [SelectChecks] = new(new(ReviewNodeKind.Decision, [], DecisionWithEmptyDefault), ReviewSelectionSteps.SelectChecksAsync),
        // GitHub #172: what each reviewer pack holds besides the diff (off by default; Review:ContextPlan:Mode).
        [ReviewContextPlanSteps.Step] = new(new(ReviewNodeKind.Decision, [], DecisionWithEmptyDefault, RequiredSteps: [SelectChecks]),
            ReviewContextPlanSteps.PlanAsync),
        [GroupChecks] = new(new(ReviewNodeKind.Code, [], RequiredSteps: [SelectChecks]), ReviewSelectionSteps.GroupChecksAsync),
        [BuildPacks] = new(new(ReviewNodeKind.Code, [], RequiredSteps: [GroupChecks]), ReviewSelectionSteps.BuildPacksAsync),
        [CollateFindings] = new(new(ReviewNodeKind.Join, []), ReviewReviewSteps.CollateAsync),
        [ReviewSarif.Step] = new(new(ReviewNodeKind.Code, []), ReviewSarif.AnalyseAsync),
        [ReviewFileConventions.Step] = new(new(ReviewNodeKind.Code, []), ReviewFileConventions.CheckAsync),
        [ReviewRegexChecks.Step] = new(new(ReviewNodeKind.Code, []), ReviewRegexChecks.CheckAsync),
        ["VerifyFindings"] = new(new(ReviewNodeKind.Completion, [],
            new(ReviewChainFamily.Completion, ReviewCompletionSettings.DefaultChain), RequiredSteps: [CollateFindings]), ReviewReviewSteps.VerifyAsync),
        ["Publish"] = new(new(ReviewNodeKind.Code, [], RequiredSteps: [CollateFindings]), ReviewReviewSteps.PublishAsync),
        // GitHub #217: the PR explainer deck after verify (off by default: not in the default graph; on demand from the run page).
        [Deck.ReviewDeckSteps.Step] = new(new(ReviewNodeKind.Completion, [],
            new(ReviewChainFamily.Completion, ReviewCompletionSettings.DefaultChain), RequiredSteps: [CollateFindings]), Deck.ReviewDeckSteps.DeckAsync),
        ["RouteAfterRound"] = new(new(ReviewNodeKind.Code, ["bot-round-limit", "findings", "clean"]), ReviewDecideSteps.RouteAsync),
        ["NeedsHumanApproval"] = new(new(ReviewNodeKind.Code, ["yes", "no"]), ReviewDecideSteps.NeedsHumanApprovalAsync),
        ["BotApprove"] = new(new(ReviewNodeKind.Code, []), ReviewDecideSteps.BotApproveAsync),
        ["RecordBaseDrift"] = new(new(ReviewNodeKind.Code, []), ReviewDecideSteps.RecordBaseDriftAsync),
        ["CheckBaseMoved"] = new(new(ReviewNodeKind.Code, ["unchanged", "moved", "behind"]), ReviewBranchSteps.CheckBaseMovedAsync),
        ["BaseDriftCheck"] = new(new(ReviewNodeKind.Decision, ["affected", "unaffected"], Decision), ReviewBranchSteps.BaseDriftAsync),
        ["UpdateBranch"] = new(new(ReviewNodeKind.Code, ["approved", "open"]), ReviewBranchSteps.UpdateBranchAsync),
        ["Merge"] = new(new(ReviewNodeKind.Code, []), ReviewBranchSteps.MergeAsync),
    };

    public static IReadOnlyCollection<string> Names => Steps.Keys;

    public static Registration? Find(string? name) => name is null ? null : Steps.GetValueOrDefault(name);

    public static Registration? Control(ReviewNodeKind kind) => ControlSteps.GetValueOrDefault(kind);

    public static Registration? Resolve(WorkflowNode node) => Control(node.Kind) ?? Find(node.Run);

    public static string ChainName(WorkflowNode node) => Steps[node.Run!].Contract.Chain!.Resolve(node).Value;

    /// <summary>
    /// GitHub #165: the chain <paramref name="node"/> (a step or a control node) runs under a run's own overrides: the run's chain
    /// for the step's family when set, else the step's own.
    /// </summary>
    public static string ChainName(WorkflowNode node, ReviewRunOverrides? overrides)
    {
        var chain = (Resolve(node) ?? throw new InvalidOperationException($"Node '{node.Id}' has no step.")).Contract.Chain!;
        var resolved = chain.Resolve(node).Value;
        return overrides is null ? resolved : overrides.ChainFor(chain.Family == ReviewChainFamily.Decision, resolved);
    }
}
