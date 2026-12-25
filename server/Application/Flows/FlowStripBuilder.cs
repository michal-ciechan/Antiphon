using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Flows;

/// <summary>A recorded architecture review as the strip reads it.</summary>
public sealed record FlowArchitectureFact(string StageId, string Reviewer, string Decision, string Actor, DateTime At, string? PlanRevision, string? Summary);

/// <summary>
/// What a change has done so far, gathered from its card, the agent task that builds it, its PR and review run, and its architecture
/// reviews. The strip is computed from this alone, so every surface shows the same strip for the same change.
/// </summary>
public sealed record FlowChangeState(
    CardStatus? CardStatus,
    AgentTaskStatus? BuildTask,
    bool HasPr,
    bool Merged,
    bool Closed,
    ReviewRunStatus? RunStatus,
    ReviewStage? RunStage,
    int OpenFindings,
    string? GateWaitingOn,
    IReadOnlyList<FlowArchitectureFact> Architecture,
    FlowScreensFact? Screens = null,
    IReadOnlyList<FlowEnvironmentFact>? Environments = null)
{
    public static readonly FlowChangeState Nothing = new(null, null, false, false, false, null, null, 0, null, []);
}

/// <summary>GitHub #238: the PR's newest screens run, for the UI stage's detail (it never changes the stage's state).</summary>
public sealed record FlowScreensFact(string Status, int Stories, int Changed, int Flagged, string? Reason)
{
    /// <summary>"3 of 5 screens changed, 1 flagged control", "screens capturing", "screens failed: ...", or the skip reason.</summary>
    public string Describe() => Status switch
    {
        "done" when Stories == 0 => "no story affected",
        "done" => $"{Changed} of {Stories} {(Stories == 1 ? "story" : "stories")} changed on screen"
            + (Flagged > 0 ? $", {Flagged} flagged control{(Flagged == 1 ? "" : "s")}" : ""),
        "queued" or "running" => "screens capturing",
        "failed" => $"screens failed ({Reason ?? "see the change page"})",
        _ => $"no screens ({Reason ?? "skipped"})",
    };
}

/// <summary>Who reviewed architecture: a person, the agent (D6), or the rule when no model was available.</summary>
public static class ArchitectureReviewers
{
    public const string Person = "person";
    public const string Agent = "agent";
    public const string Rules = "rules";
}

public static class ArchitectureDecisions
{
    public const string Approved = "approved";
    public const string ChangesRequested = "changes-requested";

    public static bool IsKnown(string? decision) => decision is Approved or ChangesRequested;
}

/// <summary>
/// GitHub #239: where a merged change is in one environment stage: done (deployed, or the lane passed), current (deploying), waiting
/// (a promotion waits on its approvers), failed (the deploy or a check failed, health regressed, or it was rolled back).
/// </summary>
public sealed record FlowEnvironmentFact(string StageId, string State, string? Detail, string? WaitingOn = null);

/// <summary>
/// GitHub #237: a change's strip. Each stage is done, current, waiting on a person, failed, skipped (its <c>when</c> did not match) or not
/// reached. Stages are read by review kind (architecture, UI, code) or by their usual ids (<c>shape</c>, <c>build</c>, <c>merge</c>); any
/// other stage counts as passed once a later stage has started. GitHub #239: environment stages come from the change's reaches.
/// </summary>
public static class FlowStripBuilder
{
    private static readonly HashSet<string> ShapeIds = new(StringComparer.Ordinal) { "shape", "plan", "design", "spec", "shaping" };
    private static readonly HashSet<string> BuildIds = new(StringComparer.Ordinal) { "build", "implement", "develop", "code-change", "work" };
    private static readonly HashSet<string> MergeIds = new(StringComparer.Ordinal) { "merge", "merged", "land" };

    public static FlowStripDto Build(FlowDefinition flow, string source, string reason, bool unsure, FlowFacts facts, FlowChangeState state,
        IReadOnlyList<string>? problems = null)
    {
        var stages = new List<FlowStageDto?>();
        var generic = new List<int>();
        foreach (var stage in flow.Stages)
        {
            if (stage.When is { } when && !when.IsEmpty)
            {
                var (matched, why) = FlowRules.Evaluate(when, facts);
                if (!matched)
                {
                    stages.Add(Stage(stage, FlowStageStates.Skipped, $"when: {why}"));
                    continue;
                }
            }

            var known = Known(stage, facts, state);
            if (known is null)
                generic.Add(stages.Count);
            stages.Add(known);
        }

        // A stage Antiphon cannot see yet counts as passed once a later one has started.
        foreach (var index in generic)
        {
            var stage = flow.Stages[index];
            var later = stages.Skip(index + 1).OfType<FlowStageDto>()
                .Any(s => s.State is FlowStageStates.Done or FlowStageStates.Current or FlowStageStates.Waiting or FlowStageStates.Failed);
            stages[index] = later
                ? Stage(stage, FlowStageStates.Done, "passed (a later stage has started)")
                : Stage(stage, FlowStageStates.NotReached, null);
        }

        var list = stages.OfType<FlowStageDto>().ToList();
        var current = list.FirstOrDefault(s => FlowStageStates.IsPosition(s.State));
        return new FlowStripDto(flow.Name, flow.Revision, flow.Layer, source, reason, unsure, list)
        {
            Current = current?.Id,
            WaitingOnPerson = current?.State == FlowStageStates.Waiting,
            Problems = problems ?? [],
        };
    }

