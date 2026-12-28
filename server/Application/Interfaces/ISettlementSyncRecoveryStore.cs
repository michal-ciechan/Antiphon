using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public sealed record DueSettlementSyncDebt(AgentTaskSyncDebt Debt, List<AgentTaskLanding> Landings);

public interface ISettlementSyncPublicationReader
{
    Task<HashSet<Guid>> FindPublishedAsync(IReadOnlyList<DueSettlementSyncDebt> due, TimeProvider clock, CancellationToken ct);
}

/// <summary>Detached settlement debt and task reads, with revision-fenced debt writes.</summary>
public interface ISettlementSyncRecoveryStore
{
    bool HasPendingChanges { get; }
    Task<List<DueSettlementSyncDebt>> ListDueAsync(DateTime now, CancellationToken ct);
    Task<AgentTaskSyncDebt?> FindDebtAsync(Guid id, CancellationToken ct);
    Task<AgentTaskSyncDebt> GetDebtAsync(Guid id, CancellationToken ct);
    Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct);
    Task<bool> HasRetirementAsync(Guid taskId, int attempt, CancellationToken ct);
    Task<int> PaceClaimAsync(AgentTaskSyncDebt debt, DateTime next, DateTime due, CancellationToken ct);
    Task<int> BeginAttemptAsync(AgentTaskSyncDebt debt, DateTime next, DateTime now, CancellationToken ct);
    Task<int> SaveResultAsync(AgentTaskSyncDebt debt, AgentTaskSyncDebtState state, string reason,
        DateTime? next, DateTime? readyAt, string? confirmed, DateTime now, CancellationToken ct);
    Task<int> MarkTerminalAsync(AgentTaskSyncDebt debt, AgentTaskSyncDebtState state, string reason,
        DateTime? next, DateTime now, CancellationToken ct);
    Task<int> RescheduleHeldAsync(Guid id, long revision, DateTime recheck, DateTime due, CancellationToken ct);
    Task<int> MarkExhaustedReadyAsync(Guid id, long revision, string sourceSha, DateTime due, CancellationToken ct);
}
