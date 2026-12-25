using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9PoolDelegateReleaseStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 14, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task The_session_read_is_untracked_and_the_unresolved_check_sees_staged_and_stored_rows()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, At);
        session.RunnerId = "runner-a";
        session.RunnerStoreId = Guid.NewGuid();
        session.RunnerCwd = "/runner/cwd";
        var agent = new Agent
        {
            Id = Guid.NewGuid(), Name = "pool-phase9", Slug = "pool-phase9", WorkingDirectory = Path.GetTempPath(),
            Details = "phase9", Status = AgentStatus.Idle, ModelLevel = AgentModelLevel.High, IsPoolDelegate = true,
            CreatedAt = At, UpdatedAt = At,
        };
        db.AddRange(session, agent);
        db.AgentIncidents.Add(Incident(agent.Id, session.Id, AgentIncidentKind.PolicyRefreshed));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new PoolDelegateReleaseStore(db);

        (await store.ReadSessionStateAsync(session.Id, default)).ShouldBe(new(SessionStatus.Stopped, "runner-a"));
        (await store.ReadSessionStateAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        (await store.HasReleaseUnresolvedAsync(agent.Id, session.Id, default)).ShouldBeFalse("another kind");
        store.AddIncident(Incident(agent.Id, session.Id, AgentIncidentKind.DelegateReleaseUnresolved));
        (await store.HasReleaseUnresolvedAsync(agent.Id, session.Id, default)).ShouldBeTrue("staged on this unit of work");
        (await store.HasReleaseUnresolvedAsync(agent.Id, null, default)).ShouldBeFalse();
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        (await store.HasReleaseUnresolvedAsync(agent.Id, session.Id, default)).ShouldBeTrue("stored");
    }

    private static AgentIncident Incident(Guid agentId, Guid? sessionId, AgentIncidentKind kind) => new()
    {
        Id = Guid.NewGuid(), AgentId = agentId, SessionId = sessionId, Kind = kind, Severity = AlertSeverity.Error,
        Message = "m", CreatedAt = At,
    };
}