    /// <summary>
    /// The architecture stage's gate: whether its <c>require-person</c> rule matches this change (D6), and why. A stage with no rule
    /// never needs a person.
    /// </summary>
    public static (bool RequirePerson, string Why) RequirePerson(FlowStage stage, FlowFacts facts)
    {
        if (stage.RequirePerson is not { IsEmpty: false } rule)
            return (false, "no require-person rule");
        var (matched, why) = FlowRules.Evaluate(rule, facts);
        return (matched, matched ? why : $"require-person matched {why}");
    }

    private static FlowStageDto? Known(FlowStage stage, FlowFacts facts, FlowChangeState state)
    {
        if (EnvironmentSpecs.IsEnvironment(stage))
        {
            // GitHub #239: an environment stage is what the change's reach says, never "passed" by a later stage.
            if (state.Environments?.FirstOrDefault(e => e.StageId == stage.Id) is { } fact)
                return Stage(stage, fact.State, fact.Detail, fact.WaitingOn);
            return Stage(stage, FlowStageStates.NotReached, state.Merged ? "not here yet" : "after merge");
        }

        switch (stage.Review)
        {
            case FlowReviewKinds.Architecture:
                return Architecture(stage, facts, state);
            case FlowReviewKinds.Ui:
            {
                // D7: shown, never blocks (never waiting or failed). GitHub #238: the screens run only adds to the detail.
                var screens = state.Screens is { } s ? s.Describe() + "; " : "";
                var looked = state.Architecture.Where(a => a.StageId == stage.Id && a.Reviewer == ArchitectureReviewers.Person).MaxBy(a => a.At);
                if (looked is not null)
                    return Stage(stage, FlowStageStates.Done, looked.Decision == ArchitectureDecisions.Approved
                        ? $"advisory: {screens}looked at by {looked.Actor}"
                        : $"advisory: {screens}{looked.Actor} suggested changes ({looked.Summary ?? "see the change page"}); never blocks the merge");
                return state.HasPr || state.Merged
                    ? Stage(stage, FlowStageStates.Done, $"advisory: {screens}never blocks the merge")
                    : Stage(stage, FlowStageStates.NotReached, "advisory: never blocks the merge");
            }
            case FlowReviewKinds.Code:
                return Code(stage, state);
        }

        if (ShapeIds.Contains(stage.Id))
        {
            if (state.HasPr || state.Merged || state.BuildTask is not null || state.CardStatus is not (null or CardStatus.Backlog))
                return Stage(stage, FlowStageStates.Done, null);
            return state.CardStatus is CardStatus.Backlog ? Stage(stage, FlowStageStates.Current, "the card is in the backlog") : Stage(stage, FlowStageStates.Done, null);
        }

        if (BuildIds.Contains(stage.Id))
        {
            if (state.HasPr || state.Merged)
                return Stage(stage, FlowStageStates.Done, "the pull request is open");
            return state.BuildTask switch
            {
                AgentTaskStatus.Blocked => Stage(stage, FlowStageStates.Waiting, "the building agent asked a question", "a person"),
                AgentTaskStatus.Failed => Stage(stage, FlowStageStates.Failed, "the building agent failed"),
                AgentTaskStatus.Queued or AgentTaskStatus.Dispatched or AgentTaskStatus.Working => Stage(stage, FlowStageStates.Current, "an agent is building it"),
                _ when state.CardStatus is CardStatus.InProgress or CardStatus.Review => Stage(stage, FlowStageStates.Current, "the card is in progress"),
                _ when state.CardStatus is CardStatus.NeedsDecision => Stage(stage, FlowStageStates.Waiting, "the card needs a decision", "a person"),
                _ => Stage(stage, FlowStageStates.NotReached, null),
            };
        }

        if (MergeIds.Contains(stage.Id))
        {
            if (state.Merged)
                return Stage(stage, FlowStageStates.Done, "merged");
            if (state.Closed)
                return Stage(stage, FlowStageStates.Failed, "closed without merging");
            return state.RunStatus is ReviewRunStatus.Approved or ReviewRunStatus.AwaitingMerge
                ? Stage(stage, FlowStageStates.Current, "ready to merge")
                : Stage(stage, FlowStageStates.NotReached, null);
        }

        return null;
    }

