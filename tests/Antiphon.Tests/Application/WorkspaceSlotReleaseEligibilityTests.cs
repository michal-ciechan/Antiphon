using Antiphon.Server.Application.Dtos;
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
    [Arguments("sync-debt-held")]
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
        if (mode is "sync-debt-pending" or "sync-debt-held")
            store.Debts.Insert(new AgentTaskSyncDebt
            {
                Id = Guid.NewGuid(), TaskId = task.Id,
                State = mode == "sync-debt-held" ? AgentTaskSyncDebtState.Held : AgentTaskSyncDebtState.Pending,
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
    /// CARD-2451. A Held <c>settlement_sync_episode_changed</c> debt is never fast-forwarded or re-observed, so it
    /// does not keep a finished task's slot leased (Succeeded and Canceled, the two shapes found on server2). Every
    /// other open debt still does: Pending, the re-observed <c>settlement_sync_attempts_exhausted</c> and the other
    /// Held reasons, each beside the same episode-changed row so the exemption is per row, not per task.
    /// </summary>
    [Test]
    [Arguments("succeeded", null, true)]
    [Arguments("canceled", null, true)]
    [Arguments("succeeded", "Pending:runner_sync_lease_busy", false)]
    [Arguments("canceled", "Held:settlement_sync_attempts_exhausted", false)]
    [Arguments("succeeded", "Held:runner_sync_dirty", false)]
    public async Task C2451_HeldEpisodeChangedDebtDoesNotHoldTheSlot(string status, string? other, bool eligible)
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
        store.Debts.Insert(new AgentTaskSyncDebt
        {
            Id = Guid.NewGuid(), TaskId = task.Id, State = AgentTaskSyncDebtState.Held,
            ReasonCode = RemoteSettlementSyncReasons.SettlementSyncEpisodeChanged,
        });
        if (other is not null)
        {
            var parts = other.Split(':');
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

        public Task<List<OpenSyncDebt>> ListOpenDebtsAsync(Guid taskId, CancellationToken ct) =>
            Task.FromResult(Debts.Snapshot().Where(d => d.TaskId == taskId && d.State is AgentTaskSyncDebtState.Pending or AgentTaskSyncDebtState.Held)
                .Select(d => new OpenSyncDebt(d.State, d.ReasonCode)).ToList());

        public Task<bool> HasFollowUpAsync(Guid taskId, AgentTaskStatus[] statuses, CancellationToken ct) =>
            Task.FromResult(Tasks.Any(t => t.FollowUpOfTaskId == taskId && statuses.Contains(t.Status)));

        public Task<List<AgentTask>> ListOwedAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTaskStatus?> ReadStatusAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SlotReleaseHistory?> ReadHistoryAsync(AgentTask task, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasWarningAsync(Guid taskId, string prefix, CancellationToken ct) => throw new NotSupportedException();
        public void AddEvent(AgentTaskEvent taskEvent) => throw new NotSupportedException();
    }
}
