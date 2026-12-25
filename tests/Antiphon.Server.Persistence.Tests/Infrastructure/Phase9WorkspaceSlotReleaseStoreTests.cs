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
        AgentTaskSyncDebt Episode(int attempt, AgentTaskSyncDebtState state) => new()
        {
            Id = Guid.NewGuid(), TaskId = taskId, Attempt = attempt, SettlementEventId = Guid.NewGuid(),
            RunnerId = "runner", RepositoryPath = "/desktop/repo", WorktreePath = "/desktop/tree-" + attempt,
            RemoteWorktreePath = "/work/worktrees/ws-02-d" + (attempt + 1),
            FullRef = "refs/heads/feat/card-task-" + taskId.ToString("N")[..8],
            BaselineSha = new string('a', 40), SourceSha = new string((char)('b' + attempt), 40),
            DesktopBeforeSha = new string('b', 40), EndpointFingerprint = new string('e', 64),
            WorkspaceSnapshotJson = attempt == 1 ? null : "{\"Version\":1}",
            State = state, ReasonCode = state == AgentTaskSyncDebtState.Held
                ? "settlement_sync_episode_changed" : "runner_sync_lease_busy",
            Revision = attempt + 9, Attempts = attempt + 1, NextAttemptAt = now.AddMinutes(attempt),
            CreatedAt = now.AddHours(-1), UpdatedAt = now,
        };
        var pending = Episode(1, AgentTaskSyncDebtState.Pending);
        var held = Episode(2, AgentTaskSyncDebtState.Held);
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
            held, pending, Episode(3, AgentTaskSyncDebtState.Ready),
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
        db.ChangeTracker.Clear();

        var store = new WorkspaceSlotReleaseStore(db);
        (await store.ListOwedAsync(default)).Select(task => task.Id).ShouldBe([taskId]);
        (await store.ReadStatusAsync(taskId, default)).ShouldBe(AgentTaskStatus.Failed);
        (await store.SessionHoldsSeatAsync(sessionId, default)).ShouldBeTrue();
        var open = (await store.ListOpenDebtsAsync(taskId, default)).OrderBy(d => d.Attempt).ToArray();
        open.Select(d => d.Attempt).ShouldBe([1, 2]);
        db.ChangeTracker.Entries<AgentTaskSyncDebt>().ShouldBeEmpty();
        foreach (var (actual, expected) in open.Zip(new[] { pending, held }))
        {
            actual.Id.ShouldBe(expected.Id);
            actual.TaskId.ShouldBe(taskId);
            actual.SettlementEventId.ShouldBe(expected.SettlementEventId);
            actual.RunnerId.ShouldBe(expected.RunnerId);
            actual.RemoteWorktreePath.ShouldBe(expected.RemoteWorktreePath);
            actual.RepositoryPath.ShouldBe(expected.RepositoryPath);
            actual.WorktreePath.ShouldBe(expected.WorktreePath);
            actual.FullRef.ShouldBe(expected.FullRef);
            actual.EndpointFingerprint.ShouldBe(expected.EndpointFingerprint);
            actual.SourceSha.ShouldBe(expected.SourceSha);
            actual.BaselineSha.ShouldBe(expected.BaselineSha);
            actual.DesktopBeforeSha.ShouldBe(expected.DesktopBeforeSha);
            actual.WorkspaceSnapshotJson.ShouldBe(expected.WorkspaceSnapshotJson);
            actual.State.ShouldBe(expected.State);
            actual.ReasonCode.ShouldBe(expected.ReasonCode);
            actual.Revision.ShouldBe(expected.Revision);
            actual.Attempts.ShouldBe(expected.Attempts);
            actual.NextAttemptAt.ShouldBe(expected.NextAttemptAt);
            actual.CreatedAt.ShouldBe(expected.CreatedAt);
            actual.UpdatedAt.ShouldBe(expected.UpdatedAt);
            actual.ConfirmedSha.ShouldBeNull();
            actual.SourceReadyAt.ShouldBeNull();
        }
        (await store.HasFollowUpAsync(taskId, [AgentTaskStatus.Queued], default)).ShouldBeTrue();
        (await store.HasWarningAsync(taskId, prefix, default)).ShouldBeTrue();
        (await store.CountWarningsAsync(taskId, prefix, default)).ShouldBe(1);
    }
}
