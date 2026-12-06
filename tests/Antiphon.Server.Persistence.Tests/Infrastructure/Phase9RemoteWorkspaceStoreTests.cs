using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9RemoteWorkspaceStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Preparation_binding_and_slot_decision_reads_filter_order_and_track_as_before()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = Phase9Rows.Task(At);
        var other = Phase9Rows.Task(At);
        db.AgentTasks.AddRange(task, other);
        TaskWorktreeMirrorBinding Binding(Guid taskId, int attempt, string storeId, DateTime created) => new()
        {
            Id = Guid.NewGuid(), TaskId = taskId, Attempt = attempt, PreparationId = Guid.NewGuid(), BindingId = Guid.NewGuid(), RunnerId = "server2",
            RunnerStoreId = storeId, RepositoryIdentity = "repo", SourceFullRef = "refs/heads/b", CreationBaselineSha = "abc",
            CreatedAt = created,
        };
        var newer = Binding(task.Id, 1, "store-a", At.AddMinutes(1));
        var older = Binding(task.Id, 1, "store-a", At);
        var otherStore = Binding(task.Id, 1, "store-b", At.AddMinutes(-5));
        var otherAttempt = Binding(task.Id, 2, "store-a", At.AddMinutes(-5));
        var store = new RemoteWorkspaceStore(db);
        foreach (var row in new[] { newer, older, otherStore, otherAttempt })
            store.AddMirrorBinding(row);
        AgentTaskEvent Event(Guid taskId, AgentTaskEventType type, string detail, DateTime at) => new()
        {
            Id = Guid.NewGuid(), AgentTaskId = taskId, Type = type, Detail = detail, At = at,
        };
        var preparation = "preparation=" + older.PreparationId.ToString("D");
        store.AddEvent(Event(task.Id, AgentTaskEventType.WorkspaceSlotDecision, "workspace_slot_decision: cleared " + preparation, At.AddMinutes(2)));
        store.AddEvent(Event(task.Id, AgentTaskEventType.WorkspaceSlotDecision, "workspace_slot_decision: slot " + preparation + " reason=r", At));
        store.AddEvent(Event(task.Id, AgentTaskEventType.Held, "held " + preparation, At));
        store.AddEvent(Event(other.Id, AgentTaskEventType.WorkspaceSlotDecision, "workspace_slot_decision: slot " + preparation, At));
        store.AddEvent(Event(task.Id, AgentTaskEventType.WorkspaceSlotDecision, "workspace_slot_decision: slot preparation=other", At));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        (await store.FindPreparationAsync(task.Id, 1, "server2", "store-a", default))!.Id.ShouldBe(older.Id);
        (await store.FindPreparationAsync(task.Id, 3, "server2", "store-a", default)).ShouldBeNull();
        var events = await store.ListSlotDecisionEventsAsync(task.Id, preparation, default);
        events.Select(e => e.At).ShouldBe([At, At.AddMinutes(2)]);
        events[0].Detail.ShouldEndWith("reason=r");
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var tracked = await store.FindBindingByPreparationAsync(newer.PreparationId, default);
        tracked!.Id.ShouldBe(newer.Id);
        db.Entry(tracked).State.ShouldBe(EntityState.Unchanged);
        (await store.FindBindingByPreparationAsync(Guid.NewGuid(), default)).ShouldBeNull();
    }

    [Test]
    public async Task The_task_lock_holds_the_row_until_the_transaction_ends()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = Phase9Rows.Task(At);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();

        await using var transaction = await db.Database.BeginTransactionAsync();
        await new RemoteWorkspaceStore(db).LockTaskAsync(task.Id, default);

        await using var rival = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await using (var rivalTransaction = await rival.Database.BeginTransactionAsync())
        {
            var refused = await Should.ThrowAsync<PostgresException>(() => rival.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT \"Id\" FROM \"AgentTasks\" WHERE \"Id\" = {task.Id} FOR UPDATE NOWAIT"));
            refused.SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);
        }

        await transaction.CommitAsync();
        await using var after = await rival.Database.BeginTransactionAsync();
        await rival.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT \"Id\" FROM \"AgentTasks\" WHERE \"Id\" = {task.Id} FOR UPDATE NOWAIT");
    }
}
