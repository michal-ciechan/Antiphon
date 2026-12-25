using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class WorkspaceSlotReleaseEligibilityTests
{
    [Test]
    [Arguments("not-terminal")]
    [Arguments("seat-occupied")]
    [Arguments("sync-debt-pending")]
    [Arguments("live-follow-up")]
    public async Task RefusesToReleaseWhileCustodyIsHeld(string mode)
    {
        var database = new InMemoryDatabase();
        var unitOfWork = database.OpenUnitOfWork();
        var store = new CustodyStore(database);
        var task = new AgentTask
        {
            Id = Guid.NewGuid(), AgentSessionId = Guid.NewGuid(), RunnerId = "runner",
            RemoteWorkspaceSlotId = "ws-02", RemoteWorkspaceSlotGeneration = 3,
            RemoteWorktreePath = "/work/worktrees/ws-02",
            Status = mode == "not-terminal" ? AgentTaskStatus.Blocked : AgentTaskStatus.Succeeded,
        };
        store.Tasks.Insert(task);
        store.Sessions.Insert(new AgentSession
        {
            Id = task.AgentSessionId.Value,
            Status = mode == "seat-occupied" ? SessionStatus.Running : SessionStatus.Stopped,
        });
        if (mode == "sync-debt-pending")
            store.Debts.Insert(new AgentTaskSyncDebt
            {
                Id = Guid.NewGuid(), TaskId = task.Id, State = AgentTaskSyncDebtState.Pending,
            });
        if (mode == "live-follow-up")
            store.Tasks.Insert(new AgentTask
            {
                Id = Guid.NewGuid(), FollowUpOfTaskId = task.Id, Status = AgentTaskStatus.Queued,
            });

        var service = new WorkspaceSlotReleaseService(store, unitOfWork, remote: null!, TimeProvider.System,
            NullLogger<WorkspaceSlotReleaseService>.Instance);
        (await service.EligibleAsync(task, default)).ShouldBeFalse();
        store.Tasks.FirstOrDefault(row => row.Id == task.Id)!.RemoteWorktreePath.ShouldBe("/work/worktrees/ws-02");
    }

    /// <summary>
    /// CARD-2451. Only a Pending debt keeps a finished task's workspace slot leased (Succeeded and Canceled, the two
    /// shapes found on server2). No Held reason does: no Held recovery reads the runner slot, the exhausted recheck
    /// reads the desktop HEAD only, and the runner's release still quarantines unpushed work. <paramref name="debts"/>
    /// is a <c>;</c>-separated list of <c>State:reason</c> rows inserted in order; the last case puts its Pending row
    /// after a Held row so every row is consulted, not only the first.
    /// </summary>
    [Test]
    [Arguments("succeeded", "Held:settlement_sync_episode_changed", true)]
    [Arguments("canceled", "Held:settlement_sync_source_changed", true)]
    [Arguments("succeeded", "Held:settlement_sync_attempts_exhausted", true)]
    [Arguments("canceled", "Held:runner_sync_dirty", true)]
    [Arguments("succeeded", "Held:runner_branch_not_pushed;Held:settlement_sync_episode_changed", true)]
    [Arguments("canceled", "Held:runner_sync_dirty;Pending:runner_sync_lease_busy", false)]
    public async Task C2451_OnlyAPendingDebtHoldsTheSlot(string status, string debts, bool eligible)
    {
        var database = new InMemoryDatabase();
        var unitOfWork = database.OpenUnitOfWork();
        var store = new CustodyStore(database);
        var task = new AgentTask
        {
            Id = Guid.NewGuid(), AgentSessionId = Guid.NewGuid(), RunnerId = "runner",
            RemoteWorkspaceSlotId = "ws-01", RemoteWorkspaceSlotGeneration = 4,
            RemoteWorktreePath = "/work/worktrees/ws-01",
            Status = status == "canceled" ? AgentTaskStatus.Canceled : AgentTaskStatus.Succeeded,
        };
        store.Tasks.Insert(task);
        store.Sessions.Insert(new AgentSession { Id = task.AgentSessionId.Value, Status = SessionStatus.Stopped });
        foreach (var row in debts.Split(';'))
        {
            var parts = row.Split(':', 2);
            store.Debts.Insert(new AgentTaskSyncDebt
            {
                Id = Guid.NewGuid(), TaskId = task.Id, State = Enum.Parse<AgentTaskSyncDebtState>(parts[0]), ReasonCode = parts[1],
            });
        }

        var service = new WorkspaceSlotReleaseService(store, unitOfWork, remote: null!, TimeProvider.System,
            NullLogger<WorkspaceSlotReleaseService>.Instance);
        (await service.EligibleAsync(task, default)).ShouldBe(eligible);
    }

    private sealed class CustodyStore(InMemoryDatabase database) : IWorkspaceSlotReleaseStore
    {
        public InMemoryRows<AgentTask> Tasks { get; } = database.Table(new InMemoryRows<AgentTask>(t => t.Id), t => t.Id);
        public InMemoryRows<AgentSession> Sessions { get; } = database.Table(new InMemoryRows<AgentSession>(s => s.Id), s => s.Id);
        public InMemoryRows<AgentTaskSyncDebt> Debts { get; } = database.Table(new InMemoryRows<AgentTaskSyncDebt>(d => d.Id), d => d.Id);

        public Task<bool> SessionHoldsSeatAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(Sessions.Any(s => s.Id == sessionId && s.Status is not (SessionStatus.Stopped or SessionStatus.Failed)));

        public Task<List<AgentTaskSyncDebt>> ListOpenDebtsAsync(Guid taskId, CancellationToken ct) =>
            Task.FromResult(Debts.Snapshot().Where(d => d.TaskId == taskId && d.State is AgentTaskSyncDebtState.Pending or AgentTaskSyncDebtState.Held)
                .ToList());

        public Task<bool> HasFollowUpAsync(Guid taskId, AgentTaskStatus[] statuses, CancellationToken ct) =>
            Task.FromResult(Tasks.Any(t => t.FollowUpOfTaskId == taskId && statuses.Contains(t.Status)));

        public Task<List<AgentTask>> ListOwedAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTaskStatus?> ReadStatusAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SlotReleaseHistory?> ReadHistoryAsync(AgentTask task, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasWarningAsync(Guid taskId, string prefix, CancellationToken ct) => throw new NotSupportedException();
        public void AddEvent(AgentTaskEvent taskEvent) => throw new NotSupportedException();
        public Task<bool> StampReleasedAsync(AgentTask task, DateTime at, string? retiredPath, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<bool> ClaimDirectReleaseAsync(AgentTask task, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> RearmReleasedAsync(AgentTask task, string pendingPath, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> RearmStampedAsync(AgentTask task, string pendingPath, CancellationToken ct) => throw new NotSupportedException();
    }
}
