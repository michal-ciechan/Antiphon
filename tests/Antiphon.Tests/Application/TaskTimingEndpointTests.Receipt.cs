using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public sealed partial class TaskTimingEndpointTests
{
    private sealed class Fault : LandDeliveryBoundary
    {
        internal bool Refuse = true;
        internal bool Lost;
        public override Task ReachedAsync(string boundary, Guid taskId, Guid identity, CancellationToken ct)
        {
            if (Refuse && boundary == "queue-inserted") throw new IOException("rolled back");
            return Task.CompletedTask;
        }
        public override bool DropWakeup(string boundary, Guid identity) => Lost = true;
    }

    [Test]
    public async Task ReportReceipt()
    {
        await using var w = await fixture.WorldAsync();
        var fault = new Fault();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = w.Connection, AlwaysOn = false,
            ConfigureServices = services => services.AddSingleton<LandDeliveryBoundary>(fault),
        });
        var observer = Observer(w);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(1));
        async Task<AgentTaskLandNotification> Reconcile(Guid id)
        {
            await using var db = w.Db();
            await new AgentTaskLandNotificationService(new LandNotificationStore(db), new EfUnitOfWork(db),
                h.Queue, new CompletionNoteFlushQueue(), h.Runtime, clock, fault, timing: observer).ReconcileAsync(id, default);
            return await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == id);
        }
        async Task<AgentTaskLandNotification> Seed()
        {
            await using var db = w.Db();
            var note = await LandReceiptFixture.SeedAsync(db, h.SessionId,
                detail: "Committed report for the caller\n" + Guid.NewGuid() + "\nDistinct final line of the complete report.");
            note.Kind = LandNotificationKind.TaskCompletion;
            await db.SaveChangesAsync();
            return note;
        }

        var note = await Seed();
        var failed = await Reconcile(note.Id);
        failed.QueueMessageId.ShouldBeNull();
        failed.State.ShouldBe(LandNotificationState.RetryPending);
        (await w.Read(note.TaskId)).ShouldBeNull();
        fault.Refuse = false;
        clock.Advance(TimeSpan.FromMinutes(1));
        foreach (var busy in new[] { true, false })
        {
            var current = busy ? note : await Seed();
            if (busy) await h.MarkWorkingAsync();
            var linked = await Reconcile(current.Id);
            linked.QueueMessageId.ShouldNotBeNull(linked.LastErrorCode);
            fault.Lost.ShouldBeTrue();
            var count = h.Adapter.SubmittedBodies.Count;
            if (busy)
            {
                await h.Queue.FlushIfIdleAsync(h.SessionId, default);
                h.Adapter.SubmittedBodies.Count.ShouldBe(count);
                await h.MarkIdleAsync();
            }
            await h.Queue.FlushIfIdleAsync(h.SessionId, default);
            h.Adapter.SubmittedBodies.Count.ShouldBe(count + 1);
            var confirmed = await Reconcile(current.Id);
            confirmed.State.ShouldBe(LandNotificationState.Confirmed, confirmed.LastErrorCode);
            await using var db = w.Db();
            var queued = await db.SessionQueuedMessages.SingleAsync(m => m.Id == linked.QueueMessageId);
            queued.SourceLandNotificationId.ShouldBe(current.Id);
            queued.ContentDigest.ShouldBe(current.ContentDigest);
            queued.AgentSessionId.ShouldBe(h.SessionId);
            queued.LastDeliveryGeneration.ShouldBe((await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId)).StartedAt);
            var prompt = await db.TranscriptEntries.SingleAsync(t => t.AgentSessionId == h.SessionId
                && t.Sequence == confirmed.ConfirmingPromptSequence);
            prompt.Kind.ShouldBe(TranscriptKinds.UserPrompt);
            PromptSubmissionMatch.IsCompleteIn(current.Body, prompt.Text!).ShouldBeTrue();
            await Reconcile(current.Id);
            var task = await db.AgentTasks.SingleAsync(t => t.Id == current.TaskId);
            Events(await w.Get(task)).Single(e => e.Phase == "caller-delivery").OperationId.ShouldBe(current.Id);
        }

        var partial = await Reconcile((await Seed()).Id);
        await using var read = w.Db();
        var row = await read.SessionQueuedMessages.SingleAsync(m => m.Id == partial.QueueMessageId);
        row.Status = QueuedMessageStatus.Sent;
        row.DeliveryAttempts = 1;
        row.LastDeliveryBaselineSequence = await h.CurrentTranscriptMaxSequenceAsync();
        row.LastDeliveryStartedAt = DateTime.UtcNow;
        await read.SaveChangesAsync();
        var sibling = await AgentTaskReplyIntegrationTests.SeedSessionAsync(w.Root, w.Connection);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, partial.Body[..^22]);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, partial.Body, sessionId: sibling);
        var target = await read.AgentTasks.SingleAsync(t => t.Id == partial.TaskId);
        (await Reconcile(partial.Id)).ConfirmedAt.ShouldBeNull();
        (await w.Get(target)).GetProperty("delivery").GetString().ShouldBe("unknown");
        var sequence = await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, partial.Body);
        (await Reconcile(partial.Id)).ConfirmingPromptSequence.ShouldBe(sequence);
        (await w.Get(target)).GetProperty("delivery").GetString().ShouldBe("confirmed");
    }
}
