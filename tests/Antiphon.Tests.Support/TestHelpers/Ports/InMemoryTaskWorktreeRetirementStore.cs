using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>The releases of one in-memory unit of work. What a release decision does not read throws.</summary>
internal sealed class InMemoryTaskWorktreeRetirementStore : ITaskWorktreeRetirementStore
{
    private readonly InMemoryRows<AgentTask> _tasks;
    private readonly InMemoryRows<TaskWorktreeRetirement> _releases;
    private readonly List<TaskWorktreeRetirement> _pending = [];

    public InMemoryTaskWorktreeRetirementStore(InMemoryUnitOfWork work, InMemoryRows<AgentTask> tasks)
    {
        _tasks = tasks;
        _releases = work.Database.Table(new InMemoryRows<TaskWorktreeRetirement>(row => row.Id), row => row.Id);
        work.Participate(() =>
        {
            foreach (var release in _pending) _releases.Insert(release);
            _pending.Clear();
        }, _pending.Clear);
    }

    public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) =>
        Task.FromResult(_tasks.FirstOrDefault(task => task.Id == taskId));

    public Task<AgentTask?> ReadTaskAsync(Guid taskId, CancellationToken ct) => FindTaskAsync(taskId, ct);

    public Task<TaskWorktreeRetirement?> FindActiveForUpdateAsync(Guid taskId, int attempt, CancellationToken ct) =>
        Task.FromResult(_releases.FirstOrDefault(row => row.TaskId == taskId && row.TaskAttempt == attempt && row.Active));

    public Task<IReadOnlyList<RetirementWorkspaceOwner>> ListWorkspaceOwnersAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<RetirementWorkspaceOwner>>(_tasks.Snapshot()
            .Where(task => task.WorktreePath is not null)
            .Select(task => new RetirementWorkspaceOwner(task.Id, task.WorktreePath, task.WorktreeBranch))
            .ToList());

    public Task<bool> HasRecoveryDebtAsync(Guid taskId, CancellationToken ct) => Task.FromResult(false);

    public void AddRelease(TaskWorktreeRetirement row) => _pending.Add(row);

    public Task<TaskWorktreeRetirement?> FindReleaseAsync(Guid taskId, Guid retirementId, CancellationToken ct) => throw new NotSupportedException();

    public Task<WorktreeResidueRun?> FindRunAsync(Guid runId, CancellationToken ct) => throw new NotSupportedException();

    public Task<int> CountCandidatesAsync(Guid runId, CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<WorktreeResidueRunCandidate>> ReadCandidatesAsync(Guid runId, int skip, int limit, CancellationToken ct) => throw new NotSupportedException();

    public Task<TaskWorktreeRetirement?> ReadActiveAsync(Guid taskId, int attempt, CancellationToken ct) => throw new NotSupportedException();

    public Task<TaskWorktreeRetirement> RefreshReleaseAsync(TaskWorktreeRetirement retirement, CancellationToken ct) => Task.FromResult(retirement);

    public Task<bool> HasCompletedRemovalAsync(Guid retirementId, Guid durableIntent, Guid durableAttempt, bool branchRemoved, CancellationToken ct) => throw new NotSupportedException();

    public Task<bool> HasFollowUpAsync(Guid taskId, AgentTaskStatus[] statuses, CancellationToken ct) =>
        Task.FromResult(_tasks.Snapshot().Any(t => t.FollowUpOfTaskId == taskId && statuses.Contains(t.Status)));

    public Task<WorktreeResidueCandidateCursor?> ReadCursorAsync(string key, CancellationToken ct) => Task.FromResult<WorktreeResidueCandidateCursor?>(null);

    public Task<string?> ReadRunnerIdAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();

    public Task<AgentTask?> RefreshTaskAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();

    public Task<TaskWorktreeRetirementAttempt?> FindLatestAttemptAsync(Guid retirementId, CancellationToken ct) => Task.FromResult<TaskWorktreeRetirementAttempt?>(null);

    public void DetachRelease(TaskWorktreeRetirement row) => throw new NotSupportedException();

    public void AddAttempt(TaskWorktreeRetirementAttempt attempt) { }
}

/// <summary>For a decision that must not ask where a task runs.</summary>
internal sealed class UnusedWorkspaceContext : ITaskWorkspaceContextReader
{
    public Task<TaskWorkspaceContext> ResolveAsync(AgentTask task, CancellationToken ct) => throw new NotSupportedException();

    public Task<TaskWorkspaceContext> RequireRemoteExecutionAsync(AgentTask task, CancellationToken ct) => throw new NotSupportedException();
}
