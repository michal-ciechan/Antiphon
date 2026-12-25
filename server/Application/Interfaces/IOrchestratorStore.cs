using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IOrchestratorStore
{
    Task<List<OpenRunningTask>> ReadOpenTasksAsync(CancellationToken ct);
    Task<Dictionary<Guid, RunningTaskCard>> ReadTaskCardsAsync(List<Guid> cardIds, CancellationToken ct);
    Task<List<OrchestratorTaskLink>> ReadTaskLinksAsync(List<Guid> rootIds, CancellationToken ct);
    Task<List<AgentSession>> ReadActiveSessionsAsync(List<Guid> sessionIds, SessionStatus[] activeStatuses, CancellationToken ct);
    Task<List<RetrySchedule>> ReadRetryQueueAsync(DateTime now, CancellationToken ct);
    Task<List<OrchestratorRetryTask>> ReadRetryTasksAsync(CancellationToken ct);
    Task<OrchestratorUsageSum> GetCombinedUsageAsync(CancellationToken ct);
    Task<Card?> FindUnclaimedCardAsync(Guid cardId, CancellationToken ct);
    Task<List<Card>> ReadClaimedCardsAsync(CancellationToken ct);
    Task<List<DispatchCandidate>> ReadEligibleCandidatesAsync(DateTime utcNow, SessionStatus[] activeStatuses, CancellationToken ct);
    Task<Dictionary<Guid, int>> CountActiveSessionsByBoardAsync(SessionStatus[] activeStatuses, CancellationToken ct);
    Task<Dictionary<Guid, int>> CountActiveSessionsByColumnAsync(SessionStatus[] activeStatuses, CancellationToken ct);
    Task<Agent?> FindAgentAsync(Guid assignedAgentId, CancellationToken ct);
    Task<int> ReconcileRuntimeAsync(Guid ownerId, DateTime startedAt, SessionStatus expectedStatus, SessionStatus outcome, DateTime endedAt, DateTime utcNow, string? failureReason, CancellationToken ct);
    Task<RunAttempt?> FindActiveAttemptAsync(Guid ownerId, CancellationToken ct);
    void AddSession(AgentSession session);
    Task<bool> SaveClaimAsync(CancellationToken ct);
    Task<List<Card>> ReadOtherQueuedCardsAsync(Guid agentId, Guid cardId, CancellationToken ct);
    Task<RetrySchedule> GetOrCreateRetryScheduleAsync(Guid cardId, CancellationToken ct);
}

public sealed record OpenRunningTask(
    Guid Id,
    string Title,
    AgentTaskRole Role,
    AgentTaskStatus Status,
    AgentTaskKind Kind,
    Guid RootTaskId,
    Guid? ParentTaskId,
    string? AgentName,
    Guid? CardId,
    long TokensIn,
    long TokensOut,
    decimal CostUsd,
    Guid AgentSessionId);

public sealed record RunningTaskCard(
    Guid Id,
    string Identifier,
    string Title,
    Guid BoardId,
    string BoardName,
    TrackerKind TrackerKind,
    string? ProjectPath);

public sealed record DispatchCandidate(
    Guid CardId,
    string Identifier,
    string Title,
    string Description,
    CardImportance Importance,
    CardUrgency Urgency,
    DateTime? DueAt,
    int? Position,
    DateTime CreatedAt,
    Guid BoardId,
    int BoardMaxConcurrentSessions,
    Guid BoardColumnId,
    int? ColumnMaxConcurrentSessions,
    Guid ConcurrencyToken,
    Guid? AssignedAgentId,
    Guid? WorkflowDefinitionId,
    string? WorkflowContent);

public sealed record OrchestratorTaskLink(Guid Id, Guid? ParentTaskId);

public sealed record OrchestratorRetryTask(
    Guid Id, string Title, int Attempt, int MaxAttempts, string? FailureReason, Guid? CardId,
    string? CardIdentifier, string? CardTitle, Guid? BoardId, string? BoardName);

public sealed record OrchestratorUsageSum(long TokensIn, long TokensOut, decimal CostUsd)
{
    public static OrchestratorUsageSum Zero { get; } = new(0, 0, 0);

    public OrchestratorUsageSum Add(OrchestratorUsageSum other) =>
    new(TokensIn + other.TokensIn, TokensOut + other.TokensOut, CostUsd + other.CostUsd);
}
