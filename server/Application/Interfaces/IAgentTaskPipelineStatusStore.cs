using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the read-only snapshot reads behind <c>AgentTaskPipelineStatusService</c>.
/// Every read is untracked (the two host counts never materialise rows), and each keeps the parameter names the
/// service's queries captured.
/// </summary>
public interface IAgentTaskPipelineStatusStore
{
    /// <summary>The runner catalogue's occupancy reads over the same context.</summary>
    ISessionRunnerCatalogueStore Catalogue { get; }

    Task<bool> ProjectExistsAsync(Guid projectId, CancellationToken ct);

    /// <summary>Non-specialist Queued, Dispatched, Working or Blocked tasks, projected in SQL.</summary>
    Task<List<AgentTaskPipelineTaskRow>> ListOpenTasksAsync(CancellationToken ct);

    /// <summary>
    /// Pipeline-stage tasks in any status whose card can still have a ready stage: not archived, done, canceled or waiting for
    /// a decision. Nine of ten stage tasks belong to finished cards (CARD-2940).
    /// </summary>
    Task<List<AgentTaskPipelineTaskRow>> ListStagesOfOpenCardsAsync(CancellationToken ct);

    /// <summary>The projects of all card-bound stage tasks and of their cards' boards, finished cards included.</summary>
    Task<List<Guid>> ListStageProjectIdsAsync(CancellationToken ct);

    Task<Dictionary<Guid, AgentTaskPipelineCardRow>> LoadCardsAsync(List<Guid> cardIds, CancellationToken ct);

    /// <summary>The Investigate backlog selection (PipelineBacklogSelection), its rows mapped one to one.</summary>
    Task<AgentTaskPipelineBacklog> SelectBacklogAsync(PipelineScope scope, DateTime asOf, CancellationToken ct);

    Task<Dictionary<Guid, Guid>> LoadBoardProjectsAsync(List<Guid> boardIds, CancellationToken ct);

    /// <summary>Uncleared pins whose NotAfter has not passed, untracked.</summary>
    Task<List<RoutingPin>> ListActivePinsAsync(DateTime asOf, CancellationToken ct);

    /// <summary>Created, Starting, Running or Stopping sessions on the runner.</summary>
    Task<int> CountLiveSessionsAsync(string host, CancellationToken ct);

    /// <summary>Queued tasks bound to the runner with a remote worktree and no session yet.</summary>
    Task<int> CountPendingLaunchesAsync(string host, CancellationToken ct);

    /// <summary>The tasks' Held and Dispatched events, unordered.</summary>
    Task<List<AgentTaskPipelineHoldEventRow>> ListHoldEventsAsync(List<Guid> ids, CancellationToken ct);

    /// <summary>Pending Running land requests joined to their task.</summary>
    Task<List<AgentTaskPipelineRunningLandRow>> ListRunningLandsAsync(CancellationToken ct);

    Task<Dictionary<Guid, string>> LoadTitlesAsync(List<Guid> distinct, CancellationToken ct);

    /// <summary>Succeeded or Blocked worktree siblings on the cards with a pending land request.</summary>
    Task<List<AgentTaskPipelineSiblingLandRow>> ListSiblingLandsAsync(List<Guid> cardIds, CancellationToken ct);

    /// <summary>The time of the latest transcript entry of each session that has one.</summary>
    Task<List<AgentTaskPipelineActivityRow>> ListActivityAsync(List<Guid> sessionIds, CancellationToken ct);
}

public sealed record AgentTaskPipelineTaskRow(
    Guid Id,
    string Title,
    AgentTaskRole Role,
    AgentTaskStatus Status,
    Guid? CardId,
    string? AgentName,
    AgentKind AgentKind,
    AgentModelLevel ModelLevel,
    DateTime CreatedAt,
    DateTime? DispatchedAt,
    DateTime? CompletedAt,
    Guid? AgentSessionId,
    string WorkingDirectory,
    string? RepoPath,
    string? Scope,
    WorkspaceMode Workspace,
    string? WorktreeBranch,
    string? DeliverablePath,
    string? DeliverableRef,
    TaskComplexity? Complexity = null,
    string? FailureReason = null,
    PipelineHandoffKind? NextStage = null,
    string? NextHandoff = null,
    Guid? RoutingPinId = null,
    string? RunnerId = null,
    bool CapacityWaitRetained = false,
    Guid? ProjectId = null,
    string? RemoteWorktreePath = null);

public sealed record AgentTaskPipelineCardRow(
    Guid Id, Guid BoardId, string Identifier, string Title, CardStatus Status,
    DateTime? ArchivedAt, CardImportance Importance, CardUrgency Urgency,
    DateTime? DueAt, int? Position, DateTime CreatedAt);

public sealed record AgentTaskPipelineHoldEventRow(
    Guid AgentTaskId, DateTime At, Guid Id, AgentTaskEventType Type, string? Detail);

public sealed record AgentTaskPipelineRunningLandRow(
    Guid Id, string? RepoPath, string WorkingDirectory, DateTime? StartedAt);

public sealed record AgentTaskPipelineSiblingLandRow(Guid Id, string Title, Guid CardId, DateTime LandRequestedAt);

public sealed record AgentTaskPipelineActivityRow(Guid AgentSessionId, DateTime Last);

public sealed record AgentTaskPipelineBacklogRow(
    Guid Id, Guid BoardId, string Identifier, string Title, CardImportance Importance, CardUrgency Urgency,
    DateTime? DueAt, int? Position, DateTime CreatedAt, string LabelsJson);

public sealed record AgentTaskPipelineBacklog(
    IReadOnlyList<AgentTaskPipelineBacklogRow> Candidates,
    IReadOnlyList<AgentTaskPipelineBacklogRow> Held,
    IReadOnlyDictionary<Guid, IReadOnlyList<string>> OpenBlockers,
    IReadOnlyCollection<Guid> BoardIds);
