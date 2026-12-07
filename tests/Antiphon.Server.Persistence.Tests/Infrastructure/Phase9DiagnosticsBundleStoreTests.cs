using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9DiagnosticsBundleStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Project_agent_session_queue_incident_and_transcript_reads_bound_and_order_as_the_bundle_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        Project Project(string? path) => new()
        {
            Id = Guid.NewGuid(), Name = "diag " + Guid.NewGuid().ToString("N"), GitRepositoryUrl = "https://example.test/d.git",
            LocalRepositoryPath = path, CreatedAt = At, UpdatedAt = At,
        };
        db.Projects.AddRange(Project("/repo/one"), Project(""), Project(null));
        var agent = new Agent
        {
            Id = Guid.NewGuid(), Name = "diag", Slug = "diag", WorkingDirectory = "/agent/cwd", Details = "phase9",
            CreatedAt = At, UpdatedAt = At,
        };
        db.Agents.Add(agent);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var quiet = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        db.AgentSessions.AddRange(session, quiet);
        db.SessionQueuedMessages.AddRange(
            new SessionQueuedMessage { Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 2, Body = "second", CreatedAt = At },
            new SessionQueuedMessage { Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 1, Body = "first", CreatedAt = At },
            new SessionQueuedMessage { Id = Guid.NewGuid(), AgentSessionId = quiet.Id, Sequence = 1, Body = "other", CreatedAt = At });
        AgentIncident Incident(Guid? agentId, Guid? sessionId, int minutes) => new()
        {
            Id = Guid.NewGuid(), AgentId = agentId, SessionId = sessionId, Kind = AgentIncidentKind.PolicyRefreshed,
            Severity = AlertSeverity.Warning, Message = "m" + minutes, ExitSignal = 9, CreatedAt = At.AddMinutes(minutes),
        };
        for (var minute = 0; minute < 51; minute++)
            db.AgentIncidents.Add(Incident(null, session.Id, -minute));
        var agentOnly = Incident(agent.Id, quiet.Id, 1);
        db.AgentIncidents.AddRange(agentOnly, Incident(null, quiet.Id, 2));
        for (var sequence = 1; sequence <= 202; sequence++)
        {
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = sequence,
                Kind = sequence == 202 ? TranscriptKinds.UserPrompt : TranscriptKinds.AssistantText,
                Role = sequence == 201 ? null : "r", Text = sequence == 201 ? null : "abc",
                Timestamp = sequence == 201 ? null : At.AddSeconds(sequence), CreatedAt = At.AddSeconds(sequence),
            });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new DiagnosticsBundleStore(db);

        (await store.ListProjectDirectoriesAsync(default)).ShouldBe(["/repo/one"]);
        (await store.FindAgentWorkingDirectoryAsync(agent.Id, default)).ShouldBe("/agent/cwd");
        (await store.FindAgentWorkingDirectoryAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.FindSessionAsync(session.Id, default)).ShouldNotBeNull().Id.ShouldBe(session.Id);
        (await store.FindSessionAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.IsWorkingAsync(session.Id, "phase9.test", default)).ShouldBeTrue();
        (await store.IsWorkingAsync(quiet.Id, "phase9.test", default)).ShouldBeFalse();
        (await store.ListQueuedMessagesAsync(session.Id, default)).Select(m => m.Body).ShouldBe(["first", "second"]);
        var sessionOnly = await store.ListIncidentsAsync(session.Id, null, default);
        sessionOnly.Count.ShouldBe(50);
        sessionOnly[0].ShouldBe(new DiagnosticsIncidentRow(sessionOnly[0].Id, null, session.Id, "PolicyRefreshed", "Warning",
            "m0", null, 9, null, At));
        sessionOnly.Select(i => i.Message).ShouldBe(Enumerable.Range(0, 50).Select(m => "m-" + m).Select(m => m == "m-0" ? "m0" : m));
        var withAgent = await store.ListIncidentsAsync(quiet.Id, agent.Id, default);
        withAgent.Select(i => i.Message).ShouldBe(["m2", "m1"]);
        (await store.ListIncidentsAsync(Guid.NewGuid(), agent.Id, default)).ShouldHaveSingleItem().Id.ShouldBe(agentOnly.Id);
        var kinds = await store.ListTranscriptKindsAsync(session.Id, default);
        kinds.Count.ShouldBe(200);
        kinds[0].ShouldBe(new DiagnosticsTranscriptKindRow(202, At.AddSeconds(202), TranscriptKinds.UserPrompt, "r", 3));
        kinds[1].ShouldBe(new DiagnosticsTranscriptKindRow(201, null, TranscriptKinds.AssistantText, null, 0));
        kinds[^1].Seq.ShouldBe(3);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
