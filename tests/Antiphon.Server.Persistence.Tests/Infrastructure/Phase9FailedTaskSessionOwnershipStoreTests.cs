using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9FailedTaskSessionOwnershipStoreTests
{
    [Test]
    public async Task Session_and_agent_binding_reads_project_the_ownership_facts_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var agent = new Agent
        {
            Id = Guid.NewGuid(), Name = "ownership", Slug = "ownership", WorkingDirectory = "/w", Details = "phase9",
            CreatedAt = now, UpdatedAt = now,
        };
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        var other = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        db.Agents.Add(agent);
        db.AgentSessions.AddRange(session, other);
        var onSession = Phase9Rows.Task(now, sessionId: session.Id, status: AgentTaskStatus.Failed);
        onSession.AgentId = agent.Id;
        var onAgentOnly = Phase9Rows.Task(now.AddMinutes(1), status: AgentTaskStatus.Queued);
        onAgentOnly.AgentId = agent.Id;
        onAgentOnly.DispatchedAt = null;
        var elsewhere = Phase9Rows.Task(now, sessionId: other.Id);
        db.AgentTasks.AddRange(onSession, onAgentOnly, elsewhere);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new FailedTaskSessionOwnershipStore(db);

        (await store.ListTasksOnSessionsAsync([session.Id], default)).ShouldBe(
            [new FailedTaskBindingRow(onSession.Id, agent.Id, session.Id, AgentTaskStatus.Failed, now, now)]);
        (await store.ListTasksOnAgentsAsync([agent.Id], default)).OrderBy(r => r.CreatedAt).ShouldBe(
        [
            new FailedTaskBindingRow(onSession.Id, agent.Id, session.Id, AgentTaskStatus.Failed, now, now),
            new FailedTaskBindingRow(onAgentOnly.Id, agent.Id, null, AgentTaskStatus.Queued, now.AddMinutes(1), null),
        ]);
        (await store.ListTasksOnSessionsAsync([Guid.NewGuid()], default)).ShouldBeEmpty();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
