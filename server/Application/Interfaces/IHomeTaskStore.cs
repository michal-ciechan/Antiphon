using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the four untracked reads behind <c>HomeTaskService</c> (<c>GET /api/home/tasks</c>).
/// </summary>
public interface IHomeTaskStore
{
    /// <summary>Unarchived cards that are open, or Done or Canceled and completed at or after <paramref name="doneSince"/>.</summary>
    Task<List<HomeTaskCardRow>> ListCardsAsync(DateTime doneSince, CancellationToken ct);

    /// <summary>Every non-specialist task bound to a card.</summary>
    Task<List<HomeTaskBoundRow>> ListBoundTasksAsync(CancellationToken ct);

    /// <summary>The agents whose persistent session id is one of <paramref name="sessionKeys"/> ("D" format).</summary>
    Task<List<HomeTaskOwnerAgentRow>> ListOwnerAgentsAsync(string[] sessionKeys, CancellationToken ct);

    /// <summary>Non-specialist unbound tasks that are open, or terminal and completed at or after <paramref name="doneSince"/>.</summary>
    Task<List<HomeTaskUnboundRow>> ListUnboundTasksAsync(DateTime doneSince, CancellationToken ct);
}

public sealed record HomeTaskCardRow(
    Guid Id,
    string Identifier,
    string Title,
    string? TerminalReason,
    CardStatus Status,
    CardImportance Importance,
    CardUrgency Urgency,
    DateTime? DueAt,
    DateTime? UrgentSince,
    int? Position,
    Guid BoardId,
    Guid? OwnerSessionId,
    CardWorkflowRunStatus? WorkflowRunStatus,
    string? StageName,
    string? ProjectPath,
    string? AssignedAgentDirectory,
    string? WorktreePath,
    DateTime CreatedAt,
    DateTime? StartedAt,
    DateTime UpdatedAt,
    DateTime? CompletedAt,
    RequiredPlatform RequiredPlatform);

public sealed record HomeTaskBoundRow(
    Guid CardId,
    Guid TaskId,
    AgentTaskRole Role,
    AgentTaskStatus Status,
    AgentKind AgentKind,
    AgentModelLevel ModelLevel,
    Guid? AgentId,
    string? AgentName,
    Guid? AgentSessionId,
    decimal CostUsd,
    DateTime? DispatchedAt,
    DateTime? CompletedAt,
    DateTime CreatedAt,
    string? RepoPath,
    string WorkingDirectory,
    RequiredPlatform RequiredPlatform,
    string? RunnerId,
    string? ObservedPlatform,
    DesktopWorkspaceKind DesktopWorkspaceKind);

public sealed record HomeTaskOwnerAgentRow(Guid Id, string? PersistentSessionId);

public sealed record HomeTaskUnboundRow(
    Guid Id,
    string Title,
    AgentTaskStatus Status,
    AgentTaskRole Role,
    AgentKind AgentKind,
    AgentModelLevel ModelLevel,
    AgentModelLevel? EscalatedFrom,
    decimal CostUsd,
    Guid? AgentId,
    string? AgentName,
    Guid? AgentSessionId,
    DateTime? ReadAt,
    string? DeliverablePath,
    string? DeliverableRef,
    string WorkingDirectory,
    string? RepoPath,
    string? WorktreePath,
    DateTime CreatedAt,
    DateTime? DispatchedAt,
    DateTime? CompletedAt,
    RequiredPlatform RequiredPlatform,
    string? RunnerId,
    string? ObservedPlatform,
    DesktopWorkspaceKind DesktopWorkspaceKind);
