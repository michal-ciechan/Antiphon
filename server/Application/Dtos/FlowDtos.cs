namespace Antiphon.Server.Application.Dtos;

/// <summary>GitHub #237: a stage's place on a change's strip.</summary>
public static class FlowStageStates
{
    public const string Done = "done";
    public const string Current = "current";

    /// <summary>Waiting on a person (an approval, a gate, an agent's question).</summary>
    public const string Waiting = "waiting";

    public const string Failed = "failed";

    /// <summary>The stage's <c>when</c> did not match this change.</summary>
    public const string Skipped = "skipped";

    public const string NotReached = "not-reached";

    public static readonly IReadOnlyList<string> All = [Done, Current, Waiting, Failed, Skipped, NotReached];

    /// <summary>The states a change's position (its current stage) can be in.</summary>
    public static bool IsPosition(string state) => state is Current or Waiting or Failed;
}

/// <summary>One stage of the strip: its state, whether it is advisory (UI, D7), what the state rests on and who it waits on.</summary>
public sealed record FlowStageDto(string Id, string Label, string? Review, string State, bool Advisory, string? Detail, string? WaitingOn);

/// <summary>
/// GitHub #237: a change's flow as a strip. The same object is shown on the team home, the change page, the review run page and the
/// card. <see cref="Current"/> is the first stage that is current, waiting or failed (null when every stage is done or skipped).
/// </summary>
public sealed record FlowStripDto(string Flow, string Revision, string Layer, string Source, string Reason, bool Unsure, IReadOnlyList<FlowStageDto> Stages)
{
    public string? Current { get; init; }
    public bool WaitingOnPerson { get; init; }

    /// <summary>Flow files that did not validate when this change was classified (shown, never ignored).</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];
}

/// <summary>A recorded architecture review (D6): a person's approval, or the agent's (or the rule's) review that let the change proceed.</summary>
public sealed record ArchitectureReviewDto(Guid Id, string StageId, string Reviewer, string Actor, string Decision, bool RequirePerson, string Reason,
    string? Summary, string? PlanPath, string? PlanRevision, DateTime CreatedAt);

/// <summary>How a change got its flow, and every flow it could have.</summary>
public sealed record ChangeFlowDto(Guid Id, string Repo, int? PrNumber, Guid? CardId, string Flow, string Layer, string Location, string Revision,
    string Source, string Reason, bool Unsure, IReadOnlyList<string> Flows, IReadOnlyList<string> Problems, DateTime ClassifiedAt);

/// <summary>
/// GitHub #237: the change page (<c>/changes/...</c>): one change (a PR, a card, or a card and the PR it built) with its strip on top,
/// how its flow was chosen, its architecture reviews and where its parts live.
/// </summary>
public sealed record ChangeViewDto(
    string Title,
    string? Repo,
    int? PrNumber,
    string? Url,
    Guid? CardId,
    string? CardIdentifier,
    Guid? RunId,
    Guid? TaskId,
    string? OwnerLogin,
    FlowStripDto? Strip,
    ChangeFlowDto? Flow,
    IReadOnlyList<ArchitectureReviewDto> Architecture,
    ArchitectureGateDto? ArchitectureGate,
    string? PlanPath);

/// <summary>The architecture stage as it stands: whether a person must approve, why, who may, and whether the viewer can.</summary>
public sealed record ArchitectureGateDto(string StageId, bool RequirePerson, string Why, IReadOnlyList<string> ApproverTeams, IReadOnlyList<string> ApproverUsers,
    bool ViewerCanApprove, string State);

/// <summary>A person's architecture decision on a change (D6). <see cref="PlanRevision"/> pins the plan commit read.</summary>
public sealed record ArchitectureDecisionRequest(string? Repo, int? PrNumber, Guid? CardId, string Decision, string? Note, string? PlanPath, string? PlanRevision,
    string? PlanRoot, string? StageId = null);

/// <summary>Sets a card's flow (the card field) or clears it (null) so the classifier picks again.</summary>
public sealed record SetChangeFlowRequest(Guid? CardId, string? Repo, int? PrNumber, string? Flow);

/// <summary>GitHub #237: one stage's counts in the Team flow pane.</summary>
public sealed record TeamFlowStageDto(string Id, string Label, string? Review, int Count, int WaitingOnPerson, int Failed);

public sealed record TeamFlowFlowDto(string Flow, int Changes, IReadOnlyList<TeamFlowStageDto> Stages);

/// <summary>
/// GitHub #237: the Team flow pane: active changes counted per flow stage (where each one is now), with those waiting on a person
/// counted apart. <see cref="Repos"/> and <see cref="Teams"/> are the filter choices.
/// </summary>
public sealed record TeamFlowDto(string Lens, string? Team, string? Repo, IReadOnlyList<TeamFlowFlowDto> Flows, int Changes, int WaitingOnPerson,
    IReadOnlyList<string> Repos, IReadOnlyList<string> Teams, DateTime GeneratedAt);

/// <summary>GitHub #237: the flows a repo has now, layer by layer, with every problem (the flows page and validation errors).</summary>
public sealed record FlowCatalogDto(string Repo, string? Sha, string DefaultFlow, IReadOnlyList<FlowSummaryDto> Flows, IReadOnlyList<string> Problems,
    IReadOnlyList<FlowLayerDto> Layers);

public sealed record FlowSummaryDto(string Name, bool Default, string? Description, string Layer, string Location, string Revision,
    IReadOnlyList<FlowStageSummaryDto> Stages);

public sealed record FlowStageSummaryDto(string Id, string Label, string? Review, bool Advisory, string? When, string? RequirePerson, string? Approvers, string? Sla);

public sealed record FlowLayerDto(string Layer, string Location, string? Sha, int Files);

/// <summary>GitHub #237: a comment on one section of a plan (architecture iteration).</summary>
public sealed record PlanCommentDto(Guid Id, string File, string Section, string? Revision, string Body, string Author, string State, Guid? TaskId,
    DateTime CreatedAt);

public sealed record AddPlanCommentRequest(string? Path, string File, string Section, string Body, string? Revision);

/// <summary>Sends the plan's open comments to an agent, which revises the plan and commits it.</summary>
public sealed record SendPlanCommentsRequest(string? Path, string File, string? Note);

public sealed record SendPlanCommentsResultDto(Guid TaskId, int Comments, string Mode);

/// <summary>One commit that changed a plan file: a revision.</summary>
public sealed record PlanRevisionDto(string Sha, string Author, DateTime At, string Subject);

public sealed record PlanDiffDto(string File, string From, string To, string Diff);
