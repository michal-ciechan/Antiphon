using System.Diagnostics;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2878: one call cancels the stale notes of a session that got nothing for days. The preview counts, the confirmation
/// takes exactly the counted rows.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
public class C2878PruneTests
{
    private const string Text = "text that a preview must not show";
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Test]
    public async Task C2878_Only_stale_untyped_notes_of_Antiphon_are_canceled_and_the_rest_is_counted()
    {
        await using var h = await BridgeQueueHarness.CreateAsync();
        var ended = await TaskAsync(h, AgentTaskStatus.Succeeded, null);
        var asking = await TaskAsync(h, AgentTaskStatus.Blocked, null);
        var own = await TaskAsync(h, AgentTaskStatus.Working, h.SessionId);
        var stale = new List<Guid>
        {
            await RowAsync(h, QueuedMessageOrigin.Delegation, m => m.SourceTaskId = ended),
            await RowAsync(h, QueuedMessageOrigin.Check, m => m.SourceTaskId = asking),
            await RowAsync(h, QueuedMessageOrigin.System, m => m.CreatedAt = h.Now.AddDays(-10)),
            await RowAsync(h, QueuedMessageOrigin.System, m => m.HoldUntil = h.Now.AddMinutes(-1)),
            await LandRowAsync(h, ended, LandNotificationKind.Outcome, AgentTaskEventType.Landed),
            await LandRowAsync(h, ended, LandNotificationKind.TaskCompletion, AgentTaskEventType.Completed),
        };
        var stay = new Dictionary<string, List<Guid>>
        {
            ["attempted"] =
            [
                await RowAsync(h, QueuedMessageOrigin.System, m => m.DeliveryAttempts = 1),
                await RowAsync(h, QueuedMessageOrigin.System, m => m.LastDeliveryStartedAt = h.Now.AddDays(-1)),
                await RowAsync(h, QueuedMessageOrigin.System, m => m.DeliveryVerdict = DeliveryVerdict.NoTranscriptRecord),
            ],
            ["claimed"] =
            [
                await RowAsync(h, QueuedMessageOrigin.Supervision, _ => { }),
                await RowAsync(h, QueuedMessageOrigin.System, m => m.RuntimeActionKey = "restart:" + Guid.NewGuid()),
                await RowAsync(h, QueuedMessageOrigin.Delegation, m => (m.ExecutionTaskId, m.SourceTaskId) = (own, ended)),
                await RowAsync(h, QueuedMessageOrigin.Delegation, m => m.SourceTaskId = own),
                await RowAsync(h, QueuedMessageOrigin.Delegation, m => m.ConversationKey = $"task-input:{own:D}:{Guid.NewGuid():D}"),
                await RowAsync(h, QueuedMessageOrigin.Scheduled, m => m.CapacityWaitId = Guid.NewGuid()),
            ],
            ["held"] = [await RowAsync(h, QueuedMessageOrigin.Check, m => m.HoldUntil = h.Now.AddMinutes(5))],
            ["newer"] = [await RowAsync(h, QueuedMessageOrigin.System, m => m.CreatedAt = h.Now.AddHours(-23))],
            ["OpenTask"] = [await RowAsync(h, QueuedMessageOrigin.Delegation, m => m.SourceTaskId = asking)],
            ["Land"] =
            [
                await LandRowAsync(h, ended, LandNotificationKind.Outcome, AgentTaskEventType.LandRefused),
                await LandRowAsync(h, ended, LandNotificationKind.Held, AgentTaskEventType.LandRequested),
                await LandRowAsync(h, ended, LandNotificationKind.Aged, AgentTaskEventType.LandAged),
                await LandRowAsync(h, ended, LandNotificationKind.Conflict, AgentTaskEventType.Warning),
            ],
            ["SupervisionNotice"] = [await RowAsync(h, QueuedMessageOrigin.Supervision, m => m.SourceTaskSupervisionNoticeId = Guid.NewGuid())],
            ["Ui"] = [await RowAsync(h, QueuedMessageOrigin.Ui, _ => { })],
            ["Channel"] = [await RowAsync(h, QueuedMessageOrigin.Channel, _ => { })],
            ["Mention"] = [await RowAsync(h, QueuedMessageOrigin.Mention, _ => { })],
            ["Scheduled"] = [await RowAsync(h, QueuedMessageOrigin.Scheduled, _ => { })],
        };

        var preview = await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(), "tester", Ct);

        preview.Count.ShouldBe(6);
        preview.Kinds.Select(k => (k.Kind, k.Count)).ShouldBe([("Check", 1), ("Delegation", 3), ("System", 2)]);
        preview.Kinds.Single(k => k.Kind == "System").Ages.ShouldBe(
            new Dictionary<string, int> { ["7to30d"] = 1, ["1to7d"] = 1 }, ignoreOrder: true);
        (preview.Oldest < h.Now.AddDays(-9), preview.Newest > h.Now.AddDays(-3)).ShouldBe((true, true));
        preview.Kept.OrderBy(k => k.Key).ShouldBe(stay.ToDictionary(s => s.Key, s => s.Value.Count).OrderBy(k => k.Key));
        preview.CanceledAt.ShouldBeNull();
        JsonSerializer.Serialize(preview).ShouldNotContain(Text);
        (await StatusesAsync(h)).Values.ShouldAllBe(s => s == QueuedMessageStatus.Pending);

        var late = await RowAsync(h, QueuedMessageOrigin.System, _ => { });
        var done = await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(Confirm: preview.Confirm, Reason: "stale"), "tester", Ct);

        (done.Count, done.CanceledAt is null, done.Confirm).ShouldBe((6, false, null));
        var after = await StatusesAsync(h);
        after.Where(r => r.Value == QueuedMessageStatus.Canceled).Select(r => r.Key).ShouldBe(stale, ignoreOrder: true);
        after[late].ShouldBe(QueuedMessageStatus.Pending, "it came after the preview");

        var canceled = await h.Queue.ListCanceledNotesAsync(h.SessionId, 0, 50, Ct);
        canceled.Messages.Select(m => m.Id).ShouldBe(stale);
        canceled.Messages.ShouldAllBe(m => m.Body == Text && m.CanceledAt == done.CanceledAt
            && m.Record!.Contains("6 waiting note(s) canceled by tester. Reason: stale"));
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    [Arguments("Ui", QueuedMessageOrigin.Ui)]
    [Arguments("channel", QueuedMessageOrigin.Channel)]
    [Arguments("Mention", QueuedMessageOrigin.Mention)]
    [Arguments("Scheduled", QueuedMessageOrigin.Scheduled)]
    [Arguments("OpenTask", QueuedMessageOrigin.Delegation)]
    [Arguments("Land", QueuedMessageOrigin.Delegation)]
    [Arguments("SupervisionNotice", QueuedMessageOrigin.Supervision)]
    public async Task C2878_A_kind_that_stays_is_canceled_when_it_is_named(string name, QueuedMessageOrigin origin)
    {
        await using var h = await BridgeQueueHarness.CreateAsync();
        var id = name == "Land"
            ? await LandRowAsync(h, await TaskAsync(h, AgentTaskStatus.Succeeded, null), LandNotificationKind.Held, AgentTaskEventType.LandRequested)
            : await RowAsync(h, origin, m => m.SourceTaskSupervisionNoticeId = name == "SupervisionNotice" ? Guid.NewGuid() : null);
        if (name == "OpenTask")
        {
            var asking = await TaskAsync(h, AgentTaskStatus.Blocked, null);
            await using var db = h.CreateObserverContext();
            await db.SessionQueuedMessages.Where(m => m.Id == id).ExecuteUpdateAsync(s => s.SetProperty(m => m.SourceTaskId, asking));
        }
        var typed = await RowAsync(h, origin, m => m.DeliveryAttempts = 1);

        var preview = await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(Include: [name]), "tester", Ct);
        await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(Include: [name], Confirm: preview.Confirm, Reason: "asked"), "tester", Ct);

        var after = await StatusesAsync(h);
        (after[id], after[typed]).ShouldBe((QueuedMessageStatus.Canceled, QueuedMessageStatus.Pending));
    }

    /// <summary>Any other set than the previewed one is refused, with what is there now. A repeated confirmation is answered again.</summary>
    [Test]
    [Arguments("a row was typed")]
    [Arguments("a row was canceled")]
    [Arguments("a row was leased")]
    [Arguments("another age")]
    [Arguments("another kind")]
    public async Task C2878_A_changed_set_is_refused_with_a_fresh_preview(string change)
    {
        await using var h = await BridgeQueueHarness.CreateAsync();
        var first = await RowAsync(h, QueuedMessageOrigin.System, _ => { });
        var second = await RowAsync(h, QueuedMessageOrigin.Check, _ => { });
        await RowAsync(h, QueuedMessageOrigin.Ui, _ => { });
        var preview = await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(), "tester", Ct);
        var request = new PruneQueueRequest(Confirm: preview.Confirm, Reason: "stale");
        await using (var db = h.CreateObserverContext())
        {
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == first);
            if (change == "a row was typed") row.DeliveryAttempts = 1;
            if (change == "a row was canceled") row.Status = QueuedMessageStatus.Canceled;
            if (change == "a row was leased") row.HoldUntil = h.Now.AddMinutes(5);
            if (change == "another age") request = request with { OlderThanHours = 1 };
            if (change == "another kind") request = request with { Include = ["Ui"] };
            await db.SaveChangesAsync();
        }

        var refused = await Should.ThrowAsync<ConflictException>(() => h.Queue.PruneAsync(h.SessionId, request, "tester", Ct));

        refused.Code.ShouldBe("queue_prune_changed");
        (await StatusesAsync(h))[second].ShouldBe(QueuedMessageStatus.Pending);
        var fresh = refused.Extensions!["preview"].ShouldBeOfType<QueuePruneDto>();
        fresh.Count.ShouldBe(change == "another age" ? 2 : change == "another kind" ? 3 : 1);
        var again = request with { Confirm = fresh.Confirm };
        var done = await h.Queue.PruneAsync(h.SessionId, again, "tester", Ct);
        (await StatusesAsync(h))[second].ShouldBe(QueuedMessageStatus.Canceled);

        (await h.Queue.PruneAsync(h.SessionId, again with { Reason = "a second try" }, "tester", Ct)).CanceledAt.ShouldBe(done.CanceledAt);
        await using var verify = h.CreateObserverContext();
        (await verify.AuditRecords.CountAsync(a => a.Summary.Contains(h.SessionId.ToString()))).ShouldBe(1);
    }

    [Test]
    public async Task C2878_Two_thousand_rows_go_in_a_few_statements_and_nothing_is_typed()
    {
        var commands = new FullCommandCounter();
        await using var h = await BridgeQueueHarness.CreateAsync(new BridgeQueueHarness.HarnessOptions
        {
            ConfigureDbContext = o => o.AddInterceptors(commands),
        });
        var ended = await TaskAsync(h, AgentTaskStatus.Succeeded, null);
        await using (var db = h.CreateObserverContext())
        {
            db.SessionQueuedMessages.AddRange(Enumerable.Range(1, 2_000).Select(n => New(h, n,
                (n % 3) switch { 0 => QueuedMessageOrigin.Delegation, 1 => QueuedMessageOrigin.Check, _ => QueuedMessageOrigin.System },
                m => m.SourceTaskId = n % 3 == 2 ? null : ended)));
            await db.SaveChangesAsync();
        }
        var person = await RowAsync(h, QueuedMessageOrigin.Ui, _ => { });

        var clock = Stopwatch.StartNew();
        var preview = await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(), "tester", Ct);
        commands.Reset();
        var done = await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(Confirm: preview.Confirm, Reason: "stale"), "tester", Ct);
        clock.Stop();

        done.Count.ShouldBe(2_000);
        commands.Total.ShouldBeLessThan(25, "the rows are not canceled one by one");
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        (await StatusesAsync(h)).Where(r => r.Value == QueuedMessageStatus.Pending).Select(r => r.Key).ShouldBe([person]);
        h.Adapter.Inputs.ShouldBeEmpty();

        var seen = 0;
        long since = 0;
        for (var page = await h.Queue.ListCanceledNotesAsync(h.SessionId, 0, 100, Ct); ; page = await h.Queue.ListCanceledNotesAsync(h.SessionId, since, 100, Ct))
        {
            seen += page.Messages.Count;
            since = page.NextSince;
            if (!page.Truncated) break;
        }
        seen.ShouldBe(2_000);
    }

    [Test]
    public async Task C2878_A_busy_queue_and_wrong_values_are_refused_and_nothing_changes()
    {
        await using var h = await BridgeQueueHarness.CreateAsync();
        var id = await RowAsync(h, QueuedMessageOrigin.System, _ => { });
        var confirm = (await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(), "tester", Ct)).Confirm;
        foreach (var wrong in new PruneQueueRequest[]
                 {
                     new(OlderThanHours: 0), new(Include: ["Delegation"]), new(Confirm: confirm), new(Confirm: "1.2.x", Reason: "r"),
                     new(Confirm: confirm, Reason: new string('r', 1001)),
                 })
            await Should.ThrowAsync<ValidationException>(() => h.Queue.PruneAsync(h.SessionId, wrong, "tester", Ct));
        await Should.ThrowAsync<NotFoundException>(() => h.Queue.PruneAsync(Guid.NewGuid(), new PruneQueueRequest(), "tester", Ct));

        h.Queue.PruneLockWait = TimeSpan.FromMilliseconds(50);
        var gate = h.Queue.GetLock(h.SessionId);
        await gate.WaitAsync(Ct);
        try
        {
            (await Should.ThrowAsync<ConflictException>(() => h.Queue.PruneAsync(
                h.SessionId, new PruneQueueRequest(Confirm: confirm, Reason: "r"), "tester", Ct))).Code.ShouldBe("session_queue_busy");
        }
        finally { gate.Release(); }
        (await StatusesAsync(h))[id].ShouldBe(QueuedMessageStatus.Pending);
    }

    private static SessionQueuedMessage New(BridgeQueueHarness h, long sequence, QueuedMessageOrigin origin, Action<SessionQueuedMessage> shape)
    {
        var row = new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = h.SessionId, Sequence = sequence, Origin = origin, Body = Text,
            CreatedAt = h.Now.AddDays(-2), Status = QueuedMessageStatus.Pending,
        };
        shape(row);
        return row;
    }

    private static async Task<Guid> RowAsync(BridgeQueueHarness h, QueuedMessageOrigin origin, Action<SessionQueuedMessage> shape)
    {
        await using var db = h.CreateObserverContext();
        var last = await db.SessionQueuedMessages.Where(m => m.AgentSessionId == h.SessionId).MaxAsync(m => (long?)m.Sequence) ?? 0;
        var row = New(h, last + 1, origin, shape);
        db.SessionQueuedMessages.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private static async Task<Guid> LandRowAsync(BridgeQueueHarness h, Guid task, LandNotificationKind kind, AgentTaskEventType type)
    {
        var note = new AgentTaskLandNotification
        {
            Id = Guid.NewGuid(), TaskId = task, SourceEventId = Guid.NewGuid(), Kind = kind, ReplyTo = AgentTaskReplyTo.Session,
            ParentSessionId = h.SessionId, Body = Text, ContentDigest = "d", CreatedAt = h.Now.AddDays(-2),
            NextAttemptAt = h.Now, State = LandNotificationState.AwaitingReceipt,
        };
        await using (var db = h.CreateObserverContext())
        {
            db.AgentTaskEvents.Add(new AgentTaskEvent { Id = note.SourceEventId, AgentTaskId = task, Type = type, At = note.CreatedAt });
            db.AgentTaskLandNotifications.Add(note);
            await db.SaveChangesAsync();
        }
        return await RowAsync(h, QueuedMessageOrigin.Delegation, m => (m.SourceTaskId, m.SourceLandNotificationId) = (task, note.Id));
    }

    private static async Task<Guid> TaskAsync(BridgeQueueHarness h, AgentTaskStatus status, Guid? session)
    {
        var id = Guid.NewGuid();
        await using var db = h.CreateObserverContext();
        db.AgentTasks.Add(new AgentTask
        {
            Id = id, RootTaskId = id, Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Plan, Title = "t", Goal = "g",
            WorkingDirectory = h.TempRoot, Status = status, ReplyTo = AgentTaskReplyTo.Session, AgentSessionId = session,
            ParentSessionId = session is null ? h.SessionId : null, CreatedAt = h.Now.AddDays(-3),
            CompletedAt = status == AgentTaskStatus.Succeeded ? h.Now.AddDays(-2) : null,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task<Dictionary<Guid, QueuedMessageStatus>> StatusesAsync(BridgeQueueHarness h)
    {
        await using var db = h.CreateObserverContext();
        return await db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == h.SessionId)
            .ToDictionaryAsync(m => m.Id, m => m.Status);
    }
}