    private static FlowStageDto Architecture(FlowStage stage, FlowFacts facts, FlowChangeState state)
    {
        var reviews = state.Architecture.Where(a => string.Equals(a.StageId, stage.Id, StringComparison.Ordinal)).OrderByDescending(a => a.At).ToList();
        var person = reviews.FirstOrDefault(a => a.Reviewer == ArchitectureReviewers.Person);
        if (person is not null)
        {
            var at = person.PlanRevision is { Length: > 0 } rev ? $" at plan revision {rev[..Math.Min(10, rev.Length)]}" : "";
            return person.Decision == ArchitectureDecisions.Approved
                ? Stage(stage, FlowStageStates.Done, $"approved by {person.Actor}{at}")
                : Stage(stage, FlowStageStates.Failed, $"changes requested by {person.Actor}{at}");
        }

        var (requirePerson, why) = RequirePerson(stage, facts);
        if (requirePerson)
            return Stage(stage, FlowStageStates.Waiting, $"a person approves: {why}", Approvers(stage.Approvers));
        var recorded = reviews.FirstOrDefault();
        if (recorded is null)
            return state.HasPr || state.Merged || state.BuildTask is not null || state.CardStatus is not (null or CardStatus.Backlog)
                ? Stage(stage, FlowStageStates.Current, "the agent architecture review is being recorded")
                : Stage(stage, FlowStageStates.NotReached, null);
        var by = recorded.Reviewer == ArchitectureReviewers.Agent ? "agent architecture review" : "recorded by rule (no model read the plan)";
        // The agent's concerns do not fail the change: they hand the decision to a person.
        return recorded.Decision == ArchitectureDecisions.Approved
            ? Stage(stage, FlowStageStates.Done, $"{by}: {recorded.Summary ?? "within the repo's rules"}")
            : Stage(stage, FlowStageStates.Waiting, $"{by} raised concerns, so a person decides: {recorded.Summary ?? "see the change page"}",
                Approvers(stage.Approvers));
    }

    private static FlowStageDto Code(FlowStage stage, FlowChangeState state)
    {
        if (state.Merged)
            return Stage(stage, FlowStageStates.Done, "merged");
        if (!state.HasPr)
            return Stage(stage, FlowStageStates.NotReached, null);
        return state.RunStatus switch
        {
            null => Stage(stage, FlowStageStates.Current, "the review has not started"),
            ReviewRunStatus.Queued or ReviewRunStatus.Running => Stage(stage, FlowStageStates.Current, state.RunStage is { } s ? $"review {s}" : "reviewing"),
            ReviewRunStatus.AwaitingFixes => Stage(stage, FlowStageStates.Failed,
                state.OpenFindings == 1 ? "1 open finding" : $"{state.OpenFindings} open findings"),
            ReviewRunStatus.AtGate => Stage(stage, FlowStageStates.Waiting, "at a review gate", state.GateWaitingOn ?? "a reviewer"),
            // GitHub #282: clean, waiting for the PR's required status checks before the bot approves.
            ReviewRunStatus.AwaitingChecks => Stage(stage, FlowStageStates.Waiting, "waiting for the required checks", "CI"),
            ReviewRunStatus.Approved or ReviewRunStatus.AwaitingMerge or ReviewRunStatus.Merged => Stage(stage, FlowStageStates.Done, "approved"),
            ReviewRunStatus.Closed => Stage(stage, FlowStageStates.Failed, "the review was closed"),
            ReviewRunStatus.SkippedBudget => Stage(stage, FlowStageStates.Skipped, "the review was skipped (budget)"),
            _ => Stage(stage, FlowStageStates.Failed, "the review failed"),
        };
    }

    public static string? Approvers(FlowApprovers? approvers) =>
        approvers is null || approvers.IsEmpty ? "a person" : string.Join(", ", approvers.Teams.Select(t => $"team {t}").Concat(approvers.Users.Select(u => $"@{u}")));

    private static FlowStageDto Stage(FlowStage stage, string state, string? detail, string? waitingOn = null) =>
        new(stage.Id, stage.Label, stage.Review, state, stage.Advisory, detail, state == FlowStageStates.Waiting ? waitingOn : null);
}
