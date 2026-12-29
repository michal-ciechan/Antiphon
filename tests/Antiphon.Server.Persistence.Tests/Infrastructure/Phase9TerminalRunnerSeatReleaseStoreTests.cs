using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9TerminalRunnerSeatReleaseStoreTests
{
    [Test]
    public async Task Rowless_insert_keeps_one_generation_and_hold_update_checks_the_revision()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var store = new TerminalRunnerSeatReleaseStore(db);
        var work = new EfUnitOfWork(db);
        var locks = new EfRowLocks(db);
        var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var generation = now.AddHours(-1);
        var request = new TerminalSeatObservationRequest(Guid.NewGuid(), generation, "binding", 10);
        var id = Guid.NewGuid();
        var session = Guid.NewGuid();

        (await store.InsertRowlessAsync(id, "runner", session, request, now, default)).ShouldBe(1);
        (await store.InsertRowlessAsync(Guid.NewGuid(), "runner", session, request, now, default)).ShouldBe(0);
        var release = await store.ReadGenerationAsync("runner", request.ExpectedRunnerStoreId, session, generation, default);
        release.Id.ShouldBe(id);
        await using (var tx = await work.BeginAsync(default))
        {
            (await locks.LockAsync<RunnerSeatRelease>(release.Id, default)).ShouldBeTrue();
            (await store.RecordHoldAsync(release, "Working", now, default)).ShouldBe(1);
            (await store.RecordHoldAsync(release, "Waiting", now, default)).ShouldBe(0);
            await tx.CommitAsync(default);
        }

        var held = await store.ReadReleaseAsync(id, default);
        held.ReasonCode.ShouldBe("Working");
        held.Revision.ShouldBe(release.Revision + 1);
    }

    [Test]
    public async Task Attempted_delivery_holds_the_seat_until_its_receipt_is_confirmed()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var store = new TerminalRunnerSeatReleaseStore(db);
        var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var sessionId = Guid.NewGuid();
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId, DefinitionName = "seat", Cwd = "seat",
            CreatedAt = now, StartedAt = now, LastSeenAt = now,
        });
        var message = new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = sessionId, CreatedAt = now,
            Body = "seat release witness", Status = QueuedMessageStatus.Sent, DeliveryAttempts = 1,
        };
        db.SessionQueuedMessages.Add(message);
        await db.SaveChangesAsync();

        (await store.HasPendingDeliveryAsync(sessionId, default)).ShouldBeTrue();
        (await store.HasPendingDeliveryAsync(Guid.NewGuid(), default)).ShouldBeFalse();

        message.DeliveryVerdict = DeliveryVerdict.LateConfirmed;
        await db.SaveChangesAsync();

        (await store.HasPendingDeliveryAsync(sessionId, default)).ShouldBeFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Expired_note_and_its_sent_row_stop_holding_the_seat(bool sent)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var store = new TerminalRunnerSeatReleaseStore(db);
        var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var session = new AgentSession { Id = Guid.NewGuid(), DefinitionName = "seat", Cwd = "seat",
            CreatedAt = now, StartedAt = now, LastSeenAt = now };
        var taskId = Guid.NewGuid();
        var task = new AgentTask { Id = taskId, RootTaskId = taskId, Title = "seat", Goal = "seat", WorkingDirectory = "seat",
            Status = AgentTaskStatus.Succeeded, CreatedAt = now };
        var terminal = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Completed, At = now };
        var note = new AgentTaskLandNotification { Id = Guid.NewGuid(), TaskId = task.Id, SourceEventId = terminal.Id,
            ParentSessionId = session.Id, State = LandNotificationState.AwaitingReceipt, CreatedAt = now, NextAttemptAt = now };
        db.AddRange(session, task, terminal, note);
        if (sent)
        {
            var message = new SessionQueuedMessage { Id = Guid.NewGuid(), AgentSessionId = session.Id, CreatedAt = now,
                Body = "expired seat witness", Status = QueuedMessageStatus.Sent, DeliveryAttempts = 1, SourceLandNotificationId = note.Id };
            note.QueueMessageId = message.Id;
            db.Add(message);
        }
        await db.SaveChangesAsync();
        (await store.HasPendingDeliveryAsync(session.Id, default)).ShouldBeTrue();

        note.State = LandNotificationState.LegacyUnverified;
        await db.SaveChangesAsync();

        (await store.HasPendingDeliveryAsync(session.Id, default)).ShouldBeFalse();
    }
}
