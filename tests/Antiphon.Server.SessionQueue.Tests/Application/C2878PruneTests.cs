using System.Diagnostics;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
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
/// CARD-2878: one call cancels the stale notes of a session that got nothing for days. The preview counts, the confirmation
/// takes exactly the counted rows.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
public class C2878PruneTests
{
    internal const string Text = "text that a preview must not show";
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Test]
    public async Task C2878_Only_stale_untyped_notes_of_Antiphon_are_canceled_and_the_rest_is_counted()
    {
        await using var h = await BridgeQueueHarness.CreateAsync();
        var ended = await TaskAsync(h, AgentTaskStatus.Succeeded, null);
        var asking = await TaskAsync(h, AgentTaskStatus.Blocked, null);
        var own = await TaskAsync(h, AgentTaskStatus.Working, h.SessionId);
        Task<Guid> EndedAsync() => TaskAsync(h, AgentTaskStatus.Succeeded, null);
        var stale = new List<Guid>
        {
            await RowAsync(h, QueuedMessageOrigin.Delegation, m => m.SourceTaskId = ended),
            await RowAsync(h, QueuedMessageOrigin.Check, m => m.SourceTaskId = asking),
            await RowAsync(h, QueuedMessageOrigin.System, m => m.CreatedAt = h.Now.AddDays(-10)),
            await RowAsync(h, QueuedMessageOrigin.System, m => m.HoldUntil = h.Now.AddMinutes(-1)),
            await LandRowAsync(h, await EndedAsync(), LandNotificationKind.Outcome, AgentTaskEventType.Landed, waits: false),
            await LandRowAsync(h, await EndedAsync(), LandNotificationKind.Held, AgentTaskEventType.LandRequested, waits: false),
            await LandRowAsync(h, ended, LandNotificationKind.TaskCompletion, AgentTaskEventType.Completed),
            await RowAsync(h, QueuedMessageOrigin.System, m => m.NoteHeader = $"[task {ended:N}"[..14] + " waits for runner server2]"),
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
            ["OpenTask"] =
            [
                await RowAsync(h, QueuedMessageOrigin.Delegation, m => m.SourceTaskId = asking),
                await RowAsync(h, QueuedMessageOrigin.System, m => m.NoteHeader = $"[task {asking:N}"[..14] + " waits for the desktop runner]"),
            ],
            ["FailedLanding"] = [await LandRowAsync(h, await EndedAsync(), LandNotificationKind.Outcome, AgentTaskEventType.LandRefused, waits: false)],
            ["OpenLanding"] =
            [
                await LandRowAsync(h, await EndedAsync(), LandNotificationKind.Held, AgentTaskEventType.LandRequested, waits: true),
                await LandRowAsync(h, await EndedAsync(), LandNotificationKind.Aged, AgentTaskEventType.LandAged, waits: true),
                await LandRowAsync(h, await EndedAsync(), LandNotificationKind.Conflict, AgentTaskEventType.Warning, waits: true),
            ],
            ["Instructions"] =
            [
                await RowAsync(h, QueuedMessageOrigin.System, m => m.NoteHeader = IOrchestratorInstructionsStore.NoteHeader),
                await RowAsync(h, QueuedMessageOrigin.System, m => m.Body = ChannelPreamble.PolicyDriftNotifyBody("AGENTS.md")),
            ],
            ["99"] = [await RowAsync(h, (QueuedMessageOrigin)99, _ => { })],
            ["SupervisionNotice"] = [await RowAsync(h, QueuedMessageOrigin.Supervision, m => m.SourceTaskSupervisionNoticeId = Guid.NewGuid())],
            ["Ui"] = [await RowAsync(h, QueuedMessageOrigin.Ui, _ => { })],
            ["Channel"] = [await RowAsync(h, QueuedMessageOrigin.Channel, _ => { })],
            ["Mention"] = [await RowAsync(h, QueuedMessageOrigin.Mention, _ => { })],
            ["Scheduled"] = [await RowAsync(h, QueuedMessageOrigin.Scheduled, _ => { })],
        };

        var preview = await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(), "tester", Ct);

        preview.Count.ShouldBe(8);
        preview.Kinds.Select(k => (k.Kind, k.Count)).ShouldBe([("Check", 1), ("Delegation", 2), ("Landing", 2), ("System", 3)]);
        preview.Kinds.Single(k => k.Kind == "System").Ages.ShouldBe(
            new Dictionary<string, int> { ["7to30d"] = 1, ["1to7d"] = 2 }, ignoreOrder: true);
        (preview.Oldest < h.Now.AddDays(-9), preview.Newest > h.Now.AddDays(-3)).ShouldBe((true, true));
        preview.Kept.OrderBy(k => k.Key).ShouldBe(stay.ToDictionary(s => s.Key, s => s.Value.Count).OrderBy(k => k.Key));
        preview.CanceledAt.ShouldBeNull();
        JsonSerializer.Serialize(preview).ShouldNotContain(Text);
        (await StatusesAsync(h)).Values.ShouldAllBe(s => s == QueuedMessageStatus.Pending);

        var late = await RowAsync(h, QueuedMessageOrigin.System, _ => { });
        var done = await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(Confirm: preview.Confirm, Reason: "stale"), "tester", Ct);

        (done.Count, done.CanceledAt is null, done.Confirm).ShouldBe((8, false, null));
        var after = await StatusesAsync(h);
        after.Where(r => r.Value == QueuedMessageStatus.Canceled).Select(r => r.Key).ShouldBe(stale, ignoreOrder: true);
        after[late].ShouldBe(QueuedMessageStatus.Pending, "it came after the preview");

        var canceled = await h.Queue.ListCanceledNotesAsync(h.SessionId, 0, 50, Ct);
        canceled.Messages.Select(m => m.Id).ShouldBe(stale);
        canceled.Messages.ShouldAllBe(m => m.Body == Text && m.CanceledAt == done.CanceledAt
            && m.Record!.Contains("8 waiting note(s) canceled by tester. Reason: stale"));
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    [Arguments("Ui", QueuedMessageOrigin.Ui)]
    [Arguments("channel", QueuedMessageOrigin.Channel)]
    [Arguments("Mention", QueuedMessageOrigin.Mention)]
    [Arguments("Scheduled", QueuedMessageOrigin.Scheduled)]
    [Arguments("OpenTask", QueuedMessageOrigin.Delegation)]
    [Arguments("OpenLanding", QueuedMessageOrigin.Delegation)]
    [Arguments("FailedLanding", QueuedMessageOrigin.Delegation)]
    [Arguments("Instructions", QueuedMessageOrigin.System)]
    [Arguments("SupervisionNotice", QueuedMessageOrigin.Supervision)]
    public async Task C2878_A_kind_that_stays_is_canceled_when_it_is_named(string name, QueuedMessageOrigin origin)
    {
        await using var h = await BridgeQueueHarness.CreateAsync();
        var id = name.EndsWith("Landing")
            ? await LandRowAsync(h, await TaskAsync(h, AgentTaskStatus.Succeeded, null), LandNotificationKind.Outcome,
                AgentTaskEventType.LandRefused, waits: name == "OpenLanding")
            : await RowAsync(h, origin, m =>
            {
                if (name == "SupervisionNotice") m.SourceTaskSupervisionNoticeId = Guid.NewGuid();
                if (name == "Instructions") m.NoteHeader = IOrchestratorInstructionsStore.NoteHeader;
            });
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

        // What became stale since is not in the second answer: it still waits.
        await RowAsync(h, QueuedMessageOrigin.System, m => m.Sequence = 1);
        var repeated = await h.Queue.PruneAsync(h.SessionId, again with { Reason = "a second try" }, "tester", Ct);
        (repeated.CanceledAt, repeated.Count, repeated.AlreadyDone, done.AlreadyDone).ShouldBe((done.CanceledAt, done.Count, true, false));
        (repeated.Kinds.Count, repeated.Kept.Count).ShouldBe((0, 0));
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

        // Another transaction holds the session's row.
        h.Queue.PruneStatementTimeout = TimeSpan.FromMilliseconds(300);
        await using (var other = h.CreateObserverContext())
        await using (await other.Database.BeginTransactionAsync())
        {
            await other.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"AgentSessions\" WHERE \"Id\" = {h.SessionId} FOR UPDATE");
            (await Should.ThrowAsync<ConflictException>(() => h.Queue.PruneAsync(
                h.SessionId, new PruneQueueRequest(Confirm: confirm, Reason: "r"), "tester", Ct))).Code.ShouldBe("session_queue_busy");
        }
        (await StatusesAsync(h))[id].ShouldBe(QueuedMessageStatus.Pending);
    }

    /// <summary>Rows that another part of Antiphon owns. Each sign alone keeps the row.</summary>
    [Test]
    [Arguments("review")]
    [Arguments("rules")]
    [Arguments("pin")]
    [Arguments("resume")]
    [Arguments("deferred")]
    [Arguments("specialist")]
    [Arguments("capacity action")]
    [Arguments("maintenance")]
    [Arguments("submission")]
    [Arguments("provider wait")]
    public async Task C2878_Rows_that_another_part_owns_stay(string shape)
    {
        await using var h = await BridgeQueueHarness.CreateAsync();
        var id = await RowAsync(h, QueuedMessageOrigin.System, m =>
        {
            if (shape == "review") m.ReviewThreadId = Guid.NewGuid();
            if (shape == "rules") m.RulesRefreshKey = "k";
            if (shape == "pin") m.PinRefreshKey = "k";
            if (shape == "resume") m.ResumesPromptSequence = 3;
            if (shape == "deferred") m.DeferredFromRunAttemptId = Guid.NewGuid();
            if (shape == "specialist") m.SpecialistInputPolicyJson = "{}";
            if (shape == "capacity action") m.CapacityRecoveryActionKey = "k";
            if (shape == "maintenance") m.MaintenanceKind = RemoteControlMaintenanceKind.AutomaticArm;
            if (shape == "submission") m.SubmissionStartedAt = h.Now.AddDays(-1);
        });
        if (shape == "provider wait")
        {
            var ended = await TaskAsync(h, AgentTaskStatus.Succeeded, null);
            await using var db = h.CreateObserverContext();
            db.AgentTaskLandNotifications.Add(Notification(db, h, ended, LandNotificationKind.ProviderInputWait, AgentTaskEventType.Warning, id));
            await db.SaveChangesAsync();
        }

        (await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(), "tester", Ct)).Count.ShouldBe(0);
    }

    [Test]
    public async Task C2878_Two_callers_at_once_cancel_once()
    {
        await using var h = await BridgeQueueHarness.CreateAsync();
        for (var n = 0; n < 5; n++) await RowAsync(h, QueuedMessageOrigin.System, _ => { });
        var confirm = (await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(), "tester", Ct)).Confirm;

        var both = await Task.WhenAll(Enumerable.Range(0, 2).Select(n => Task.Run(() => h.Queue.PruneAsync(
            h.SessionId, new PruneQueueRequest(Confirm: confirm, Reason: "r" + n), "caller" + n, Ct))));

        both.Select(b => (b.CanceledAt, b.Count)).Distinct().ShouldBe([(both[0].CanceledAt, 5)]);
        both.Select(b => b.AlreadyDone).ShouldBe([false, true], ignoreOrder: true);
        await using var db = h.CreateObserverContext();
        (await db.AuditRecords.CountAsync(a => a.Summary.Contains(h.SessionId.ToString()))).ShouldBe(1);
    }

    [Test]
    public async Task C2878_Canceled_notes_stay_readable_for_the_whole_retention_time()
    {
        await using var h = await BridgeQueueHarness.CreateAsync();
        await RowAsync(h, QueuedMessageOrigin.System, m => m.CreatedAt = h.Now.AddDays(-31));
        var ended = await TaskAsync(h, AgentTaskStatus.Succeeded, null);
        await LandRowAsync(h, ended, LandNotificationKind.TaskCompletion, AgentTaskEventType.Completed);
        var lost = await LandRowAsync(h, ended, LandNotificationKind.Outcome, AgentTaskEventType.Landed, waits: false);
        var preview = await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(), "tester", Ct);
        await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(Confirm: preview.Confirm, Reason: "stale"), "tester", Ct);
        await using var db = h.CreateObserverContext();
        await db.SessionQueuedMessages.Where(m => m.AgentSessionId == h.SessionId)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.CreatedAt, h.Now.AddDays(-31)));
        var retention = new DataRetentionStore(db, new EfUnitOfWork(db));

        await retention.DeleteEligibleQueueRowsAsync(h.SessionId, h.Now.AddDays(-30), Ct);
        (await h.Queue.ListCanceledNotesAsync(h.SessionId, 0, 50, Ct)).Messages.Count.ShouldBe(3, "they were canceled a moment ago");

        await db.SessionQueuedMessages.Where(m => m.AgentSessionId == h.SessionId)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.CanceledAt, h.Now.AddDays(-31)));
        await retention.DeleteEligibleQueueRowsAsync(h.SessionId, h.Now.AddDays(-30), Ct);
        (await h.Queue.ListCanceledNotesAsync(h.SessionId, 0, 50, Ct)).Messages.Count.ShouldBe(2, "their notifications are still open");

        await db.AgentTaskLandNotifications.Where(n => n.TaskId == ended)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.State, LandNotificationState.Canceled));
        await db.SessionQueuedMessages.Where(m => m.Id == lost)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.DeliveryVerdict, DeliveryVerdict.SpillBodyMissing));
        await retention.DeleteEligibleQueueRowsAsync(h.SessionId, h.Now.AddDays(-30), Ct);
        (await h.Queue.ListCanceledNotesAsync(h.SessionId, 0, 50, Ct)).Messages.Select(m => m.Id)
            .ShouldBe([lost], "attention still shows the note that the queue gave up");
    }

    [Test]
    public async Task C2878_A_note_that_is_being_typed_is_not_canceled()
    {
        await using var h = await BridgeQueueHarness.CreateAsync(new BridgeQueueHarness.HarnessOptions { ClaudeDialogObservation = true });
        var id = await RowAsync(h, QueuedMessageOrigin.System, _ => { });
        var confirm = (await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(), "tester", Ct)).Confirm;
        var request = new PruneQueueRequest(Confirm: confirm, Reason: "r");
        h.Queue.PruneLockWait = TimeSpan.FromMilliseconds(200);
        string? during = null;
        QueuePruneDto? preview = null;
        var submitted = h.Adapter.OnSubmitted;
        h.Adapter.OnSubmitted = async text =>
        {
            during = (await Should.ThrowAsync<ConflictException>(() => h.Queue.PruneAsync(h.SessionId, request, "tester", Ct))).Code;
            preview = await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(), "tester", Ct);
            if (submitted is not null) await submitted(text);
        };

        await h.Queue.SendNowAsync(h.SessionId, id, Ct);

        (during, preview?.Count).ShouldBe(("session_queue_busy", 0));
        (await StatusesAsync(h))[id].ShouldBe(QueuedMessageStatus.Sent);
        (await Should.ThrowAsync<ConflictException>(() => h.Queue.PruneAsync(h.SessionId, request, "tester", Ct))).Code.ShouldBe("queue_prune_changed");
    }

    /// <summary>The next reconcile ends the notification of a pruned note. Nobody has to look at it in the attention list.</summary>
    [Test]
    public async Task C2878_A_pruned_landing_or_completion_note_leaves_attention()
    {
        await using var h = await BridgeQueueHarness.CreateAsync();
        var ended = await TaskAsync(h, AgentTaskStatus.Succeeded, null);
        await LandRowAsync(h, ended, LandNotificationKind.TaskCompletion, AgentTaskEventType.Completed);
        await LandRowAsync(h, ended, LandNotificationKind.Outcome, AgentTaskEventType.Landed, waits: false);
        await using var db = h.CreateObserverContext();
        (await new AttentionStore(db).ListUnconfirmedLandNotesAsync(100, 100, Ct)).Count(n => n.TaskId == ended).ShouldBe(2);
        var preview = await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(), "tester", Ct);
        await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(Confirm: preview.Confirm, Reason: "stale"), "tester", Ct);

        foreach (var note in await db.AgentTaskLandNotifications.AsNoTracking().Where(n => n.TaskId == ended).Select(n => n.Id).ToListAsync())
        {
            await using var own = h.CreateObserverContext();
            await new AgentTaskLandNotificationService(new LandNotificationStore(own), new EfUnitOfWork(own), h.Queue,
                new CompletionNoteFlushQueue(), null!, h.Clock).ReconcileAsync(note, Ct);
        }

        (await new AttentionStore(db).ListUnconfirmedLandNotesAsync(100, 100, Ct)).ShouldNotContain(n => n.TaskId == ended);
    }

    /// <summary>The land notifications of the whole installation must not be searched once for every waiting row.</summary>
    [Test]
    public async Task C2878_Two_thousand_rows_beside_forty_thousand_land_notifications()
    {
        await using var h = await BridgeQueueHarness.CreateAsync();
        var ended = await TaskAsync(h, AgentTaskStatus.Succeeded, null);
        await using (var db = h.CreateObserverContext())
        {
            db.SessionQueuedMessages.AddRange(Enumerable.Range(1, 2_000).Select(n =>
                New(h, n, QueuedMessageOrigin.Delegation, m => m.SourceTaskId = ended)));
            var note = db.AgentTaskLandNotifications.Add(
                Notification(db, h, ended, LandNotificationKind.TaskCompletion, AgentTaskEventType.Completed, Guid.NewGuid())).Entity;
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "AgentTaskEvents" SELECT copy.* FROM "AgentTaskEvents" e, generate_series(1, 40000) n,
                    LATERAL jsonb_populate_record(e, jsonb_build_object('Id', md5('b' || n)::uuid)) copy
                WHERE e."Id" = {note.SourceEventId};
                INSERT INTO "AgentTaskLandNotifications" SELECT copy.* FROM "AgentTaskLandNotifications" t, generate_series(1, 40000) n,
                    LATERAL jsonb_populate_record(t, jsonb_build_object(
                        'Id', md5('a' || n)::uuid, 'SourceEventId', md5('b' || n)::uuid, 'QueueMessageId', md5('c' || n)::uuid)) copy
                WHERE t."Id" = {note.Id}
                """);
            await db.Database.ExecuteSqlRawAsync("ANALYZE \"AgentTaskLandNotifications\", \"SessionQueuedMessages\"");
        }

        var clock = Stopwatch.StartNew();
        (await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(), "tester", Ct)).Count.ShouldBe(2_000);

        // One search per row takes about four seconds here, one search for all of them a tenth of a second.
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1.5));
    }

    /// <summary>Nobody canceled this note: the queue gave it up, because the bytes behind its file pointer are gone.</summary>
    [Test]
    [Arguments(LandNotificationKind.Outcome)]
    [Arguments(LandNotificationKind.TaskCompletion)]
    public async Task C2878_A_note_that_the_queue_gave_up_stays_in_attention(LandNotificationKind kind)
    {
        await using var h = await BridgeQueueHarness.CreateAsync();
        var ended = await TaskAsync(h, AgentTaskStatus.Succeeded, null);
        var id = await LandRowAsync(h, ended, kind, kind == LandNotificationKind.Outcome ? AgentTaskEventType.LandRefused : AgentTaskEventType.Completed, waits: false);
        Guid note;
        await using (var db = h.CreateObserverContext())
        {
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
            note = row.SourceLandNotificationId!.Value;
            RemoteSpillCourier.MarkUndeliverable(row, h.Now);
            await db.SaveChangesAsync();
        }
        await using (var own = h.CreateObserverContext())
            await new AgentTaskLandNotificationService(new LandNotificationStore(own), new EfUnitOfWork(own), h.Queue,
                new CompletionNoteFlushQueue(), null!, h.Clock).ReconcileAsync(note, Ct);

        await using var read = h.CreateObserverContext();
        (await read.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note)).State.ShouldBe(LandNotificationState.Canceled);
        (await new AttentionStore(read).ListUnconfirmedLandNotesAsync(100, 100, Ct)).ShouldContain(n => n.Id == note);
    }

    /// <summary>"Published, but the canonical checkout was not fast-forwarded. Fix it there" asks for work, as a refusal does.</summary>
    [Test]
    public async Task C2878_A_landing_with_residue_stays_unless_it_is_named()
    {
        await using var h = await BridgeQueueHarness.CreateAsync();
        await LandRowAsync(h, await TaskAsync(h, AgentTaskStatus.Succeeded, null), LandNotificationKind.Outcome, AgentTaskEventType.LandedWithResidue, waits: false);
        (await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(), "tester", Ct)).Count.ShouldBe(0);
    }

    /// <summary>The runner-wait note is known by its header. Other rows with that text keep their own kind.</summary>
    [Test]
    [Arguments("person", "Ui")]
    [Arguments("other task", null)]
    [Arguments("body only", null)]
    [Arguments("open", "OpenTask")]
    [Arguments("moved from another session", "OpenTask")]
    public async Task C2878_The_runner_wait_note_is_known_by_its_header(string shape, string? kept)
    {
        await using var h = await BridgeQueueHarness.CreateAsync();
        var open = await TaskAsync(h, AgentTaskStatus.Working, null);
        if (shape == "moved from another session")
            await using (var db = h.CreateObserverContext())
                await db.AgentTasks.Where(t => t.Id == open).ExecuteUpdateAsync(s => s.SetProperty(t => t.ParentSessionId, (Guid?)Guid.NewGuid()));
        var header = $"[task {DelegationReportFormatter.Short(shape == "other task" ? Guid.NewGuid() : open)} waits for runner a_b%c]";
        await RowAsync(h, shape == "person" ? QueuedMessageOrigin.Ui : QueuedMessageOrigin.System, m =>
        {
            m.Body = header + "\nTask waits";
            if (shape != "body only") m.NoteHeader = header;
        });
        var preview = await h.Queue.PruneAsync(h.SessionId, new PruneQueueRequest(), "tester", Ct);
        (preview.Count, preview.Kept.Keys.SingleOrDefault()).ShouldBe((kept is null ? 1 : 0, kept));
    }

    internal static SessionQueuedMessage New(BridgeQueueHarness h, long sequence, QueuedMessageOrigin origin, Action<SessionQueuedMessage> shape)
    {
        var row = new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = h.SessionId, Sequence = sequence, Origin = origin, Body = Text,
            CreatedAt = h.Now.AddDays(-2), Status = QueuedMessageStatus.Pending,
        };
        shape(row);
        return row;
    }

    internal static async Task<Guid> RowAsync(BridgeQueueHarness h, QueuedMessageOrigin origin, Action<SessionQueuedMessage> shape)
    {
        await using var db = h.CreateObserverContext();
        var last = await db.SessionQueuedMessages.Where(m => m.AgentSessionId == h.SessionId).MaxAsync(m => (long?)m.Sequence) ?? 0;
        var row = New(h, last + 1, origin, shape);
        db.SessionQueuedMessages.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    /// <summary>A note from the land outbox, with its land request when <paramref name="waits"/> says whether that is still open.</summary>
    internal static async Task<Guid> LandRowAsync(
        BridgeQueueHarness h, Guid task, LandNotificationKind kind, AgentTaskEventType type, bool? waits = null)
    {
        var note = Guid.NewGuid();
        var row = await RowAsync(h, QueuedMessageOrigin.Delegation, m =>
            (m.SourceTaskId, m.SourceLandNotificationId, m.ContentDigest) = (task, note, "d"));
        await using var db = h.CreateObserverContext();
        var notification = Notification(db, h, task, kind, type, row);
        notification.Id = note;
        if (waits is { } pending)
        {
            notification.RequestId = Guid.NewGuid();
            db.AgentTaskLandRequests.Add(new AgentTaskLandRequest
            {
                Id = notification.RequestId.Value, TaskId = task, RequestedAt = h.Now.AddDays(-3), IsPending = pending,
                State = pending ? LandRequestState.Held : LandRequestState.Completed, ReplyTo = AgentTaskReplyTo.Session, ParentSessionId = h.SessionId,
            });
        }
        db.AgentTaskLandNotifications.Add(notification);
        await db.SaveChangesAsync();
        return row;
    }

    private static AgentTaskLandNotification Notification(
        AppDbContext db, BridgeQueueHarness h, Guid task, LandNotificationKind kind, AgentTaskEventType type, Guid row)
    {
        var note = new AgentTaskLandNotification
        {
            Id = Guid.NewGuid(), TaskId = task, SourceEventId = Guid.NewGuid(), Kind = kind, ReplyTo = AgentTaskReplyTo.Session,
            ParentSessionId = h.SessionId, Body = Text, ContentDigest = "d", CreatedAt = h.Now.AddDays(-2),
            NextAttemptAt = h.Now, State = LandNotificationState.AwaitingReceipt, QueueMessageId = row,
        };
        db.AgentTaskEvents.Add(new AgentTaskEvent { Id = note.SourceEventId, AgentTaskId = task, Type = type, At = note.CreatedAt });
        return note;
    }

    internal static async Task<Guid> TaskAsync(BridgeQueueHarness h, AgentTaskStatus status, Guid? session)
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

    internal static async Task<Dictionary<Guid, QueuedMessageStatus>> StatusesAsync(BridgeQueueHarness h)
    {
        await using var db = h.CreateObserverContext();
        return await db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == h.SessionId)
            .ToDictionaryAsync(m => m.Id, m => m.Status);
    }
}
