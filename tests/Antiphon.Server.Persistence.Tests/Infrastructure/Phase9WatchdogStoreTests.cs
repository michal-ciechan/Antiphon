using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9WatchdogStoreTests
{
    [Test]
    public async Task Scan_reads_only_active_live_sessions_and_at_most_two_bound_working_tasks()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var reader = new AppDbContext(options);
        var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
        var starting = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Starting, now);
        var running = Phase9Rows.Session(AgentKind.Grok, SessionStatus.Running, now.AddMinutes(-1));
        var stopping = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopping, now);
        var notLive = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        writer.AgentSessions.AddRange(starting, running, stopping, notLive);
        await writer.SaveChangesAsync();
        var bound = new[] { AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Working }
            .Select(status => Bound(running.Id, status)).ToArray();
        writer.AgentTasks.AddRange(bound);
        writer.AgentTasks.AddRange(Bound(running.Id, AgentTaskStatus.Blocked), Bound(starting.Id, AgentTaskStatus.Queued));
        await writer.SaveChangesAsync();
        var store = new WatchdogStore(reader);

        var active = await store.ListActiveSessionsAsync([starting.Id, running.Id, stopping.Id], default);

        active.ShouldBe(new[]
        {
            new WatchdogActiveSession(starting.Id, AgentKind.ClaudeCode, starting.StartedAt),
            new WatchdogActiveSession(running.Id, AgentKind.Grok, running.StartedAt),
        }, ignoreOrder: true);
        var ids = await store.ListBoundWorkingTaskIdsAsync(running.Id, default);
        ids.Count.ShouldBe(2, "the scan only needs to know whether exactly one task is bound");
        ids.ShouldAllBe(id => bound.Any(t => t.Id == id));
        (await store.ListBoundWorkingTaskIdsAsync(starting.Id, default)).ShouldBeEmpty();
        reader.ChangeTracker.Entries().ShouldBeEmpty("both reads are untracked");

        Antiphon.Server.Domain.Entities.AgentTask Bound(Guid sessionId, AgentTaskStatus status)
        {
            var task = Phase9Rows.Task(now, sessionId: sessionId, status: status);
            task.CompletedAt = null;
            return task;
        }
    }
}
