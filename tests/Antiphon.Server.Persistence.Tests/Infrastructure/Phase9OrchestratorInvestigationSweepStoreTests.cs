using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9OrchestratorInvestigationSweepStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Candidate_transcript_dispatch_report_and_incident_reads_filter_and_track_as_the_sweep_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var other = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        db.AgentSessions.AddRange(session, other);
        var cutoff = At.AddDays(-7);

        var child = Phase9Rows.Task(At.AddMinutes(-30));
        child.ParentSessionId = session.Id;
        var undispatched = Phase9Rows.Task(At.AddMinutes(-20));
        undispatched.ParentSessionId = session.Id;
        undispatched.DispatchedAt = null;
        var oldChild = Phase9Rows.Task(cutoff.AddMinutes(-1));
        oldChild.ParentSessionId = other.Id;
        var orchestrator = Phase9Rows.Task(At, sessionId: other.Id);
        orchestrator.Kind = AgentTaskKind.Orchestrator;
        db.AgentTasks.AddRange(child, undispatched, oldChild, orchestrator);

        var bundled = Agent("inv-bundled", session.Id.ToString("D"));
        var plain = Agent("inv-plain", other.Id.ToString("D"));
        db.Agents.AddRange(bundled, plain);
        db.AgentBundleAttachments.Add(new AgentBundleAttachment
        {
            AgentId = bundled.Id, BundleKey = OrchestratorInvestigationSweepStore.OrchestratorBundleKey, Position = 0, CreatedAt = At,
        });

        for (var seq = 1; seq <= 300; seq++)
            db.TranscriptEntries.Add(Entry(session.Id, seq));
        db.SessionQueuedMessages.AddRange(
            Message(session.Id, QueuedMessageOrigin.Delegation, QueuedMessageStatus.Sent, At, "report"),
            Message(session.Id, QueuedMessageOrigin.Check, QueuedMessageStatus.Sent, null, "unsent"),
            Message(session.Id, QueuedMessageOrigin.System, QueuedMessageStatus.Sent, At, "system"),
            Message(session.Id, QueuedMessageOrigin.Check, QueuedMessageStatus.Pending, At, "pending"));
        var incident = new AgentIncident
        {
            Id = Guid.NewGuid(), SessionId = session.Id, Kind = AgentIncidentKind.OrchestratorInvestigation,
            Severity = AlertSeverity.Warning, Message = "m", FailureReason = "runStartSeq=7", CreatedAt = At,
        };
        db.AgentIncidents.AddRange(incident, new AgentIncident
        {
            Id = Guid.NewGuid(), SessionId = session.Id, Kind = AgentIncidentKind.PolicyRefreshed,
            Severity = AlertSeverity.Info, Message = "m", FailureReason = "other", CreatedAt = At,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new OrchestratorInvestigationSweepStore(db);

        (await store.ListDispatchingSessionIdsAsync(cutoff, default)).ShouldBe([session.Id], "distinct, and the old child is out");
        (await store.ListOrchestratorBundleSessionTextsAsync(default)).ShouldBe([session.Id.ToString("D")]);
        (await store.ListOrchestratorTaskSessionIdsAsync(cutoff, default)).ShouldBe([other.Id]);
        (await store.ListOrchestratorTaskSessionIdsAsync(At.AddMinutes(1), default)).ShouldBeEmpty();

        var after = await store.ListEntriesAfterAsync(session.Id, 290, default);
        after.Select(e => e.Sequence).ShouldBe([291L, 292, 293, 294, 295, 296, 297, 298, 299, 300]);
        after[0].ShouldBe(new OrchestratorInvestigationEntry(
            291, TranscriptKinds.ToolCall, At.AddSeconds(291), "Bash", "{}", "tu-291", "t291"));
        var lookback = await store.ListLookbackEntriesAsync(session.Id, 290, default);
        lookback.Count.ShouldBe(256);
        lookback[0].Sequence.ShouldBe(35);
        lookback[^1].Sequence.ShouldBe(290);

        (await store.ListDispatchTimesAsync(session.Id, default)).Order()
            .ShouldBe([child.DispatchedAt!.Value, undispatched.CreatedAt]);
        (await store.ListSentReportsAsync(session.Id, default)).ShouldBe([("report", At)]);
        (await store.ListInvestigationReasonsAsync(session.Id, default)).ShouldBe(["runStartSeq=7"]);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var tracked = await store.FindRunIncidentAsync(session.Id, "runStartSeq=7", default);
        tracked!.Id.ShouldBe(incident.Id);
        db.Entry(tracked).State.ShouldBe(EntityState.Unchanged);
        (await store.FindRunIncidentAsync(session.Id, "runStartSeq=8", default)).ShouldBeNull();

        store.AddIncident(new AgentIncident
        {
            Id = Guid.NewGuid(), SessionId = other.Id, Kind = AgentIncidentKind.OrchestratorInvestigation,
            Severity = AlertSeverity.Warning, Message = "n", FailureReason = "runStartSeq=1", CreatedAt = At,
        });
        await db.SaveChangesAsync();
        (await store.ListInvestigationReasonsAsync(other.Id, default)).ShouldBe(["runStartSeq=1"]);

        db.AgentBundleAttachments.RemoveRange(db.AgentBundleAttachments);
        await db.SaveChangesAsync();
        (await store.ListOrchestratorBundleSessionTextsAsync(default)).ShouldBeEmpty();
    }

    private static Agent Agent(string name, string? persistentSessionId) => new()
    {
        Id = Guid.NewGuid(), Name = name, Slug = name, WorkingDirectory = Path.GetTempPath(), Details = "phase9",
        Status = AgentStatus.Running, ModelLevel = AgentModelLevel.High, PersistentSessionId = persistentSessionId,
        CreatedAt = At, UpdatedAt = At,
    };

    private static TranscriptEntry Entry(Guid sessionId, long seq) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = seq, Kind = TranscriptKinds.ToolCall,
        Uuid = $"u-{sessionId:N}-{seq}", Role = "assistant", ToolName = "Bash", ToolInput = "{}", ToolUseId = $"tu-{seq}",
        Text = $"t{seq}", Timestamp = At.AddSeconds(seq), CreatedAt = At.AddSeconds(seq),
    };

    private static SessionQueuedMessage Message(
        Guid sessionId, QueuedMessageOrigin origin, QueuedMessageStatus status, DateTime? sentAt, string body) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Origin = origin, Status = status, SentAt = sentAt, Body = body,
        CreatedAt = At,
    };
}
