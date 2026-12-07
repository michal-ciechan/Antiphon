using Antiphon.SessionRunner.Contracts;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ContextCompactionStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Sweep_reads_filter_and_project_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var claude = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        claude.EffectiveModelId = "opus";
        var grok = Phase9Rows.Session(AgentKind.Grok, SessionStatus.Running, At);
        var stopped = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, At);
        db.AgentSessions.AddRange(claude, grok, stopped);
        db.Agents.AddRange(
            new Agent { Id = Guid.NewGuid(), Name = "a", Slug = "a", PersistentSessionId = claude.Id.ToString("D"), CreatedAt = At, UpdatedAt = At },
            new Agent { Id = Guid.NewGuid(), Name = "b", Slug = "b", PersistentSessionId = stopped.Id.ToString("D"), CreatedAt = At, UpdatedAt = At },
            new Agent { Id = Guid.NewGuid(), Name = "c", Slug = "c", CreatedAt = At, UpdatedAt = At });
        long sequence = 0;
        SessionQueuedMessage Message(AgentSession session, QueuedMessageStatus status, int? sentMinutes,
            QueuedMessageOrigin origin = QueuedMessageOrigin.Supervision) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = ++sequence, Body = "/compact", Status = status,
            Origin = origin, CreatedAt = At, SentAt = sentMinutes is { } m ? At.AddMinutes(m) : null,
            LastDeliveryBaselineSequence = sequence,
        };
        db.SessionQueuedMessages.AddRange(
            Message(claude, QueuedMessageStatus.Sent, -30), Message(claude, QueuedMessageStatus.Sent, -20),
            Message(claude, QueuedMessageStatus.Sent, -5), Message(claude, QueuedMessageStatus.Sent, -40, QueuedMessageOrigin.Ui),
            Message(grok, QueuedMessageStatus.Pending, null));
        TranscriptEntry Entry(AgentSession session, long seq, string kind, string? text) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = seq, Kind = kind, Text = text, InputTokens = 5,
            Model = "m", Timestamp = At.AddSeconds(seq), CreatedAt = At,
        };
        db.TranscriptEntries.AddRange(Entry(claude, 1, TranscriptKinds.AssistantText, "hi"),
            Entry(claude, 2, TranscriptKinds.CompactBoundary, $"Context compacted {TranscriptKinds.ManualCompactMarker}"),
            Entry(claude, 3, TranscriptKinds.CompactBoundary, "Context compacted (auto)"),
            Entry(grok, 1, TranscriptKinds.CompactBoundary, "Context compacted (auto)"));
        var since = At.AddMinutes(-10);
        db.AgentIncidents.Add(new AgentIncident
        {
            Id = Guid.NewGuid(), SessionId = claude.Id, Kind = AgentIncidentKind.AutoCompactFailed,
            Severity = AlertSeverity.Warning, Message = "m", CreatedAt = since,
        });
        db.Alerts.Add(new Alert
        {
            Id = Guid.NewGuid(), Severity = AlertSeverity.Warning, Source = "supervisor", SessionId = grok.Id, Title = "t",
            DedupKey = "key-grok", CreatedAt = since,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ContextCompactionStore(db);

        (await store.ListRunningSessionsAsync([AgentKind.ClaudeCode], default))
            .ShouldBe([new Antiphon.Server.Application.Interfaces.ContextCompactionSessionRow(claude.Id, "opus", AgentKind.ClaudeCode)]);
        (await store.ListRunningSessionsAsync([AgentKind.ClaudeCode, AgentKind.Grok], default)).Count.ShouldBe(2);
        (await store.ListClaimingAgentsAsync([claude.Id.ToString("D"), grok.Id.ToString("D")], default))
            .ShouldHaveSingleItem().Name.ShouldBe("a");
        (await store.IsRunningAsync(claude.Id, default)).ShouldBeTrue();
        (await store.IsRunningAsync(stopped.Id, default)).ShouldBeFalse();

        (await store.HasOpenSupervisionMessageAsync(claude.Id, At.AddMinutes(-10), default)).ShouldBeTrue();
        (await store.HasOpenSupervisionMessageAsync(claude.Id, At.AddMinutes(-1), default)).ShouldBeFalse();
        (await store.HasOpenSupervisionMessageAsync(grok.Id, At, default)).ShouldBeTrue();
        (await store.ListTimedOutSupervisionMessagesAsync(claude.Id, At.AddMinutes(-10), default))
            .Select(m => m.SentAt).ShouldBe([At.AddMinutes(-30), At.AddMinutes(-20)]);

        var rows = await store.ListTranscriptRowsAsync(claude.Id, default);
        rows.Select(r => r.Sequence).Order().ShouldBe([1L, 2L, 3L]);
        rows.Single(r => r.Sequence == 1).ShouldBe(new Antiphon.Server.Application.Interfaces.ContextCompactionTranscriptRow(
            1, TranscriptKinds.AssistantText, "hi", 5, null, null, null, "m", null, null, At.AddSeconds(1), At));
        await store.IsWorkingAsync(claude.Id, "Phase9.Compaction", default);

        (await store.HasAutoCompactFailedSinceAsync(claude.Id, "unused", since, default)).ShouldBeTrue();
        (await store.HasAutoCompactFailedSinceAsync(claude.Id, "unused", since.AddSeconds(1), default)).ShouldBeFalse();
        (await store.HasAutoCompactFailedSinceAsync(grok.Id, "key-grok", since, default)).ShouldBeTrue();
        (await store.HasAutoCompactFailedSinceAsync(grok.Id, "other-key", since, default)).ShouldBeFalse();

        (await store.HasManualCompactBoundaryAfterAsync(claude.Id, 1, default)).ShouldBeTrue();
        (await store.HasManualCompactBoundaryAfterAsync(claude.Id, 2, default)).ShouldBeFalse();
        (await store.HasManualCompactBoundaryAfterAsync(grok.Id, 0, default)).ShouldBeFalse();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
