using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9TaskProviderWaitStoreTests
{
    [Test]
    public async Task Binding_reads_find_the_task_and_session_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = DateTime.UnixEpoch.AddDays(1);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        var task = Phase9Rows.Task(at, session.Id, status: AgentTaskStatus.Working);
        db.AgentSessions.Add(session);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new TaskProviderWaitStore(db);
        (await store.FindTaskAsync(task.Id, default)).ShouldNotBeNull().AgentSessionId.ShouldBe(session.Id);
        (await store.FindSessionAsync(session.Id, default)).ShouldNotBeNull().StartedAt.ShouldBe(at);
        (await store.FindTaskAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.FindSessionAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
