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
public sealed class Phase9OperatorShutdownStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Starting_sessions_and_their_dispatched_tasks_are_read_untracked_and_counted_distinct()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var starting = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Starting, At);
        starting.RunnerId = "server2";
        starting.RunnerStoreId = Guid.NewGuid();
        starting.RunnerCwd = "/w";
        var bare = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Starting, At);
        var running = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var first = Phase9Rows.Task(At, starting.Id, status: AgentTaskStatus.Dispatched);
        var second = Phase9Rows.Task(At, starting.Id, status: AgentTaskStatus.Dispatched);
        var working = Phase9Rows.Task(At, bare.Id, status: AgentTaskStatus.Working);
        var elsewhere = Phase9Rows.Task(At, running.Id, status: AgentTaskStatus.Dispatched);
        db.AddRange(starting, bare, running, first, second, working, elsewhere);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new OperatorShutdownStore(db);

        (await store.ListStartingSessionIdsAsync(default)).Order().ShouldBe(new[] { starting.Id, bare.Id }.Order());
        (await store.ListStartingSessionsAsync(default)).OrderBy(s => s.Id)
            .ShouldBe(new[] { new StartingSession(starting.Id, "server2"), new StartingSession(bare.Id, null) }.OrderBy(s => s.Id));
        (await store.CountDispatchedSessionsAsync([starting.Id, bare.Id], default)).ShouldBe(1);
        (await store.ListDispatchedLaunchesAsync([starting.Id, bare.Id], default)).OrderBy(l => l.TaskId)
            .ShouldBe(new[] { new DispatchedLaunch(first.Id, starting.Id), new DispatchedLaunch(second.Id, starting.Id) }.OrderBy(l => l.TaskId));
        db.ChangeTracker.Entries().ShouldBeEmpty();

        store.AddEvent(new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = first.Id, Type = AgentTaskEventType.Warning, Detail = "d", At = At });
        await db.SaveChangesAsync();
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == first.Id)).ShouldBe(1);
    }
}
