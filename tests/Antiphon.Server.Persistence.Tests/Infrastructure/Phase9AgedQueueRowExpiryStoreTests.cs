using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AgedQueueRowExpiryStoreTests
{
    private static readonly DateTime At = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task The_scan_keeps_aged_rows_of_finished_sources_without_an_open_note_in_id_order_after_the_cursor()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var cutoff = At.AddDays(-7);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        db.AgentSessions.Add(session);
        var succeeded = Phase9Rows.Task(At);
        var failed = Phase9Rows.Task(At, status: AgentTaskStatus.Failed);
        var working = Phase9Rows.Task(At, status: AgentTaskStatus.Working);
        db.AgentTasks.AddRange(succeeded, failed, working);
        long sequence = 0;
        SessionQueuedMessage Row(
            AgentTask? source, QueuedMessageOrigin origin = QueuedMessageOrigin.Delegation,
            QueuedMessageStatus status = QueuedMessageStatus.Pending, DateTime? created = null, int attempts = 0)
        {
            var message = new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = ++sequence, Body = "m", Origin = origin,
                Status = status, CreatedAt = created ?? cutoff, SourceTaskId = source?.Id, DeliveryAttempts = attempts,
            };
            db.SessionQueuedMessages.Add(message);
            return message;
        }

        AgentTaskLandNotification Note(LandNotificationKind kind, LandNotificationState state)
        {
            var own = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = succeeded.Id, Type = AgentTaskEventType.LandRequested, At = At };
            db.AgentTaskEvents.Add(own);
            var note = new AgentTaskLandNotification
            {
                Id = Guid.NewGuid(), TaskId = succeeded.Id, SourceEventId = own.Id, Body = "note", Kind = kind, State = state,
                CreatedAt = At, NextAttemptAt = At,
            };
            db.AgentTaskLandNotifications.Add(note);
            return note;
        }

        var plain = Row(succeeded);
        var typedCheck = Row(failed, QueuedMessageOrigin.Check, attempts: 2);
        var settledNote = Row(succeeded, created: cutoff.AddDays(-1));
        Note(LandNotificationKind.Outcome, LandNotificationState.Confirmed).QueueMessageId = settledNote.Id;

        Row(succeeded, status: QueuedMessageStatus.Sent);
        Row(succeeded, created: cutoff.AddSeconds(1));
        Row(succeeded, QueuedMessageOrigin.Ui);
        Row(null);
        Row(succeeded).CapacityWaitId = Guid.NewGuid();
        Row(working);
        var openNote = Row(succeeded);
        Note(LandNotificationKind.Outcome, LandNotificationState.Queued).QueueMessageId = openNote.Id;
        var providerWait = Row(succeeded);
        providerWait.SourceLandNotificationId = Note(LandNotificationKind.ProviderInputWait, LandNotificationState.Confirmed).Id;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AgedQueueRowExpiryStore(db);

        var expected = new[] { plain, typedCheck, settledNote }.OrderBy(m => m.Id.ToString(), StringComparer.Ordinal).ToList();
        var page = await store.ListCandidatePageAsync(AgedQueueRowRule.SourceTaskEnded, cutoff, null, default);

        page.Select(r => r.Id).ShouldBe(expected.Select(m => m.Id));
        page.Single(r => r.Id == typedCheck.Id).ShouldBe(new Antiphon.Server.Application.Interfaces.AgedQueueCandidateRow(
            typedCheck.Id, session.Id, QueuedMessageOrigin.Check, 2, cutoff));
        (await store.ListCandidatePageAsync(AgedQueueRowRule.SourceTaskEnded, cutoff, expected[0].Id, default)).Select(r => r.Id)
            .ShouldBe(expected.Skip(1).Select(m => m.Id));
        (await store.ListCandidatePageAsync(AgedQueueRowRule.SourceTaskEnded, cutoff.AddDays(-1), null, default)).Select(r => r.Id).ShouldBe([settledNote.Id]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
