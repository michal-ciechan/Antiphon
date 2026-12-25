using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CommitRecoveryObligationsStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Event_reads_filter_by_task_and_type_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var a = Phase9Rows.Task(At);
        var b = Phase9Rows.Task(At);
        var c = Phase9Rows.Task(At);
        db.AgentTasks.AddRange(a, b, c);
        var rows = new Dictionary<string, AgentTaskEvent>();
        void Event(string name, AgentTask task, AgentTaskEventType type) => db.AgentTaskEvents.Add(rows[name] = new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = type, Detail = name, At = At,
        });
        Event("a-committed", a, AgentTaskEventType.Committed);
        Event("a-started", a, AgentTaskEventType.CommitRecoveryStarted);
        Event("a-not-needed", a, AgentTaskEventType.CommitRecoveryNotNeeded);
        Event("a-abandoned", a, AgentTaskEventType.CommitRecoveryAbandoned);
        Event("a-check", a, AgentTaskEventType.Check);
        Event("b-started", b, AgentTaskEventType.CommitRecoveryStarted);
        Event("c-started", c, AgentTaskEventType.CommitRecoveryStarted);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new CommitRecoveryObligationsStore(db);

        (await store.ListRelevantEventsAsync(a.Id, default)).Select(e => e.Detail).Order()
            .ShouldBe(["a-abandoned", "a-committed", "a-not-needed", "a-started"]);
        (await store.ListRelevantEventsAsync([a.Id, b.Id], default)).Select(e => e.Detail).Order()
            .ShouldBe(["a-abandoned", "a-committed", "a-not-needed", "a-started", "b-started"]);
        (await store.ListRelevantEventsAsync([], default)).ShouldBeEmpty();
        (await store.ListStartsAndAbandonmentsAsync(a.Id, default)).Select(e => e.Detail).Order()
            .ShouldBe(["a-abandoned", "a-started"]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
