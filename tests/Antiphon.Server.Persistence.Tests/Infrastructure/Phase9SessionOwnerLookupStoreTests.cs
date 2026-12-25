using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9SessionOwnerLookupStoreTests
{
    [Test]
    public async Task Standing_pointer_and_newest_task_agent_that_still_exists()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = DateTime.UnixEpoch.AddDays(1);
        var standingSession = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        var taskSession = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        var standing = Agent("standing");
        standing.PersistentSessionId = standingSession.Id.ToString("D");
        var older = Agent("older");
        var newer = Agent("newer");
        db.AgentSessions.AddRange(standingSession, taskSession);
        db.Agents.AddRange(standing, older, newer);
        db.AgentTasks.AddRange(
            Ran(older.Id, taskSession.Id, at.AddMinutes(1), dispatched: true),
            Ran(newer.Id, taskSession.Id, at.AddMinutes(5), dispatched: false),
            Ran(Guid.NewGuid(), taskSession.Id, at.AddMinutes(9), dispatched: true));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new SessionOwnerLookupStore(db);
        (await store.FindStandingOwnerAsync(standingSession.Id, default)).ShouldBe(standing.Id);
        (await store.FindStandingOwnerAsync(taskSession.Id, default)).ShouldBeNull();
        (await store.FindNewestExistingTaskAgentAsync(taskSession.Id, default))
            .ShouldBe(newer.Id, "the deleted agent's newer task is skipped; creation time stands in for dispatch");
        (await store.FindNewestExistingTaskAgentAsync(standingSession.Id, default)).ShouldBeNull();
    }

    private static Agent Agent(string name) => new()
    {
        Id = Guid.NewGuid(), Name = name + Guid.NewGuid().ToString("N")[..6], Slug = name + Guid.NewGuid().ToString("N")[..6],
    };

    private static AgentTask Ran(Guid agentId, Guid sessionId, DateTime at, bool dispatched)
    {
        var task = Phase9Rows.Task(at, sessionId);
        task.AgentId = agentId;
        task.DispatchedAt = dispatched ? at : null;
        return task;
    }
}
