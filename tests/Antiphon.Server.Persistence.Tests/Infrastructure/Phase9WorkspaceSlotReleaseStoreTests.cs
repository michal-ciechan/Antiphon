using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9WorkspaceSlotReleaseStoreTests
{
    [Test]
    public async Task Reads_owed_tasks_custody_and_the_warning_prefix_for_the_current_attempt()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = DateTime.UtcNow.Date;
        var taskId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        const string prefix = "workspace_slot_release_stuck: slot ws-02 generation 3 task attempt 2 ";
        db.AddRange(
            new AgentTask
            {
                Id = taskId, RootTaskId = taskId, Status = AgentTaskStatus.Failed, CreatedAt = now, CompletedAt = now,
                AgentSessionId = sessionId, RunnerId = "runner", RemoteWorkspaceSlotId = "ws-02",
                RemoteWorkspaceSlotGeneration = 3, Attempt = 2,
            },
            new AgentSession { Id = sessionId, Status = SessionStatus.Running, CreatedAt = now, StartedAt = now, LastSeenAt = now },
            new AgentTask
            {
                Id = childId, RootTaskId = childId, FollowUpOfTaskId = taskId, Status = AgentTaskStatus.Queued, CreatedAt = now,
            },
            new AgentTaskSyncDebt
            {
                Id = Guid.NewGuid(), TaskId = taskId, Attempt = 2, SettlementEventId = Guid.NewGuid(),
                State = AgentTaskSyncDebtState.Held, ReasonCode = "settlement_sync_episode_changed", CreatedAt = now, UpdatedAt = now,
            },
            new AgentTaskSyncDebt
            {
                Id = Guid.NewGuid(), TaskId = taskId, Attempt = 1, SettlementEventId = Guid.NewGuid(),
                State = AgentTaskSyncDebtState.Pending, CreatedAt = now, UpdatedAt = now,
            },
            new AgentTaskSyncDebt
            {
                Id = Guid.NewGuid(), TaskId = taskId, Attempt = 3, SettlementEventId = Guid.NewGuid(),
                State = AgentTaskSyncDebtState.Ready, CreatedAt = now, UpdatedAt = now,
            },
            new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = taskId, Type = AgentTaskEventType.Warning,
                Detail = prefix + "is unknown", At = now,
            },
            new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = taskId, Type = AgentTaskEventType.Warning,
                Detail = prefix.Replace("attempt 2", "attempt 1", StringComparison.Ordinal) + "is unknown", At = now,
            });
        await db.SaveChangesAsync();

        var store = new WorkspaceSlotReleaseStore(db);
        (await store.ListOwedAsync(default)).Select(task => task.Id).ShouldBe([taskId]);
        (await store.ReadStatusAsync(taskId, default)).ShouldBe(AgentTaskStatus.Failed);
        (await store.SessionHoldsSeatAsync(sessionId, default)).ShouldBeTrue();
        // CARD-2451: the open (Pending or Held) debts with their reasons; Ready is paid and not read.
        (await store.ListOpenDebtsAsync(taskId, default)).OrderBy(debt => debt.State).ShouldBe(
            [new OpenSyncDebt(AgentTaskSyncDebtState.Pending, "runner_sync_lease_busy"),
             new OpenSyncDebt(AgentTaskSyncDebtState.Held, "settlement_sync_episode_changed")]);
        (await store.HasFollowUpAsync(taskId, [AgentTaskStatus.Queued], default)).ShouldBeTrue();
        (await store.HasWarningAsync(taskId, prefix, default)).ShouldBeTrue();
        (await store.CountWarningsAsync(taskId, prefix, default)).ShouldBe(1);
    }
}
