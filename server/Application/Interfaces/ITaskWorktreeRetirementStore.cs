using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface ITaskWorktreeRetirementStore
{
    Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct);

    Task<TaskWorktreeRetirement?> FindActiveForUpdateAsync(Guid taskId, int attempt, CancellationToken ct);

    Task<TaskWorktreeRetirement?> FindReleaseAsync(Guid taskId, Guid retirementId, CancellationToken ct);

    Task<WorktreeResidueRun?> FindRunAsync(Guid runId, CancellationToken ct);

    Task<int> CountCandidatesAsync(Guid runId, CancellationToken ct);

    Task<IReadOnlyList<WorktreeResidueRunCandidate>> ReadCandidatesAsync(Guid runId, int skip, int limit, CancellationToken ct);

    Task<TaskWorktreeRetirement?> ReadActiveAsync(Guid taskId, int attempt, CancellationToken ct);

    Task<AgentTask?> ReadTaskAsync(Guid taskId, CancellationToken ct);

    Task<TaskWorktreeRetirement> RefreshReleaseAsync(TaskWorktreeRetirement retirement, CancellationToken ct);

    Task<bool> HasCompletedRemovalAsync(Guid retirementId, Guid durableIntent, Guid durableAttempt, bool branchRemoved, CancellationToken ct);

    Task<bool> HasFollowUpAsync(Guid taskId, AgentTaskStatus[] statuses, CancellationToken ct);

    Task<WorktreeResidueCandidateCursor?> ReadCursorAsync(string key, CancellationToken ct);

    Task<string?> ReadRunnerIdAsync(Guid taskId, CancellationToken ct);

    Task<AgentTask?> RefreshTaskAsync(Guid taskId, CancellationToken ct);

    Task<TaskWorktreeRetirementAttempt?> FindLatestAttemptAsync(Guid retirementId, CancellationToken ct);

    Task<IReadOnlyList<RetirementWorkspaceOwner>> ListWorkspaceOwnersAsync(CancellationToken ct);

    Task<bool> HasRecoveryDebtAsync(Guid taskId, CancellationToken ct);

    void AddRelease(TaskWorktreeRetirement row);

    void DetachRelease(TaskWorktreeRetirement row);

    void AddAttempt(TaskWorktreeRetirementAttempt attempt);
}

public sealed record RetirementWorkspaceOwner(Guid Id, string? WorktreePath, string? WorktreeBranch);
