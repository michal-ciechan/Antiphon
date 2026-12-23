using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Orchestration;
using Microsoft.Extensions.Logging.Abstractions;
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
    public async Task ReportReceipt(CancellationToken ct)
    {
        await using var w = await fixture.WorldAsync();
        var fault = new Fault();
        var flushes = new CompletionNoteFlushQueue();
        await using var workspace = new ReportWorkspace();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = w.Connection, AlwaysOn = false,
            ConfigureServices = services => services.AddSingleton<LandDeliveryBoundary>(fault).AddSingleton(flushes),
        });
        await using var observer = Observer(w);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(1));
        w.Clock.SetUtcNow(clock.GetUtcNow());
        async Task<AgentTaskLandNotification> Reconcile(Guid id)
        {
            await using var db = w.Db();
            await new AgentTaskLandNotificationService(new LandNotificationStore(db), new EfUnitOfWork(db),
                h.Queue, flushes, h.Runtime, clock, fault, timing: observer).ReconcileAsync(id, default);
            await observer.FlushAsync(ct);
            return await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == id);
        }
        async Task<AgentTaskLandNotification> Seed()
        {
            var task = await w.Seed();
            task.AgentSessionId = await AgentTaskReplyIntegrationTests.SeedSessionAsync(w.Root, w.Connection);
            await using var db = w.Db();
            await db.AgentTasks.Where(t => t.Id == task.Id).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.AgentSessionId, task.AgentSessionId)
                .SetProperty(t => t.DispatchedAt, task.CreatedAt), ct);
            await Settle(w, task, observer, true, h.SessionId, workspace);
            var note = await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == task.Id, ct);
            var snapshot = TaskCompletionNotification.TryReadSnapshot(note.CompletionSnapshotJson).ShouldNotBeNull();
            snapshot.SourceEventId.ShouldBe(note.SourceEventId);
            (await db.AgentTaskEvents.SingleAsync(e => e.Id == note.SourceEventId, ct)).LoadAttempt.ShouldBe(1);
            return note;
        }

        var note = await Seed();
        var failed = await Reconcile(note.Id);
        failed.QueueMessageId.ShouldBeNull();
        failed.State.ShouldBe(LandNotificationState.RetryPending);
        failed.ConfirmedAt.ShouldBeNull();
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
                // Await the very same consumer the hosted sweep invokes, while the caller is Working.
                await h.Queue.FlushIfIdleAsync(h.SessionId, ct);
                await using var check = w.Db();
                var pending = await check.SessionQueuedMessages.SingleAsync(m => m.Id == linked.QueueMessageId, ct);
                pending.Status.ShouldBe(QueuedMessageStatus.Pending);
                pending.DeliveryAttempts.ShouldBe(0);
                h.Adapter.SubmittedBodies.Count.ShouldBe(count);
                (await Reconcile(current.Id)).ConfirmedAt.ShouldBeNull();
                var child = await check.AgentTasks.SingleAsync(t => t.Id == current.TaskId, ct);
                (await w.Get(child)).GetProperty("delivery").GetString().ShouldBe("unknown");
                await h.MarkIdleAsync();
            }
            var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var insert = h.Adapter.OnSubmitted!;
            h.Adapter.OnSubmitted = async text => { await insert(text); submitted.TrySetResult(); };
            using var worker = new CompletionNoteWorkHostedService(h.Provider.GetRequiredService<IServiceScopeFactory>(),
                flushes, new SpecialistFailureQueue(), clock, NullLogger<CompletionNoteWorkHostedService>.Instance);
            await worker.StartAsync(ct);
            try
            {
                await submitted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                var gate = h.Queue.GetLock(h.SessionId);
                await gate.WaitAsync(ct);
                gate.Release();
            }
            finally { await worker.StopAsync(ct); h.Adapter.OnSubmitted = insert; }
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
            var rendering = TaskCompletionNotification.TryReadDelivery(confirmed.CompletionDeliveryJson).ShouldNotBeNull();
            rendering.MemberQueueIds.ShouldContain(queued.Id);
            PromptSubmissionMatch.IsCompleteIn(rendering.WireText, prompt.Text!).ShouldBeTrue();
            await Reconcile(current.Id);
            var task = await db.AgentTasks.SingleAsync(t => t.Id == current.TaskId);
            var receipt = await w.Get(task);
            Events(receipt).Single(e => e.Phase == "caller-delivery").OperationId.ShouldBe(current.Id);
            receipt.GetProperty("delivery").GetString().ShouldBe("confirmed");
        }

        // A complete prompt can arrive after a later attempt has already taken over.
        var delayed = await Seed();
        var partial = await Reconcile(delayed.Id);
        await using var read = w.Db();
        var row = await read.SessionQueuedMessages.SingleAsync(m => m.Id == partial.QueueMessageId);
        var stored = await read.AgentTaskLandNotifications.SingleAsync(n => n.Id == partial.Id, ct);
        stored.CompletionDeliveryJson = System.Text.Json.JsonSerializer.Serialize(new TaskCompletionNotification.Delivery(
            1, "raw", partial.Body, partial.Body, TaskCompletionNotification.Sha256(partial.Body), [row.Id],
            null, null, DateTime.UtcNow), System.Text.Json.JsonSerializerOptions.Web);
        row.Status = QueuedMessageStatus.Sent;
        row.DeliveryAttempts = 1;
        row.LastDeliveryBaselineSequence = await h.CurrentTranscriptMaxSequenceAsync();
        row.LastDeliveryStartedAt = DateTime.UtcNow;
        row.LastDeliveryGeneration = (await read.AgentSessions.SingleAsync(s => s.Id == h.SessionId, ct)).StartedAt;
        await read.SaveChangesAsync();
        var sibling = await AgentTaskReplyIntegrationTests.SeedSessionAsync(w.Root, w.Connection);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, partial.Body[..^22]);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, partial.Body, sessionId: sibling);
        var target = await read.AgentTasks.SingleAsync(t => t.Id == partial.TaskId);
        (await Reconcile(partial.Id)).ConfirmedAt.ShouldBeNull();
        (await w.Get(target)).GetProperty("delivery").GetString().ShouldBe("unknown");
        target.Attempt = 2;
        target.AgentSessionId = await AgentTaskReplyIntegrationTests.SeedSessionAsync(w.Root, w.Connection);
        target.Status = AgentTaskStatus.Working;
        target.CompletedAt = null;
        target.Result = null;
        target.ResultFilePath = null;
        target.DispatchedAt = w.Now.UtcDateTime;
        await read.SaveChangesAsync(ct);
        await Settle(w, target, observer, true, h.SessionId, workspace, expectedNotes: 2);
        var newer = await read.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == target.Id && n.Id != partial.Id, ct);
        newer.SourceEventId.ShouldNotBe(partial.SourceEventId);
        newer.ConfirmedAt.ShouldBeNull();
        await ExpireLoadAsync(w, target.Id, partial.SourceEventId, ct);
        var sequence = await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, partial.Body);
        (await Reconcile(partial.Id)).ConfirmingPromptSequence.ShouldBe(sequence);
        var view = await w.Get(target);
        var delivery = Events(view).Single(e => e.Phase == "caller-delivery");
        delivery.Attempt.ShouldBe(1);
        delivery.OperationId.ShouldBe(partial.Id);
        view.GetProperty("delivery").GetString().ShouldBe("unknown");
    }
}
