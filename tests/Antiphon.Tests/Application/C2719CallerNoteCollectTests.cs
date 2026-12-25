using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2719 item 2. An adopted session whose notes are withheld collects them itself: oldest
/// first, a bounded page with the rest counted, nothing typed into its terminal. A collected page
/// is leased so the flush cannot type it while it is being printed; it is marked received only by
/// the acknowledgement; a note typed in the meantime is not acknowledged twice and is not shown
/// again; an unacknowledged page comes back after its lease. A collected completion report closes
/// the owed report through the existing parent-read receipt.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
public class C2719CallerNoteCollectTests
{
    [Test]
    [Timeout(180_000)]
    public async Task C2719_AdoptedCallerCollectsHeldNotesWithoutTyping(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var harness = await ClaudeDialogFixture.CreateBridgeAsync(
            new BridgeQueueHarness.HarnessOptions { ConnectionString = schema.ConnectionString });
        await harness.InsertStoreVisibleTurnAsync("earlier operator prompt", "earlier reply");
        harness.Adapter.DialogAdopted = true;

        // Item 1's read: the caller's session names its withhold.
        (await harness.Queue.ReadNotesWithheldAsync(harness.SessionId, ct))
            .ShouldBe(DialogDeliveryAdmission.AdoptedSession);

        var report = "[task 1234abcd done]\n\nPlan written.";
        var taskId = await SeedCompletionAsync(harness, report, ct);
        var second = (await harness.Queue.EnqueueAsync(harness.SessionId, "check note", MessageSendMode.WhenIdle, ct, QueuedMessageOrigin.Check))
            .Messages.Single(m => m.Body == "check note").Id;
        var third = (await harness.Queue.EnqueueAsync(harness.SessionId, "settings note", MessageSendMode.WhenIdle, ct, QueuedMessageOrigin.System))
            .Messages.Single(m => m.Body == "settings note").Id;
        var parked = await harness.SeedPendingMessageAsync("parked note", deliveryAttempts: 3);
        (await OwedAsync(harness, taskId, ct)).ShouldBeTrue();

        var page = await harness.Queue.CollectCallerNotesAsync(harness.SessionId, 2, ct);
        page.Notes.Select(n => n.Body).ShouldBe([report, "check note"]);
        page.Notes[0].SourceTaskId.ShouldBe(taskId);
        page.Remaining.ShouldBe(2, "the settings note and the parked note are still pending");
        page.WithholdReason.ShouldBe(DialogDeliveryAdmission.AdoptedSession);
        page.LeaseUntil.ShouldNotBeNull().ShouldBeGreaterThan(harness.Now);
        (await ReloadAsync(harness, page.Notes[1].Id, ct)).Status.ShouldBe(QueuedMessageStatus.Pending,
            "collect alone marks nothing received");

        // A second collect while the first page is leased shows only the rest, never the page twice.
        var rest = await harness.Queue.CollectCallerNotesAsync(harness.SessionId, 10, ct);
        rest.Notes.Select(n => n.Id).ShouldBe([third]);
        rest.Remaining.ShouldBe(3);

        // The withhold lifts while the pages are being printed: the flush must not type a leased note.
        harness.Adapter.DialogAdopted = false;
        await harness.Queue.OnTurnEndAsync(harness.SessionId, ct);
        harness.Adapter.SubmittedBodies.ShouldBeEmpty();
        harness.Adapter.Inputs.ShouldBeEmpty();
        harness.Adapter.DialogAdopted = true;

        // The check note was typed in the meantime (an operator's send-now).
        await using (var db = harness.CreateObserverContext())
            await db.SessionQueuedMessages.Where(m => m.Id == second).ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, QueuedMessageStatus.Sent)
                .SetProperty(m => m.SentAt, harness.Now)
                .SetProperty(m => m.DeliveryAttempts, 1), ct);

        // Another session cannot acknowledge this session's notes.
        var foreign = await harness.Queue.AcknowledgeCallerNotesAsync(Guid.NewGuid(), [third], ct);
        foreign.Received.ShouldBeEmpty();
        (await ReloadAsync(harness, third, ct)).Status.ShouldBe(QueuedMessageStatus.Pending);

        var ack = await harness.Queue.AcknowledgeCallerNotesAsync(harness.SessionId, page.Notes.Select(n => n.Id).ToList(), ct);
        ack.Received.ShouldBe([page.Notes[0].Id]);
        ack.AlreadyHandled.ShouldBe([second]);
        var received = await ReloadAsync(harness, page.Notes[0].Id, ct);
        received.Status.ShouldBe(QueuedMessageStatus.Sent);
        received.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        received.HoldUntil.ShouldBeNull();
        received.DeliveryAttempts.ShouldBe(0, "nothing was typed");
        (await ReloadAsync(harness, second, ct)).DeliveryAttempts.ShouldBe(1, "the typed row is left as the queue wrote it");

        // The report reached its caller by the supported route: the owed report is closed.
        (await OwedAsync(harness, taskId, ct)).ShouldBeFalse();
        await using (var db = harness.CreateObserverContext())
        {
            var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct);
            task.ReceivedReportCompletedAt.ShouldBe(task.CompletedAt);
            task.ReceivedReportSessionId.ShouldBe(harness.SessionId);
            task.ReceivedReportPromptSequence.ShouldBeNull();
        }

        // Neither the received note nor the typed one is shown again; the settings note is still leased.
        var next = await harness.Queue.CollectCallerNotesAsync(harness.SessionId, 10, ct);
        next.Notes.ShouldBeEmpty();
        next.Remaining.ShouldBe(2);

        // An unacknowledged page is never lost: after its lease it is collectable again.
        await using (var db = harness.CreateObserverContext())
            await db.SessionQueuedMessages.Where(m => m.Id == third)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.HoldUntil, harness.Now.AddSeconds(-1)), ct);
        (await harness.Queue.CollectCallerNotesAsync(harness.SessionId, 10, ct)).Notes.Select(n => n.Id).ShouldBe([third]);
        (await ReloadAsync(harness, parked, ct)).Status.ShouldBe(QueuedMessageStatus.Pending,
            "a row with an earlier typing attempt stays with the delivery path");

        harness.Adapter.Inputs.ShouldBeEmpty();
        harness.Adapter.SubmittedBodies.ShouldBeEmpty();
        harness.Adapter.ConditionalInputs.ShouldBeEmpty();

        harness.Adapter.DialogAdopted = false;
        (await harness.Queue.ReadNotesWithheldAsync(harness.SessionId, ct)).ShouldBeNull();
    }

    private static async Task<Guid> SeedCompletionAsync(BridgeQueueHarness harness, string report, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var now = harness.Now;
        await using var db = harness.CreateObserverContext();
        db.AgentTasks.Add(new AgentTask
        {
            Id = id, RootTaskId = id, Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Plan,
            Title = "Held report", Goal = "Plan", WorkingDirectory = harness.TempRoot,
            Status = AgentTaskStatus.Succeeded, Result = report, ReplyTo = AgentTaskReplyTo.Session,
            ParentSessionId = harness.SessionId, CreatedAt = now.AddHours(-2), CompletedAt = now.AddMinutes(-30),
        });
        var sequence = ((await db.SessionQueuedMessages.Where(m => m.AgentSessionId == harness.SessionId)
            .MaxAsync(m => (long?)m.Sequence, ct)) ?? 0) + 1;
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = harness.SessionId, Sequence = sequence, SourceTaskId = id,
            ConversationKey = $"task:{id:N}", Origin = QueuedMessageOrigin.Delegation, Body = report,
            ContentDigest = DelegationNoteDigest.Compute(report), CreatedAt = now.AddMinutes(-29),
            Status = QueuedMessageStatus.Pending,
        });
        await db.SaveChangesAsync(ct);
        return id;
    }

    private static async Task<bool> OwedAsync(BridgeQueueHarness harness, Guid taskId, CancellationToken ct)
    {
        await using var db = harness.CreateObserverContext();
        return await CallerWakeStore.OwedReports(db, harness.Now, harness.SessionId).AnyAsync(t => t.Id == taskId, ct);
    }

    private static async Task<SessionQueuedMessage> ReloadAsync(
        BridgeQueueHarness harness, Guid messageId, CancellationToken ct)
    {
        await using var db = harness.CreateObserverContext();
        return await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == messageId, ct);
    }
}
