using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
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
    public Task C2944_ack_locks_reverse_page_in_task_order(CancellationToken ct) =>
        AssertAckLockOrderAsync(twoTasks: true, ct);

    [Test]
    public Task C2944_ack_locks_task_before_caller_session(CancellationToken ct) =>
        AssertAckLockOrderAsync(twoTasks: false, ct);

    private static async Task AssertAckLockOrderAsync(bool twoTasks, CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var harness = await ClaudeDialogFixture.CreateBridgeAsync(
            new BridgeQueueHarness.HarnessOptions { ConnectionString = schema.ConnectionString });
        // Put the higher task first in both queue sequence and message ID order.
        var low = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var high = Guid.Parse("00000000-0000-0000-0000-000000000002");
        if (twoTasks)
            await SeedCompletionAsync(harness, "Review written.", high, low, ct);
        await SeedCompletionAsync(harness, "Plan written.", low, high, ct);
        var reader = await ReaderAsync(harness, ct);
        var page = await harness.Queue.CollectCallerNotesAsync(reader, 2, ct);
        var ids = page.Notes.Select(n => n.Id).ToArray();
        ids.ShouldBe(twoTasks ? new[] { low, high } : new[] { high });

        // A finding reserves the lower task before the higher one. Reset reserves the
        // child before the caller. In either case hold the first lock until ack is waiting.
        await using var db = harness.CreateObserverContext();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        (await new EfRowLocks(db).LockForNoKeyUpdateAsync<AgentTask>(low, ct)).ShouldBeTrue();
        CallerNoteAckDto result;
        var ack = harness.Queue.AcknowledgeCallerNotesAsync(reader, ids, page.LeaseUntil!.Value, ct);
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(10));
            await using var blocked = new NpgsqlCommand("""
                SELECT EXISTS (SELECT FROM pg_locks WHERE NOT granted
                    AND pg_backend_pid() = ANY(pg_blocking_pids(pid)))
                """, (NpgsqlConnection)db.Database.GetDbConnection());
            while (await blocked.ExecuteScalarAsync(wait.Token) is not true)
            {
                ack.IsCompleted.ShouldBeFalse("ack must wait for the lower task");
                await Task.Delay(10, wait.Token);
            }

            // Probe the second lock without making PostgreSQL choose a deadlock victim.
            var available = twoTasks
                ? db.Database.SqlQuery<Guid>($"""SELECT "Id" FROM "AgentTasks" WHERE "Id" = {high} FOR NO KEY UPDATE SKIP LOCKED""")
                : db.Database.SqlQuery<Guid>($"""SELECT "Id" FROM "AgentSessions" WHERE "Id" = {harness.SessionId} FOR NO KEY UPDATE SKIP LOCKED""");
            (await available.ToListAsync(ct)).ShouldHaveSingleItem(twoTasks
                ? "ack already holds the higher task while waiting for the lower one"
                : "ack already holds the caller session while waiting for its child");
        }
        finally
        {
            await tx.RollbackAsync(CancellationToken.None);
            result = await ack;
        }
        result.Received.ShouldBe(ids);
        (await OwedAsync(harness, low, ct)).ShouldBeFalse();
        if (twoTasks) (await OwedAsync(harness, high, ct)).ShouldBeFalse();
    }

    [Test]
    public async Task C2944_receipt_failure_keeps_the_whole_ack_retryable(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var harness = await ClaudeDialogFixture.CreateBridgeAsync(
            new BridgeQueueHarness.HarnessOptions { ConnectionString = schema.ConnectionString });
        var taskId = await SeedCompletionAsync(harness, "Plan written.", ct);
        var reader = await ReaderAsync(harness, ct);
        var page = await harness.Queue.CollectCallerNotesAsync(reader, 1, ct);
        var id = page.Notes.ShouldHaveSingleItem().Id;
        var lease = page.LeaseUntil.ShouldNotBeNull();
        Task<CallerNoteAckDto> AckAsync() =>
            harness.Queue.AcknowledgeCallerNotesAsync(reader, [id], lease, ct);

        // Interrupt the receipt write after the queue update has run.
        await using var db = harness.CreateObserverContext();
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "AgentTasks" ADD CONSTRAINT reject_receipt CHECK ("ReceivedReportCompletedAt" IS NULL)
            """, ct);
        var error = await Should.ThrowAsync<PostgresException>(() => AckAsync());
        error.ConstraintName.ShouldBe("reject_receipt");
        (await OwedAsync(harness, taskId, ct)).ShouldBeTrue();
        var pending = await ReloadAsync(harness, id, ct);
        pending.Status.ShouldBe(QueuedMessageStatus.Pending);
        pending.HoldUntil.ShouldBe(lease);

        await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "AgentTasks" DROP CONSTRAINT reject_receipt""", ct);
        (await AckAsync()).Received.ShouldBe([id]);
        (await OwedAsync(harness, taskId, ct)).ShouldBeFalse();
        (await AckAsync()).NotTaken.ShouldBe([id]);
    }

    [Test]
    [Timeout(40_000)] // R11: about 2x the 17.5 s loaded run (10.7 s unloaded)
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

        var reader = await ReaderAsync(harness, ct);
        var page = await harness.Queue.CollectCallerNotesAsync(reader, 2, ct);
        page.Notes.Select(n => n.Body).ShouldBe([report, "check note"]);
        page.Notes[0].SourceTaskId.ShouldBe(taskId);
        page.Remaining.ShouldBe(2, "the settings note and the parked note are still pending");
        page.WithholdReason.ShouldBe(DialogDeliveryAdmission.AdoptedSession);
        page.LeaseUntil.ShouldNotBeNull().ShouldBeGreaterThan(harness.Now);
        (await ReloadAsync(harness, page.Notes[1].Id, ct)).Status.ShouldBe(QueuedMessageStatus.Pending,
            "collect alone marks nothing received");

        // A second collect while the first page is leased shows only the rest, never the page twice.
        var rest = await harness.Queue.CollectCallerNotesAsync(reader, 10, ct);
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
        var other = C544World.Session(Guid.NewGuid(), "other", harness.Now);
        await using (var db = harness.CreateObserverContext())
        {
            db.AgentSessions.Add(other);
            await db.SaveChangesAsync(ct);
        }
        var foreign = await harness.Queue.AcknowledgeCallerNotesAsync(
            (other.Id, SessionGeneration.Normalize(other.StartedAt)), [third], rest.LeaseUntil!.Value, ct);
        foreign.Received.ShouldBeEmpty();
        (await ReloadAsync(harness, third, ct)).Status.ShouldBe(QueuedMessageStatus.Pending);

        var ack = await harness.Queue.AcknowledgeCallerNotesAsync(reader, page.Notes.Select(n => n.Id).ToList(),
            page.LeaseUntil!.Value, ct);
        ack.Received.ShouldBe([page.Notes[0].Id]);
        ack.NotTaken.ShouldBe([second]);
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
        var next = await harness.Queue.CollectCallerNotesAsync(reader, 10, ct);
        next.Notes.ShouldBeEmpty();
        next.Remaining.ShouldBe(2);

        // An unacknowledged page is never lost: after its lease it is collectable again.
        await using (var db = harness.CreateObserverContext())
            await db.SessionQueuedMessages.Where(m => m.Id == third)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.HoldUntil, harness.Now.AddSeconds(-1)), ct);
        (await harness.Queue.CollectCallerNotesAsync(reader, 10, ct)).Notes.Select(n => n.Id).ShouldBe([third]);
        (await ReloadAsync(harness, parked, ct)).Status.ShouldBe(QueuedMessageStatus.Pending,
            "a row with an earlier typing attempt stays with the delivery path");

        harness.Adapter.Inputs.ShouldBeEmpty();
        harness.Adapter.SubmittedBodies.ShouldBeEmpty();
        harness.Adapter.ConditionalInputs.ShouldBeEmpty();

        harness.Adapter.DialogAdopted = false;
        (await harness.Queue.ReadNotesWithheldAsync(harness.SessionId, ct)).ShouldBeNull();
    }

    /// <summary>
    /// Review c5221b07 D-1/D-2. Collect and acknowledge share one test: operator, channel, mention,
    /// supervision and scheduled turns, runtime-keyed rows and deferred original work are never
    /// collected and never taken by an acknowledgement. An acknowledgement takes only rows the page's
    /// own lease handed out: a note held for another reason is not taken. A lease that ran out while
    /// the caller was reading still takes its untyped, unchanged rows; once another collect has
    /// re-leased them, only that page takes them.
    /// </summary>
    [Test]
    [Timeout(20_000)] // R11: 1.6 s measured, mostly isolated-schema setup; headroom for a loaded host
    public async Task C2719_only_collectable_notes_the_page_handed_out_are_taken(CancellationToken ct)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var harness = await ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions
        {
            ConnectionString = schema.ConnectionString,
            TimeProvider = clock,
            QueueClockOptIn = QueueTestClock.WithoutQueueTimers("Expire a caller-note lease at an exact time."),
        });
        harness.Adapter.DialogAdopted = true;

        var excluded = new List<Guid>();
        foreach (var origin in new[] { QueuedMessageOrigin.Ui, QueuedMessageOrigin.Channel, QueuedMessageOrigin.Mention,
                     QueuedMessageOrigin.Supervision, QueuedMessageOrigin.Scheduled })
            excluded.Add(await SeedAsync(harness, origin, origin + " turn", _ => { }, ct));
        excluded.Add(await SeedAsync(harness, QueuedMessageOrigin.System, "resume note", m => m.RuntimeActionKey = "resume:c2719", ct));
        excluded.Add(await SeedAsync(harness, QueuedMessageOrigin.System, "deferred original work",
            m => m.DeferredFromRunAttemptId = Guid.NewGuid(), ct));
        // Whole seconds: the column keeps microseconds, so the comparison below is exact.
        var held30 = harness.Now.AddMinutes(30);
        var heldUntil = new DateTime(held30.Ticks - held30.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        var held = await SeedAsync(harness, QueuedMessageOrigin.Delegation, "completion held for distillation",
            m => m.HoldUntil = heldUntil, ct);
        var open = await SeedAsync(harness, QueuedMessageOrigin.Check, "check note", _ => { }, ct);

        var reader = await ReaderAsync(harness, ct);
        var page = await harness.Queue.CollectCallerNotesAsync(reader, 50, ct);
        page.Notes.Select(n => n.Id).ShouldBe([open]);
        var lease = page.LeaseUntil.ShouldNotBeNull();

        // The authenticated request waited for the queue while this session resumed.
        var prior = (reader.SessionId, reader.StandingGeneration?.AddSeconds(-1));
        await Should.ThrowAsync<ForbiddenException>(() => harness.Queue.CollectCallerNotesAsync(prior, 1, ct));
        await Should.ThrowAsync<ForbiddenException>(() => harness.Queue.AcknowledgeCallerNotesAsync(prior, [open], lease, ct));

        var ack = await harness.Queue.AcknowledgeCallerNotesAsync(reader, [.. excluded, held, open], lease, ct);
        ack.Received.ShouldBe([open]);
        ack.NotTaken.ShouldBe([.. excluded, held]);
        foreach (var id in excluded)
            (await ReloadAsync(harness, id, ct)).Status.ShouldBe(QueuedMessageStatus.Pending, "an excluded row keeps its typed delivery");
        var stillHeld = await ReloadAsync(harness, held, ct);
        stillHeld.Status.ShouldBe(QueuedMessageStatus.Pending, "a note held for another reason was never handed out");
        stillHeld.HoldUntil.ShouldBe(heldUntil);

        // The lease runs out while the caller is still reading: the untyped, unchanged rows are still taken.
        var late = await SeedAsync(harness, QueuedMessageOrigin.System, "late note", _ => { }, ct);
        var latePage = await harness.Queue.CollectCallerNotesAsync(reader, 50, ct);
        latePage.Notes.Select(n => n.Id).ShouldBe([late]);
        clock.Advance(SessionMessageQueueService.CallerNoteLease + TimeSpan.FromSeconds(1));
        (await harness.Queue.AcknowledgeCallerNotesAsync(reader, [late], latePage.LeaseUntil!.Value, ct))
            .Received.ShouldBe([late]);

        // Once another collect re-leased an expired page, only the new page takes its rows; nothing is lost.
        var again = await SeedAsync(harness, QueuedMessageOrigin.Check, "again note", _ => { }, ct);
        var first = await harness.Queue.CollectCallerNotesAsync(reader, 50, ct);
        first.Notes.Select(n => n.Id).ShouldBe([again]);
        clock.Advance(SessionMessageQueueService.CallerNoteLease + TimeSpan.FromSeconds(1));
        var second = await harness.Queue.CollectCallerNotesAsync(reader, 50, ct);
        second.Notes.Select(n => n.Id).ShouldBe([again]);
        var stale = await harness.Queue.AcknowledgeCallerNotesAsync(reader, [again], first.LeaseUntil!.Value, ct);
        stale.Received.ShouldBeEmpty();
        stale.NotTaken.ShouldBe([again]);
        (await ReloadAsync(harness, again, ct)).Status.ShouldBe(QueuedMessageStatus.Pending);
        (await harness.Queue.AcknowledgeCallerNotesAsync(reader, [again], second.LeaseUntil!.Value, ct))
            .Received.ShouldBe([again]);

        harness.Adapter.Inputs.ShouldBeEmpty();
        harness.Adapter.SubmittedBodies.ShouldBeEmpty();
    }

    private static async Task<(Guid SessionId, DateTime? StandingGeneration)> ReaderAsync(
        BridgeQueueHarness harness, CancellationToken ct)
    {
        await using var db = harness.CreateObserverContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == harness.SessionId, ct);
        return (session.Id, session.StartedAt);
    }

    private static async Task<Guid> SeedAsync(BridgeQueueHarness harness, QueuedMessageOrigin origin, string body,
        Action<SessionQueuedMessage> shape, CancellationToken ct)
    {
        await using var db = harness.CreateObserverContext();
        var sequence = ((await db.SessionQueuedMessages.Where(m => m.AgentSessionId == harness.SessionId)
            .MaxAsync(m => (long?)m.Sequence, ct)) ?? 0) + 1;
        var row = new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = harness.SessionId, Sequence = sequence, Origin = origin, Body = body,
            CreatedAt = harness.Now.AddMinutes(-5), Status = QueuedMessageStatus.Pending,
        };
        shape(row);
        db.SessionQueuedMessages.Add(row);
        await db.SaveChangesAsync(ct);
        return row.Id;
    }

    private static Task<Guid> SeedCompletionAsync(BridgeQueueHarness harness, string report, CancellationToken ct) =>
        SeedCompletionAsync(harness, report, Guid.NewGuid(), Guid.NewGuid(), ct);

    private static async Task<Guid> SeedCompletionAsync(
        BridgeQueueHarness harness, string report, Guid id, Guid messageId, CancellationToken ct)
    {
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
            Id = messageId, AgentSessionId = harness.SessionId, Sequence = sequence, SourceTaskId = id,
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
