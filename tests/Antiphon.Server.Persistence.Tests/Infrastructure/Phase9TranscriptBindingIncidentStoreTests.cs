using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9TranscriptBindingIncidentStoreTests
{
    [Test]
    public async Task Owner_lookup_prefers_the_standing_agent_and_skips_a_task_whose_agent_row_is_gone()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var reader = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var delegateSession = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        var standingSession = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        var unownedSession = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        var taskAgent = NewAgent("task", now);
        var standingAgent = NewAgent("standing", now);
        standingAgent.PersistentSessionId = standingSession.Id.ToString("D");

        // The newer task row names an agent that was deleted (AgentTasks.AgentId has no foreign key).
        var older = Phase9Rows.Task(now.AddMinutes(-10), delegateSession.Id);
        older.AgentId = taskAgent.Id;
        var newerDangling = Phase9Rows.Task(now, delegateSession.Id);
        newerDangling.AgentId = Guid.NewGuid();
        var standingTask = Phase9Rows.Task(now, standingSession.Id);
        standingTask.AgentId = taskAgent.Id;
        var danglingOnly = Phase9Rows.Task(now, unownedSession.Id);
        danglingOnly.AgentId = Guid.NewGuid();

        writer.AddRange(delegateSession, standingSession, unownedSession, taskAgent, standingAgent,
            older, newerDangling, standingTask, danglingOnly);
        writer.ChatChannels.Add(new ChatChannel
        {
            Id = Guid.NewGuid(), Provider = "telegram", ExternalId = $"phase9-{Guid.NewGuid():N}",
            Kind = ChatChannelKind.Direct, Title = "Bound", AgentId = standingAgent.Id, Enabled = true,
            CreatedAt = now, UpdatedAt = now,
        });
        await writer.SaveChangesAsync();

        var store = new TranscriptBindingIncidentStore(reader);
        (await store.ResolveOwningAgentIdAsync(delegateSession.Id, default)).ShouldBe(taskAgent.Id);
        (await store.ResolveOwningAgentIdAsync(standingSession.Id, default)).ShouldBe(standingAgent.Id);
        (await store.ResolveOwningAgentIdAsync(unownedSession.Id, default)).ShouldBeNull();
        (await store.ResolveOwningAgentIdAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.HasChannelBindingAsync(standingAgent.Id, default)).ShouldBeTrue();
        (await store.HasChannelBindingAsync(taskAgent.Id, default)).ShouldBeFalse();
    }

    [Test]
    public async Task Stuck_gate_reads_only_recent_stuck_rows_and_a_refused_write_is_named_by_its_constraint()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var reader = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var agent = NewAgent("stuck", now);
        var sessionId = Guid.NewGuid();
        var otherSession = Guid.NewGuid();
        writer.Agents.Add(agent);
        writer.AgentIncidents.AddRange(
            Incident(agent.Id, sessionId, AgentIncidentKind.TranscriptBindStuck, now.AddHours(-2)),
            Incident(agent.Id, sessionId, AgentIncidentKind.TranscriptBindFailed, now),
            Incident(agent.Id, otherSession, AgentIncidentKind.TranscriptBindStuck, now));
        await writer.SaveChangesAsync();

        var store = new TranscriptBindingIncidentStore(reader);
        (await store.HasStuckIncidentSinceAsync(sessionId, now.AddHours(-1), default))
            .ShouldBeFalse("the only stuck row is older than the window, and a Failed row is not an escalation");
        (await store.HasStuckIncidentSinceAsync(sessionId, now.AddHours(-3), default)).ShouldBeTrue();
        (await store.HasStuckIncidentSinceAsync(otherSession, now.AddMinutes(-1), default)).ShouldBeTrue();

        // An incident for an agent row that does not exist: Postgres refuses it 23503.
        writer.AgentIncidents.Add(Incident(Guid.NewGuid(), sessionId, AgentIncidentKind.TranscriptBindFailed, now));
        var failure = await Should.ThrowAsync<DbUpdateException>(writer.SaveChangesAsync());
        store.DescribeWriteFailure(failure)
            .ShouldBe("referenced row missing or still referenced on FK_AgentIncidents_Agents_AgentId");
        store.DescribeWriteFailure(new InvalidOperationException("outer", new TimeoutException("inner")))
            .ShouldBe("inner");
    }

    private static Agent NewAgent(string suffix, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        Name = $"Transcript {suffix} {Guid.NewGuid():N}",
        Slug = $"transcript-{suffix}-{Guid.NewGuid():N}"[..40],
        WorkingDirectory = Path.GetTempPath(),
        CreatedAt = now,
        UpdatedAt = now,
    };

    private static AgentIncident Incident(Guid agentId, Guid sessionId, AgentIncidentKind kind, DateTime createdAt) => new()
    {
        Id = Guid.NewGuid(),
        AgentId = agentId,
        SessionId = sessionId,
        Kind = kind,
        Severity = AlertSeverity.Warning,
        Message = "phase9",
        CreatedAt = createdAt,
    };
}
