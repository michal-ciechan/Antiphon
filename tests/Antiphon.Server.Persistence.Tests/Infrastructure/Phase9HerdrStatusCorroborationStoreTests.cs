using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9HerdrStatusCorroborationStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 16, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Session_owner_working_latest_incident_and_channel_reads_match_the_sweep()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        AgentSession Session(SessionStatus status, SessionBackend backend)
        {
            var session = Phase9Rows.Session(AgentKind.ClaudeCode, status, At);
            session.SessionBackend = backend;
            db.AgentSessions.Add(session);
            return session;
        }
        var herdr = Session(SessionStatus.Running, SessionBackend.Herdr);
        var bound = Session(SessionStatus.Running, SessionBackend.Herdr);
        Session(SessionStatus.Running, SessionBackend.PtyHost);
        Session(SessionStatus.Stopped, SessionBackend.Herdr);
        Agent Agent(string name, Guid session) => new()
        {
            Id = Guid.NewGuid(), Name = name, Slug = name, WorkingDirectory = Path.GetTempPath(), Details = "phase9",
            PersistentSessionId = session.ToString("D"), CreatedAt = At, UpdatedAt = At,
        };
        var owner = Agent("corroborate-owner", herdr.Id);
        var boundOwner = Agent("corroborate-bound", bound.Id);
        db.Agents.AddRange(owner, boundOwner);
        db.ChatChannels.Add(new ChatChannel
        {
            Id = Guid.NewGuid(), Provider = "telegram", ExternalId = "phase9-" + Guid.NewGuid().ToString("N"),
            Kind = ChatChannelKind.Direct, AgentId = boundOwner.Id, CreatedAt = At, UpdatedAt = At,
        });
        AgentIncident Incident(Guid sessionId, AgentIncidentKind kind, DateTime created) => new()
        {
            Id = Guid.NewGuid(), AgentId = owner.Id, SessionId = sessionId, Kind = kind, Severity = AlertSeverity.Warning,
            Message = "m", CreatedAt = created,
        };
        db.AgentIncidents.AddRange(
            Incident(herdr.Id, AgentIncidentKind.HerdrStatusDisagreement, At.AddMinutes(-30)),
            Incident(herdr.Id, AgentIncidentKind.HerdrStatusDisagreement, At.AddMinutes(-5)),
            Incident(herdr.Id, AgentIncidentKind.PolicyRefreshed, At),
            Incident(bound.Id, AgentIncidentKind.PolicyRefreshed, At));
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = herdr.Id, Sequence = 1, Kind = TranscriptKinds.UserPrompt, Text = "t",
            Timestamp = At.AddMinutes(-1), CreatedAt = At.AddMinutes(-1),
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new HerdrStatusCorroborationStore(db);

        (await store.ListRunningHerdrSessionIdsAsync(default)).Order().ShouldBe(new[] { herdr.Id, bound.Id }.Order());
        (await store.FindOwnerAgentIdAsync(herdr.Id, default)).ShouldBe(owner.Id);
        (await store.FindOwnerAgentIdAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.IsWorkingAsync(herdr.Id, "phase9.test", default)).ShouldBeTrue();
        (await store.IsWorkingAsync(bound.Id, "phase9.test", default)).ShouldBeFalse();
        (await store.FindLatestDisagreementAtAsync(herdr.Id, default)).ShouldBe(At.AddMinutes(-5));
        (await store.FindLatestDisagreementAtAsync(bound.Id, default)).ShouldBeNull("another kind");
        (await store.IsChannelBoundAsync(bound.Id, default)).ShouldBeTrue();
        (await store.IsChannelBoundAsync(herdr.Id, default)).ShouldBeFalse("an owner with no channel");
        (await store.IsChannelBoundAsync(Guid.NewGuid(), default)).ShouldBeFalse("no owner");
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
