using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9RemoteControlModalWatchStoreTests
{
    [Test]
    public async Task Live_sessions_are_the_listed_starting_running_and_stopping_rows_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = new DateTime(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);
        var starting = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Starting, at);
        var running = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        var stopping = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopping, at);
        var stopped = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, at);
        var unlisted = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        db.AgentSessions.AddRange(starting, running, stopping, stopped, unlisted);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var rows = await new RemoteControlModalWatchStore(db).ListLiveSessionsAsync(
            [starting.Id, running.Id, stopping.Id, stopped.Id, Guid.NewGuid()], default);

        rows.Select(s => s.Id).OrderBy(id => id).ShouldBe(new[] { starting.Id, running.Id, stopping.Id }.OrderBy(id => id));
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
