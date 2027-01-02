using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// C488: a hosted reconcile wakes a linked Pending row that has never been attempted.
/// A Pending row that already has one attempt, a Sent row, a future hold and a dropped
/// completion wakeup stay unwoken. A row linked in this pass is woken once, at the
/// relink site. The recording queue is drained so the row's attempt and status are
/// what the flush actually wrote.
/// </summary>
[Category("Integration")]
public sealed class LinkedUnattemptedQueueWakeTests
{
    [Timeout(180_000)]
    [Test]
    [Arguments("linked-pending")]
    [Arguments("pending-attempt")]
    [Arguments("same-pass")]
    [Arguments("one-attempt")]
    [Arguments("held")]
    [Arguments("drop-wakeup")]
    public async Task C488_ReconcileWakesOnlyALinkedPendingRowWithZeroAttempts(string shape)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var harness = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            AlwaysOn = false,
            ConnectionString = schema.ConnectionString,
        });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var note = await LandReceiptFixture.SeedAsync(db, harness.SessionId);
        var now = DateTime.UtcNow;
        var attempts = shape is "one-attempt" or "pending-attempt" ? 1 : 0;
        var status = shape == "one-attempt" ? QueuedMessageStatus.Sent : QueuedMessageStatus.Pending;
        var linkedThisPass = shape == "same-pass";
        var queueId = Guid.NewGuid();
        // The note must be of the task's current end. An obsolete end is retired, not woken (CARD-2865).
        var end = db.AgentTaskEvents.Local.Single(e => e.Id == note.SourceEventId);
        end.Type = AgentTaskEventType.Completed;
        db.AgentTasks.Local.Single(t => t.Id == note.TaskId).CompletedAt = end.At;
        note.Kind = LandNotificationKind.TaskCompletion;
        note.State = LandNotificationState.AwaitingReceipt;
        note.CompletionSnapshotJson = "{}";
        note.CreatedAt = now;
        note.NextAttemptAt = now;
        if (!linkedThisPass)
        {
            note.QueueMessageId = queueId;
            note.EnqueuedAt = now;
        }
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = queueId,
            AgentSessionId = harness.SessionId,
            Body = note.Body,
            Status = status,
            Origin = QueuedMessageOrigin.Delegation,
            SourceTaskId = note.TaskId,
            SourceLandNotificationId = note.Id,
            ContentDigest = note.ContentDigest,
            CreatedAt = now,
            DeliveryAttempts = attempts,
            // A same-generation claim can stop in the composer check and leave the row
            // untouched. An older start makes a wrongful wake retype, so the attempt
            // assertion can fail.
            LastDeliveryStartedAt = shape == "pending-attempt" ? now.AddHours(-2) : null,
            HoldUntil = shape == "held" ? now.AddHours(1) : null,
            Sequence = 1,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var flushes = new RecordingFlush();
        var service = new AgentTaskLandNotificationService(
            new LandNotificationStore(db), new EfUnitOfWork(db), harness.Queue, flushes, harness.Runtime, TimeProvider.System,
            shape == "drop-wakeup" ? new DropCompletionWakeup() : null);
        await service.ReconcileAsync(note.Id, CancellationToken.None);

        var wakes = flushes.Sessions.ToList();
        await DrainAsync(flushes, harness);
        await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var saved = await verify.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == queueId);
        var expectWake = shape is "linked-pending" or "same-pass";
        if (expectWake)
        {
            saved.Status.ShouldBe(QueuedMessageStatus.Sent, shape);
            saved.DeliveryAttempts.ShouldBe(1, shape);
            wakes.ShouldHaveSingleItem(shape + ": woken once").ShouldBe(harness.SessionId, shape);
        }
        else
        {
            saved.Status.ShouldBe(status, shape);
            saved.DeliveryAttempts.ShouldBe(attempts, shape);
            wakes.ShouldBeEmpty(shape + ": the flush is not woken");
        }
    }

    [Timeout(180_000)]
    [Test]
    public async Task A_scan_wakes_a_session_once_for_all_its_waiting_notes_and_the_next_scan_wakes_it_again()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var harness = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            AlwaysOn = false,
            ConnectionString = schema.ConnectionString,
        });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var notes = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var note = await LandReceiptFixture.SeedAsync(db, harness.SessionId);
            var row = new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = harness.SessionId, Body = note.Body, Status = QueuedMessageStatus.Pending,
                Origin = QueuedMessageOrigin.Delegation, SourceTaskId = note.TaskId, SourceLandNotificationId = note.Id,
                ContentDigest = note.ContentDigest, CreatedAt = DateTime.UtcNow, Sequence = i + 1,
            };
            note.State = LandNotificationState.AwaitingReceipt;
            note.NextAttemptAt = DateTime.UtcNow;
            // The last one lost only its link: this scan finds it again and wakes at once, as for a new row.
            note.QueueMessageId = i == 2 ? null : row.Id;
            db.SessionQueuedMessages.Add(row);
            notes.Add(note.Id);
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var flushes = new RecordingFlush();
        var service = new AgentTaskLandNotificationService(
            new LandNotificationStore(db), new EfUnitOfWork(db), harness.Queue, flushes, harness.Runtime, TimeProvider.System, null);

        var woken = new HashSet<Guid>();
        await service.ReconcileAsync(notes[0], CancellationToken.None, wokenThisPass: woken);
        await service.ReconcileAsync(notes[1], CancellationToken.None, wokenThisPass: woken);
        flushes.Sessions.ShouldBe([harness.SessionId], "one scan, one wake");

        await service.ReconcileAsync(notes[2], CancellationToken.None, wokenThisPass: woken);
        flushes.Sessions.Count.ShouldBe(2, "a row found in this scan has its own wake");

        flushes.Sessions.Clear();
        woken = [];
        foreach (var note in notes)
            await service.ReconcileAsync(note, CancellationToken.None, wokenThisPass: woken);
        flushes.Sessions.ShouldBe([harness.SessionId], "the next scan recovers a wake that was lost");
    }

    private static async Task DrainAsync(RecordingFlush flushes, BridgeQueueHarness harness)
    {
        var seen = new HashSet<Guid>();
        foreach (var sessionId in flushes.Sessions.ToList())
        {
            if (!seen.Add(sessionId))
                continue;
            await harness.Queue.FlushIfIdleAsync(sessionId, CancellationToken.None);
            flushes.Complete(sessionId);
        }
    }

    private sealed class RecordingFlush : CompletionNoteFlushQueue
    {
        public List<Guid> Sessions { get; } = new();

        public override bool TryEnqueue(Guid sessionId)
        {
            Sessions.Add(sessionId);
            return base.TryEnqueue(sessionId);
        }
    }

    private sealed class DropCompletionWakeup : LandDeliveryBoundary
    {
        public override bool DropWakeup(string boundary, Guid identity) => boundary == "completion";
    }
}
