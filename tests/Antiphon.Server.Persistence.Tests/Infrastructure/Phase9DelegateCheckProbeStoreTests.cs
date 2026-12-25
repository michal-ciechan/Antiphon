using Antiphon.Server.Application.Interfaces;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9DelegateCheckProbeStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Probe_reads_filter_order_cap_and_project_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        session.EffectiveModelId = "opus";
        var other = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        db.AgentSessions.AddRange(session, other);
        var (_, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0350");
        var task = Phase9Rows.Task(At, session.Id, cardId);
        db.AgentTasks.Add(task);
        AgentTaskEvent Event(AgentTaskEventType type, int minutes) => new()
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = type, Detail = "d", At = At.AddMinutes(minutes),
        };
        db.AgentTaskEvents.AddRange(Event(AgentTaskEventType.Check, 1), Event(AgentTaskEventType.Check, 3),
            Event(AgentTaskEventType.Dispatched, 9));
        for (var i = 1; i <= 12; i++)
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = i,
                Kind = i == 12 ? TranscriptKinds.ToolCall : TranscriptKinds.AssistantText, Text = "t" + i,
                ToolName = i == 12 ? "Bash" : null, ToolInput = i == 12 ? "{}" : null, ToolIsError = i == 12 ? false : null,
                Timestamp = At.AddSeconds(i), CreatedAt = At.AddSeconds(i),
            });
        SessionQueuedMessage Message(Guid owner, long sequence, QueuedMessageStatus status) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = owner, Sequence = sequence, Body = "b" + sequence, Status = status,
            Origin = QueuedMessageOrigin.Ui, DeliveryAttempts = (int)sequence, CreatedAt = At,
        };
        db.SessionQueuedMessages.AddRange(Message(session.Id, 1, QueuedMessageStatus.Pending),
            Message(session.Id, 2, QueuedMessageStatus.Sent), Message(other.Id, 1, QueuedMessageStatus.Pending));
        AgentIncident Incident(Guid? owner, string message, int minutes) => new()
        {
            Id = Guid.NewGuid(), SessionId = owner, Kind = AgentIncidentKind.StartFailure, Severity = AlertSeverity.Warning,
            Message = message, CreatedAt = At.AddMinutes(minutes),
        };
        db.AgentIncidents.AddRange(Incident(session.Id, "older", 1), Incident(session.Id, "newer", 2),
            Incident(other.Id, "elsewhere", 3));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new DelegateCheckProbeStore(db);

        (await store.FindPreviousCheckAtAsync(task.Id, default)).ShouldBe(At.AddMinutes(3));
        (await store.FindPreviousCheckAtAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.FindCardAsync(cardId, default)).ShouldBe(new DelegateCheckCardRow("CARD-0350", null));
        (await store.FindCardAsync(Guid.NewGuid(), default)).ShouldBeNull();
        var found = (await store.FindSessionAsync(session.Id, default)).ShouldNotBeNull();
        (found.Id, found.Provider, found.EffectiveModelId, found.Status).ShouldBe(
            (session.Id, AgentKind.ClaudeCode, "opus", SessionStatus.Running));
        (await store.FindSessionAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.CountTranscriptAsync(session.Id, default)).ShouldBe(12);
        (await store.FindLastTranscriptAtAsync(session.Id, default)).ShouldBe(At.AddSeconds(12));
        (await store.FindLastTranscriptAtAsync(other.Id, default)).ShouldBeNull();

        var tail = await store.ListTranscriptTailAsync(session.Id, default);
        tail.Select(r => r.Sequence).ShouldBe([12L, 11, 10, 9, 8, 7, 6, 5, 4, 3]);
        tail[0].ShouldBe(new DelegateCheckTranscriptRow(12, TranscriptKinds.ToolCall, "t12", "Bash", At.AddSeconds(12), "{}", false));
        IDelegateCheckProbeStore.TranscriptTailSize.ShouldBe(10);
        (await store.ListPendingMessagesAsync(session.Id, default)).ShouldBe(
            [new DelegateCheckPendingRow(1, QueuedMessageOrigin.Ui, At, "b1", 1, null)]);
        (await store.ListIncidentsAsync(session.Id, default)).Select(i => i.Message).ShouldBe(["newer", "older"]);
        await store.IsWorkingAsync(session.Id, "Phase9.Probe", default);
        db.ChangeTracker.Entries().ShouldBeEmpty();
        store.Deadlines.ShouldBeOfType<TaskDeadlineStore>();
        store.Work.ShouldBeOfType<EfUnitOfWork>();
    }
}
