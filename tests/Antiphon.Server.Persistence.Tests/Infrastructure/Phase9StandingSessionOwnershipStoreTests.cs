using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9StandingSessionOwnershipStoreTests
{
    [Test]
    public async Task Evidence_reads_skip_pool_agents_and_other_incident_kinds_and_are_distinct()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = DateTime.UnixEpoch.AddDays(1);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, at);
        var other = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, at);
        var standing = Agent("standing", isPool: false);
        standing.PersistentSessionId = session.Id.ToString("D");
        var pool = Agent("pool", isPool: true);
        pool.PersistentSessionId = session.Id.ToString("D");
        var second = Agent("second", isPool: false);
        db.AgentSessions.AddRange(session, other);
        db.Agents.AddRange(standing, pool, second);
        db.AgentTasks.AddRange(
            Ran(standing.Id, session.Id, at), Ran(standing.Id, session.Id, at),
            Ran(pool.Id, session.Id, at), Ran(second.Id, other.Id, at));
        db.AgentIncidents.AddRange(
            Incident(second.Id, session.Id, AgentIncidentKind.Crash, at),
            Incident(second.Id, session.Id, AgentIncidentKind.Recovered, at),
            Incident(standing.Id, session.Id, AgentIncidentKind.RestartScheduled, at),
            Incident(pool.Id, session.Id, AgentIncidentKind.Crash, at),
            Incident(standing.Id, other.Id, AgentIncidentKind.Crash, at),
            Incident(second.Id, session.Id, AgentIncidentKind.SubscriptionUsagePollDegraded, at));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new StandingSessionOwnershipStore(db);
        (await store.ListPointersAsync(session.Id.ToString("D"), default))
            .OrderBy(p => p.IsPoolDelegate).ShouldBe([new(standing.Id, false), new(pool.Id, true)]);
        (await store.ListExecutionOwnersAsync(session.Id, default)).ShouldBe([standing.Id]);
        (await store.ListLifecycleIncidentOwnersAsync(session.Id, default))
            .OrderBy(id => id == standing.Id).ShouldBe([second.Id, standing.Id]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static Agent Agent(string name, bool isPool) => new()
    {
        Id = Guid.NewGuid(), Name = name + Guid.NewGuid().ToString("N")[..6], Slug = name + Guid.NewGuid().ToString("N")[..6],
        IsPoolDelegate = isPool,
    };

    private static AgentTask Ran(Guid agentId, Guid sessionId, DateTime at)
    {
        var task = Phase9Rows.Task(at, sessionId);
        task.AgentId = agentId;
        return task;
    }

    private static AgentIncident Incident(Guid agentId, Guid sessionId, AgentIncidentKind kind, DateTime at) => new()
    {
        Id = Guid.NewGuid(), AgentId = agentId, SessionId = sessionId, Kind = kind,
        Severity = AlertSeverity.Warning, Message = kind.ToString(), CreatedAt = at,
    };
}
