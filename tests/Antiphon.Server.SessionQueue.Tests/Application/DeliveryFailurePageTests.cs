using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2746: a missed delivery is silent only while an automatic retry of that same row is owed.
/// Once none is owed (the last try, a crash on the last try, a session that ended with the row
/// still queued, or a human row that nothing re-types), exactly one page goes out. The page is
/// counted by alerts sent, never by incidents recorded.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
public class DeliveryFailurePageTests
{
    private static readonly Guid LostBriefTaskId = Guid.Parse("6233c92f-0000-0000-0000-000000000000");

    private static Task<BridgeQueueHarness> OpenAsync(bool alwaysOn = false) =>
        ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = alwaysOn,
            TimeProvider = QueueTestClock.SkippingDelays(),
            ConfigureDeliveryVerification = v => v.PostFailureConfirmGraceSeconds = 0,
        });

    private static string Short(Guid id) => id.ToString("N")[..8];

    private static string ParkedTitle(BridgeQueueHarness h, Guid id, string who = "BridgeQueue", string kind = "task message") =>
        $"{who}: {kind} {Short(id)} on session {Short(h.SessionId)} was typed, but nothing "
        + "confirms that it arrived. It is parked. Look at the session first: delete the message in the session queue if it "
        + "is there, otherwise send it now.";

    private static string NoRetryTitle(BridgeQueueHarness h, Guid id) =>
        $"BridgeQueue: message {Short(id)} on session {Short(h.SessionId)} was not delivered and nothing "
        + "retries it before the next turn end. Send it now or delete it in the session queue.";

    private static string SessionEndedTitle(BridgeQueueHarness h, Guid id, string who = "BridgeQueue") =>
        $"{who}: task message {Short(id)} was not delivered before session {Short(h.SessionId)} ended. "
        + "It stays queued and goes out only if that session resumes; delete it there and resend it "
        + "where it is still needed.";

    [Test]
    [Arguments(LandNotificationKind.TaskCompletion)]
    [Arguments(LandNotificationKind.Outcome)]
    public async Task C2949_Parked_caller_note_pages_once_for_a_settled_task(LandNotificationKind kind)
    {
        await using var h = await OpenAsync();
        await using var db = h.CreateObserverContext();
        AgentTaskLandNotification note;
        if (kind == LandNotificationKind.Outcome)
            note = await LandReceiptFixture.SeedAsync(db, h.SessionId, detail: "The landing was refused.");
        else
        {
            var id = await SessionMessageQueueBootWedgeTests.SeedDispatchedTaskAsync(h);
            var task = await db.AgentTasks.SingleAsync(t => t.Id == id);
            task.ParentSessionId = h.SessionId;
            task.AgentSessionId = null;
            task.ReplyTo = AgentTaskReplyTo.Session;
            task.Status = AgentTaskStatus.Succeeded;
            task.CompletedAt = h.Now;
            task.Result = "The work is complete.";
            var end = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = id,
                Type = AgentTaskEventType.Completed, At = task.CompletedAt.Value };
            var settings = new DelegationSettings();
            note = TaskCompletionNotification.Create(task, end, task.Result,
                DelegationReportFormatter.BuildCompletionNote(task, settings, task.Result),
                settings, h.Clock.GetUtcNow(), inspectStoppedMirror: false);
            db.AddRange(end, note);
        }
        note.NextAttemptAt = h.Now;
        await db.SaveChangesAsync();
        await new AgentTaskLandNotificationService(new LandNotificationStore(db), new EfUnitOfWork(db),
            h.Queue, new CompletionNoteFlushQueue(), h.Runtime, h.Clock).ReconcileAsync(note.Id, default);

        var row = await db.SessionQueuedMessages.SingleAsync(m => m.SourceLandNotificationId == note.Id);
        row.SourceTaskId.ShouldBe(note.TaskId);
        row.ExecutionTaskId.ShouldBeNull();
        await AssertParkedCallerPageAsync(h, db, row);
    }

    [Test]
    public async Task C2949_Late_failed_parent_notice_pages_once_when_the_caller_stops()
    {
        await using var h = await OpenAsync();
        await h.MarkWorkingAsync();
        await using var db = h.CreateObserverContext();
        var parent = await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId);
        var source = new AgentSession { Id = Guid.NewGuid(), StartedAt = parent.StartedAt, Status = SessionStatus.Stopped, Cwd = h.TempRoot };
        var failure = await LandReceiptFixture.SeedDeliveryFailureAsync(db, h.SessionId);
        var task = db.AgentTasks.Local.Single(t => t.Id == failure.TaskId);
        task.AgentSessionId = source.Id;
        var id = Guid.NewGuid();
        var body = $"[task-supervision:{id:D}] A late report arrived for the failed task.";
        var notice = new TaskSupervisionNotice
        {
            Id = id, TaskId = task.Id, Attempt = task.Attempt, SourceEventId = failure.SourceEventId,
            Purpose = TaskSupervisionNoticePurpose.LateFailedParent, State = TaskSupervisionNoticeState.Pending,
            SessionId = source.Id, SessionStartedAt = source.StartedAt,
            ParentSessionId = parent.Id, ParentStartedAt = parent.StartedAt,
            RecipientSessionId = parent.Id, RecipientStartedAt = parent.StartedAt,
            Body = body, Digest = DelegationNoteDigest.Compute(body), CreatedAt = h.Now,
        };
        db.AddRange(source, notice);
        await db.SaveChangesAsync();
        await h.Queue.EnqueueSupervisionNoticeAsync(notice, message => notice.QueueMessageId = message, default);
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.SourceTaskSupervisionNoticeId == notice.Id);
        parent.Status = SessionStatus.Stopped;
        await AssertParkedCallerPageAsync(h, db, row);
    }

    private static async Task AssertParkedCallerPageAsync(BridgeQueueHarness h, AppDbContext db, SessionQueuedMessage row)
    {
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        row.DeliveryAttempts = 3;
        row.LastDeliveryStartedAt = h.Now;
        row.DeliveryVerdict = DeliveryVerdict.NoComposerEvidence;
        row.DeliveryVerdictAt = h.Now;
        await db.SaveChangesAsync();

        (await h.Queue.PageLostDeliveriesAsync(h.SessionId, default)).ShouldBe(1);
        (await h.Queue.PageLostDeliveriesAsync(h.SessionId, default)).ShouldBe(0);
        (await db.Alerts.SingleAsync(a => a.SessionId == h.SessionId)).DedupKey.ShouldBe($"supervisor:DeliveryLost:{row.Id:D}");
        (await RowAsync(h, row.Id)).Status.ShouldBe(QueuedMessageStatus.Pending);
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    public async Task C2949_Late_confirmation_save_failure_does_not_block_another_session()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var fault = new ThrowOnceSaveInterceptor(when: db => db.ChangeTracker.Entries<SessionQueuedMessage>()
            .Any(e => e.Entity.DeliveryVerdict == DeliveryVerdict.LateConfirmed));
        await using var first = await SessionMessageQueueBootWedgeTests.CreateBootWedgeHarnessAsync(
            options => options.AddInterceptors(fault), schema.ConnectionString);
        await using var second = await SessionMessageQueueBootWedgeTests.CreateBootWedgeHarnessAsync(
            connectionString: schema.ConnectionString);
        await using var db = first.CreateObserverContext();
        foreach (var h in new[] { first, second })
        {
            var taskId = await SessionMessageQueueBootWedgeTests.SeedDispatchedTaskAsync(h);
            var body = $"An opening brief for {taskId}";
            var id = await h.SeedPendingMessageAsync(body, deliveryAttempts: 1, baselineSequence: 0,
                origin: QueuedMessageOrigin.Delegation, deliveryVerdict: DeliveryVerdict.NoComposerEvidence);
            await db.SessionQueuedMessages.Where(m => m.Id == id).ExecuteUpdateAsync(u => u.SetProperty(m => m.ExecutionTaskId, taskId));
            await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, body, timestamp: h.Now);
        }

        await first.Queue.PageLostDeliveriesAsync(null, default);
        (await db.SessionQueuedMessages.CountAsync(m => m.DeliveryVerdict == DeliveryVerdict.LateConfirmed)).ShouldBe(1);
        await first.Queue.PageLostDeliveriesAsync(null, default);
        (await db.SessionQueuedMessages.CountAsync(m => m.DeliveryVerdict == DeliveryVerdict.LateConfirmed)).ShouldBe(2);
    }

    [Test]
    [Arguments("specialist-extra")]
    [Arguments("specialist-exact")]
    [Arguments("compact")]
    [Arguments("short")]
    public async Task C2949_Late_brief_requires_the_right_kind_of_proof(string proof)
    {
        await using var h = await OpenAsync();
        var taskId = await SessionMessageQueueBootWedgeTests.SeedDispatchedTaskAsync(h, kind: AgentKind.ClaudeCode);
        var body = proof switch
        {
            "compact" => "/compact keep the task details",
            "short" => "ok",
            _ => $"{DelegationReportFormatter.TaskMarker(taskId)} Check this report.",
        };
        var id = await h.SeedPendingMessageAsync(body, deliveryAttempts: 3, baselineSequence: 0,
            origin: QueuedMessageOrigin.Delegation, deliveryVerdict: DeliveryVerdict.Mismatched);
        await using var db = h.CreateObserverContext();
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
        row.ExecutionTaskId = taskId;
        if (proof.StartsWith("specialist", StringComparison.Ordinal))
            row.SpecialistInputPolicyJson = new SpecialistInputPolicy(1, taskId, h.SessionId,
                row.LastDeliveryGeneration!.Value, AgentKind.ClaudeCode, DeliveryBackend.ModernConPty, 4096, "fixture").Serialize();
        await db.SaveChangesAsync();
        await SetStatusAsync(h, SessionStatus.Stopped);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt,
            proof == "specialist-extra" ? "other text " + body : body, timestamp: h.Now);

        await h.Queue.FlushStrandedQueuesAsync(default);

        var after = await RowAsync(h, id);
        var exact = proof == "specialist-exact";
        after.DeliveryVerdict.ShouldBe(exact ? DeliveryVerdict.LateConfirmed : DeliveryVerdict.Mismatched);
        after.Status.ShouldBe(exact ? QueuedMessageStatus.Sent : QueuedMessageStatus.Pending);
        (await TitlesAsync(h)).Count.ShouldBe(exact ? 0 : 1);
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    public async Task C2949_An_ended_delegate_closes_its_own_failure_notice_quietly(int attempts)
    {
        await using var h = await OpenAsync();
        var taskId = await SessionMessageQueueBootWedgeTests.SeedDispatchedTaskAsync(h);
        var noticeId = Guid.NewGuid();
        var body = $"[task-supervision:{noticeId:D}] Your task is Failed.";
        var id = await h.SeedPendingMessageAsync(body, deliveryAttempts: attempts,
            origin: QueuedMessageOrigin.Supervision,
            deliveryVerdict: attempts == 0 ? null : DeliveryVerdict.NoComposerEvidence);
        await using var db = h.CreateObserverContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId);
        session.Status = SessionStatus.Stopped;
        session.EndedAt = h.Now;
        var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
        task.Status = AgentTaskStatus.Failed;
        task.CompletedAt = h.Now.AddSeconds(-3);
        db.TaskSupervisionNotices.Add(new TaskSupervisionNotice
        {
            Id = noticeId, Purpose = TaskSupervisionNoticePurpose.FailureDelegate,
            TaskId = taskId, Attempt = task.Attempt, SessionId = h.SessionId, RecipientSessionId = h.SessionId,
            SessionStartedAt = session.StartedAt, RecipientStartedAt = session.StartedAt,
            Body = body, State = TaskSupervisionNoticeState.Pending, QueueMessageId = id, CreatedAt = h.Now,
        });
        var queued = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
        queued.SourceTaskId = taskId;
        queued.SourceTaskSupervisionNoticeId = noticeId;
        await db.SaveChangesAsync();

        await h.Queue.FlushStrandedQueuesAsync(default);

        var after = await RowAsync(h, id);
        after.Status.ShouldBe(QueuedMessageStatus.Canceled);
        after.CanceledAt.ShouldNotBeNull();
        after.DeliveryAttempts.ShouldBe(attempts);
        var notice = await db.TaskSupervisionNotices.AsNoTracking().SingleAsync(n => n.Id == noticeId);
        notice.State.ShouldBe(TaskSupervisionNoticeState.NotApplicable);
        notice.ToldAt.ShouldBeNull();
        notice.ReportWatchClosedAt.ShouldBeNull();
        (await TitlesAsync(h)).ShouldBeEmpty();
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    [Arguments(AgentTaskStatus.Succeeded, QueuedMessageOrigin.Delegation, false)]
    [Arguments(AgentTaskStatus.Failed, QueuedMessageOrigin.Check, false)]
    [Arguments(AgentTaskStatus.Canceled, QueuedMessageOrigin.Delegation, false)]
    [Arguments(AgentTaskStatus.Working, QueuedMessageOrigin.Delegation, true)]
    [Arguments(AgentTaskStatus.Blocked, QueuedMessageOrigin.Check, true)]
    [Arguments(AgentTaskStatus.Succeeded, QueuedMessageOrigin.Ui, true)]
    [Arguments(AgentTaskStatus.Failed, QueuedMessageOrigin.Channel, true)]
    public async Task C2949_Only_open_task_or_human_messages_page_once_after_exit(
        AgentTaskStatus status, QueuedMessageOrigin origin, bool page)
    {
        await using var h = await OpenAsync();
        var taskId = await SessionMessageQueueBootWedgeTests.SeedDispatchedTaskAsync(h);
        var id = await h.SeedPendingMessageAsync("still unconfirmed", deliveryAttempts: 1,
            origin: origin, deliveryVerdict: DeliveryVerdict.NoComposerEvidence);
        await using var db = h.CreateObserverContext();
        (await db.AgentTasks.SingleAsync(t => t.Id == taskId)).Status = status;
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
        if (origin == QueuedMessageOrigin.Delegation) row.ExecutionTaskId = taskId;
        else row.SourceTaskId = taskId;
        await db.SaveChangesAsync();
        await SetStatusAsync(h, SessionStatus.Stopped);

        await h.Queue.FlushStrandedQueuesAsync(default);
        await h.Queue.FlushStrandedQueuesAsync(default);

        var alerts = await db.Alerts.Where(a => a.SessionId == h.SessionId).ToListAsync();
        if (page) alerts.ShouldHaveSingleItem().DedupKey.ShouldBe($"supervisor:DeliveryLost:{id:D}");
        else alerts.ShouldBeEmpty();
        var after = await RowAsync(h, id);
        after.DeliveryVerdict.ShouldBe(DeliveryVerdict.NoComposerEvidence);
        after.DeliveryAttempts.ShouldBe(1);
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    // D-4: the last try alone pages, on a session that is still running. A later session end adds
    // nothing, because the page is counted by alerts sent.
    [Test]
    public async Task The_last_try_on_a_running_session_pages_once()
    {
        await using var h = await OpenAsync();
        var id = await SeedAsync(h, attempts: 3);

        await h.Queue.HandleDeliveryFailureAsync(
            h.SessionId, [id], DeliveryVerdict.NoTranscriptRecord, CancellationToken.None);

        (await TitlesAsync(h)).ShouldBe([ParkedTitle(h, id)]);
        (await RowAsync(h, id)).Status.ShouldBe(QueuedMessageStatus.Pending);

        await SetStatusAsync(h, SessionStatus.Stopped);
        await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None);

        (await TitlesAsync(h)).ShouldBe([ParkedTitle(h, id)], "one message, one page");
    }

    // D-4 control: a middle try whose retry is owed stays quiet but keeps its incident.
    [Test]
    public async Task A_middle_try_with_a_retry_owed_stays_silent()
    {
        await using var h = await OpenAsync();
        var id = await SeedAsync(h, attempts: 2);

        await h.Queue.HandleDeliveryFailureAsync(
            h.SessionId, [id], DeliveryVerdict.NoTranscriptRecord, CancellationToken.None);

        (await TitlesAsync(h)).ShouldBeEmpty();
        (await IncidentCountAsync(h, AgentIncidentKind.DeliveryVerificationFailed)).ShouldBe(1);
        var row = await RowAsync(h, id);
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        row.DeliveryAttempts.ShouldBe(2);
    }

    // D-1: a human row on a session that is not always-on is never re-typed by the watchdog
    // (CARD-0003), so its first miss is already the last chance an automatic retry had.
    [Test]
    public async Task A_human_row_that_nothing_retypes_pages_on_its_first_miss()
    {
        await using var h = await OpenAsync();
        var id = await SeedAsync(h, attempts: 1, origin: QueuedMessageOrigin.Ui);

        await h.Queue.HandleDeliveryFailureAsync(
            h.SessionId, [id], DeliveryVerdict.NoTranscriptRecord, CancellationToken.None);

        (await TitlesAsync(h)).ShouldBe([NoRetryTitle(h, id)]);
    }

    // D-1 control: on an always-on session the watchdog owes the same row a retry.
    [Test]
    public async Task A_human_row_on_an_always_on_session_stays_silent_on_its_first_miss()
    {
        await using var h = await OpenAsync(alwaysOn: true);
        var id = await SeedAsync(h, attempts: 1, origin: QueuedMessageOrigin.Ui);

        await h.Queue.HandleDeliveryFailureAsync(
            h.SessionId, [id], DeliveryVerdict.NoTranscriptRecord, CancellationToken.None);

        (await TitlesAsync(h)).ShouldBeEmpty();
    }

    // D-2 (task f845890f): a refunded pre-first-turn miss records a quiet incident. When the
    // session then ends before the retry, that incident must not stand in for the page.
    [Test]
    public async Task A_refunded_miss_whose_session_ends_pages_once()
    {
        await using var h = await OpenAsync();
        var id = await h.SeedPendingMessageAsync(
            "opening brief", deliveryAttempts: 1, status: QueuedMessageStatus.Sent,
            origin: QueuedMessageOrigin.Delegation, createdAtUtc: h.Now - TimeSpan.FromMinutes(1),
            lastDeliveryStartedAt: h.Now);

        await h.Queue.HandleDeliveryFailureAsync(
            h.SessionId, [id], DeliveryVerdict.NoComposerEvidence, CancellationToken.None);

        (await RowAsync(h, id)).DeliveryAttempts.ShouldBe(0, "the pre-first-turn shape refunds the attempt");
        (await IncidentCountAsync(h, AgentIncidentKind.DeliveryVerificationFailed)).ShouldBe(1);
        (await TitlesAsync(h)).ShouldBeEmpty();

        await SetStatusAsync(h, SessionStatus.Stopped);
        await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None);
        await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None);

        (await TitlesAsync(h)).ShouldBe([SessionEndedTitle(h, id)]);
    }

    // D-3: a crash between the third charge and its failure handler leaves the row Sent at the
    // cap. Recovery parks it without a verdict; the watchdog pages it once.
    [Test]
    public async Task A_crash_on_the_last_try_parks_and_pages_once()
    {
        await using var h = await OpenAsync();
        const string body = "brief typed before the crash";
        var baseline = await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        var id = await h.SeedPendingMessageAsync(
            body, deliveryAttempts: 3, baselineSequence: baseline, status: QueuedMessageStatus.Sent,
            origin: QueuedMessageOrigin.Delegation, lastDeliveryStartedAt: h.Now - TimeSpan.FromMinutes(4));
        h.Adapter.PrimeComposer(body);

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        var row = await RowAsync(h, id);
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        row.DeliveryVerdict.ShouldBeNull();

        await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None);
        await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None);

        (await TitlesAsync(h)).ShouldBe([ParkedTitle(h, id)]);
    }

    // D-4: the last try spent by a real flush (type, swallowed Enter, verdict, park) pages once.
    [Test]
    public async Task A_real_flush_that_spends_the_last_try_pages_once()
    {
        await using var h = await OpenAsync();
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        var id = await h.SeedPendingMessageAsync(
            "a brief on its last try", deliveryAttempts: 2, origin: QueuedMessageOrigin.Delegation);
        h.Adapter.SwallowSubmits = 99;

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        var row = await RowAsync(h, id);
        row.DeliveryAttempts.ShouldBe(3);
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        (await TitlesAsync(h)).ShouldBe([ParkedTitle(h, id)]);
    }

    // D-5: a transport failure returns the row to the queue with its retry owed. It records the
    // incident and does not page.
    [Test]
    public async Task A_transport_failure_with_a_retry_owed_does_not_page()
    {
        await using var h = await OpenAsync();
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        var id = await h.SeedPendingMessageAsync("a brief", origin: QueuedMessageOrigin.Delegation);
        h.Adapter.ThrowOnSend = new InvalidOperationException("runner refused the write");

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        var row = await RowAsync(h, id);
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        row.DeliveryAttempts.ShouldBe(1);
        (await IncidentCountAsync(h, AgentIncidentKind.DeliveryTransportFailed)).ShouldBe(1);
        (await TitlesAsync(h)).ShouldBeEmpty();
    }

    // An always-on agent whose session failed is revived by the supervisor, which then retries
    // the row. Once that agent is stopped, nothing will, and the row pages.
    [Test]
    public async Task An_ended_session_pages_only_when_no_supervisor_revives_it()
    {
        await using var h = await OpenAsync(alwaysOn: true);
        var id = await h.SeedPendingMessageAsync(
            "a brief", deliveryAttempts: 1, origin: QueuedMessageOrigin.Delegation,
            deliveryVerdict: DeliveryVerdict.NoTranscriptRecord);
        await SetStatusAsync(h, SessionStatus.Failed);
        await SetAgentStatusAsync(h, AgentStatus.Running);

        await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None);
        (await TitlesAsync(h)).ShouldBeEmpty();

        await SetAgentStatusAsync(h, AgentStatus.Stopped);
        await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None);
        (await TitlesAsync(h)).ShouldBe([SessionEndedTitle(h, id)]);
    }

    [Test]
    public async Task A_compact_on_a_stopping_session_is_canceled_and_silent()
    {
        await using var h = await OpenAsync();
        await SetStatusAsync(h, SessionStatus.Stopping);

        await h.Queue.EnqueueAsync(
            h.SessionId, ContextCompactionService.CompactTriggerBody,
            MessageSendMode.WhenIdle, CancellationToken.None, QueuedMessageOrigin.Supervision);

        await using var db = h.CreateObserverContext();
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        row.Status.ShouldBe(QueuedMessageStatus.Canceled);
        row.CanceledAt.ShouldNotBeNull();
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        (await db.Alerts.AnyAsync(a => a.SessionId == h.SessionId)).ShouldBeFalse();
        (await db.AgentIncidents.AnyAsync(i => i.SessionId == h.SessionId)).ShouldBeFalse();
    }

    [Test]
    public async Task A_lost_brief_without_its_agent_row_pages_with_its_task()
    {
        await using var h = await OpenAsync();
        var id = await SeedAsync(h, attempts: 1, sourceTaskId: LostBriefTaskId);
        await SetStatusAsync(h, SessionStatus.Stopped);
        await using (var db = h.CreateObserverContext())
        {
            await db.AgentSupervisionStates.Where(s => s.AgentId == h.AgentId).ExecuteDeleteAsync();
            await db.Agents.Where(a => a.Id == h.AgentId).ExecuteDeleteAsync();
        }

        await h.Queue.HandleDeliveryFailureAsync(
            h.SessionId, [id], DeliveryVerdict.NoTranscriptRecord, CancellationToken.None);

        try
        {
            await using var db = h.CreateObserverContext();
            var incident = await db.AgentIncidents.SingleAsync(i =>
                i.SessionId == h.SessionId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed);
            incident.AgentId.ShouldBeNull();
            (await TitlesAsync(h)).ShouldBe([SessionEndedTitle(h, id, who: "task 6233c92f")]);
        }
        finally
        {
            await using var cleanup = h.CreateObserverContext();
            await cleanup.Alerts.Where(a => a.SessionId == h.SessionId).ExecuteDeleteAsync();
            await cleanup.AgentIncidents.Where(i => i.SessionId == h.SessionId && i.AgentId == null)
                .ExecuteDeleteAsync();
        }
    }

    // D-7 (task f845890f): a brief typed and never submitted stays Sent with no verdict. Once its
    // session has ended and nothing revives it, no recovery will ever settle it, so it pages once.
    [Test]
    [Arguments(1)]
    [Arguments(3)]
    public async Task A_typed_unsubmitted_row_whose_session_ended_pages_once(int attempts)
    {
        await using var h = await OpenAsync();
        var id = await SeedTypedAsync(h, attempts, startedAgo: TimeSpan.FromMinutes(4));
        await SetStatusAsync(h, SessionStatus.Stopped);

        await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None);
        await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None);

        (await TitlesAsync(h)).ShouldBe([SessionEndedTitle(h, id)]);
    }

    // D-7 control: on a live session the interrupted-row recovery still owns the same row, also a
    // human row the watchdog leaves for the next turn end.
    [Test]
    [Arguments(QueuedMessageOrigin.Delegation)]
    [Arguments(QueuedMessageOrigin.Ui)]
    public async Task A_typed_unsubmitted_row_on_a_live_session_stays_silent(QueuedMessageOrigin origin)
    {
        await using var h = await OpenAsync();
        await SeedTypedAsync(h, attempts: 1, startedAgo: TimeSpan.FromMinutes(4), origin);

        await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None);
        await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None);

        (await TitlesAsync(h)).ShouldBeEmpty();
    }

    // D-7 control: a row being typed right now has not had its confirm deadline yet.
    [Test]
    public async Task A_row_being_typed_now_on_an_ended_session_stays_silent()
    {
        await using var h = await OpenAsync();
        await SeedTypedAsync(h, attempts: 1, startedAgo: TimeSpan.FromSeconds(5));
        await SetStatusAsync(h, SessionStatus.Stopped);

        await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None);
        await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None);

        (await TitlesAsync(h)).ShouldBeEmpty();
    }

    // D-7 control: a row whose UserPrompt arrives late is confirmed before the session ends and
    // never pages.
    [Test]
    public async Task A_typed_row_confirmed_late_before_the_tick_stays_silent()
    {
        await using var h = await OpenAsync();
        const string body = "brief whose prompt arrived late";
        var baseline = await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        var id = await h.SeedPendingMessageAsync(
            body, deliveryAttempts: 1, baselineSequence: baseline, status: QueuedMessageStatus.Sent,
            origin: QueuedMessageOrigin.Delegation, lastDeliveryStartedAt: h.Now - TimeSpan.FromMinutes(4));
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, body);
        // The turn the prompt started has to end, or the flush defers on the working rule.
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        (await RowAsync(h, id)).DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);

        await SetStatusAsync(h, SessionStatus.Stopped);
        await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None);
        await h.Queue.FlushStrandedQueuesAsync(CancellationToken.None);

        (await TitlesAsync(h)).ShouldBeEmpty();
    }

    // twoSweepers: both of them wait on the clock, so nothing may be skipped.
    private static Task<BridgeQueueHarness> WithFaultAsync(IncidentFault fault, bool alwaysOn = false,
        string? connectionString = null, bool twoSweepers = false) =>
        ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = alwaysOn,
            ConnectionString = connectionString,
            TimeProvider = twoSweepers ? null : QueueTestClock.SkippingDelays(),
            ConfigureDbContext = options => options.AddInterceptors(fault),
        });

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2758_Incident_outage_preserves_the_miss_and_next_sweep_repairs_it_once(bool unclaimed)
    {
        var fault = new IncidentFault();
        await using var h = await WithFaultAsync(fault);
        var id = await SeedAsync(h, attempts: 1, origin: QueuedMessageOrigin.Ui);
        await using var db = h.CreateObserverContext();
        if (unclaimed)
            await db.Agents.Where(a => a.Id == h.AgentId)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.PersistentSessionId, (string?)null));

        try
        {
            await h.Queue.HandleDeliveryFailureAsync(h.SessionId, [id], DeliveryVerdict.NoSubmitOutput, default);

            fault.Hits.ShouldBe(1);
            var saved = await RowAsync(h, id);
            saved.Status.ShouldBe(QueuedMessageStatus.Pending);
            saved.SentAt.ShouldBeNull();
            saved.DeliveryVerdict.ShouldBe(DeliveryVerdict.NoSubmitOutput);
            saved.DeliveryVerdictAt.ShouldNotBeNull();
            saved.DeliveryAttempts.ShouldBe(1);
            (await IncidentCountAsync(h, AgentIncidentKind.DeliveryVerificationFailed)).ShouldBe(0);
            (await db.Alerts.CountAsync(a => a.Id == id)).ShouldBe(1, "the page is independent");

            fault.Refuse = false;
            await h.Queue.FlushStrandedQueuesAsync(default);
            var incident = await db.AgentIncidents.SingleAsync(i => i.SessionId == h.SessionId);
            incident.Kind.ShouldBe(AgentIncidentKind.DeliveryVerificationFailed);
            incident.AgentId.ShouldBe(unclaimed ? (Guid?)null : h.AgentId);
            incident.Message.ShouldContain("submitting Enter produced no output");
            await h.Queue.FlushStrandedQueuesAsync(default);
            (await IncidentCountAsync(h, AgentIncidentKind.DeliveryVerificationFailed)).ShouldBe(1);
            (await TitlesAsync(h)).Count.ShouldBe(1);
            (await RowAsync(h, id)).DeliveryAttempts.ShouldBe(1);
            h.Adapter.Inputs.ShouldBeEmpty();
        }
        finally
        {
            if (unclaimed)
            {
                await db.Alerts.Where(a => a.SessionId == h.SessionId).ExecuteDeleteAsync();
                await db.AgentIncidents.Where(i => i.SessionId == h.SessionId).ExecuteDeleteAsync();
            }
        }
    }

    [Test]
    public async Task C2758_Crash_after_verdict_then_two_sweepers_record_one_incident_for_the_batch()
    {
        var fault = new IncidentFault { Refuse = false, CrashAfterVerdict = true };
        await using var h = await WithFaultAsync(fault, twoSweepers: true);
        var ids = new List<Guid>();
        foreach (var body in new[] { "first", "second" })
            ids.Add(await h.SeedPendingMessageAsync(body, deliveryAttempts: 1, status: QueuedMessageStatus.Sent,
                origin: QueuedMessageOrigin.Channel, conversationKey: "test:one", lastDeliveryStartedAt: h.Now));

        await h.Queue.HandleDeliveryFailureAsync(h.SessionId, ids, DeliveryVerdict.NoSubmitOutput, default);
        fault.Hits.ShouldBe(1);
        foreach (var id in ids)
            (await RowAsync(h, id)).DeliveryVerdict.ShouldBe(DeliveryVerdict.NoSubmitOutput);
        (await IncidentCountAsync(h, AgentIncidentKind.DeliveryVerificationFailed)).ShouldBe(0,
            "the crash cut is after the verdict commit and before incident persistence");
        await using var db = h.CreateObserverContext();
        var claim = await db.AuditRecords.SingleAsync(a => a.EventType == AuditEventType.QueueDeliveryPendingReport
            && a.Summary.Contains(h.SessionId.ToString()));

        var first = ActivatorUtilities.CreateInstance<SessionMessageQueueService>(h.Provider);
        var second = ActivatorUtilities.CreateInstance<SessionMessageQueueService>(h.Provider);
        await Task.WhenAll(first.FlushStrandedQueuesAsync(default), second.FlushStrandedQueuesAsync(default));
        (await IncidentCountAsync(h, AgentIncidentKind.DeliveryVerificationFailed)).ShouldBe(1);
        h.Adapter.Inputs.ShouldBeEmpty();
        (await TitlesAsync(h)).Count.ShouldBe(2, "each channel row on a non-always-on session has its own page");
        (await db.AuditRecords.AnyAsync(a => a.Id == claim.Id)).ShouldBeFalse();
    }

    [Test]
    public async Task C2758_Late_prompt_after_incident_failure_prevents_retyping_and_keeps_the_failed_attempt()
    {
        var fault = new IncidentFault();
        await using var h = await WithFaultAsync(fault);
        var baseline = await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        const string body = "late transcript evidence";
        var id = await h.SeedPendingMessageAsync(body, deliveryAttempts: 1, status: QueuedMessageStatus.Sent,
            origin: QueuedMessageOrigin.Delegation, baselineSequence: baseline);
        await h.Queue.HandleDeliveryFailureAsync(h.SessionId, [id], DeliveryVerdict.NoSubmitOutput, default);
        fault.Hits.ShouldBe(1);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, body);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        (await RowAsync(h, id)).DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);

        fault.Refuse = false;
        await h.Queue.FlushStrandedQueuesAsync(default);
        (await IncidentCountAsync(h, AgentIncidentKind.DeliveryVerificationFailed)).ShouldBe(1);
        var row = await RowAsync(h, id);
        row.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        row.DeliveryAttempts.ShouldBe(1);
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    [Arguments(DeliveryVerdict.Truncated, AgentIncidentKind.TruncatedTerminalDelivery, false)]
    [Arguments(DeliveryVerdict.ForbiddenBody, AgentIncidentKind.ForbiddenTerminalBody, false)]
    [Arguments(DeliveryVerdict.Truncated, AgentIncidentKind.TruncatedTerminalDelivery, true)]
    [Arguments(DeliveryVerdict.ForbiddenBody, AgentIncidentKind.ForbiddenTerminalBody, true)]
    public async Task C2758_Incident_failure_cannot_unpark_a_terminal_result(
        DeliveryVerdict verdict, AgentIncidentKind kind, bool removeAgent)
    {
        await using var schema = removeAgent ? await TestDbFixture.CreateIsolatedSchemaAsync() : null;
        var fault = new IncidentFault();
        await using var h = await WithFaultAsync(fault, connectionString: schema?.ConnectionString);
        var truncated = verdict == DeliveryVerdict.Truncated;
        if (truncated)
        {
            await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
            h.Adapter.OnSubmitted = async body =>
            {
                await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, body[..250]);
                await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
            };
        }
        else
        {
            await using var db = h.CreateObserverContext();
            await db.AgentSessions.Where(s => s.Id == h.SessionId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.AgentKind, AgentKind.Codex));
            h.Adapter.DialogGuardEnabled = h.Adapter.ClaudeComposerChrome = false;
        }

        var id = await h.SeedPendingMessageAsync(truncated ? "clipped " + new string('x', 800) : "/usage");
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        fault.Hits.ShouldBeGreaterThan(0);
        var row = await RowAsync(h, id);
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        row.DeliveryVerdict.ShouldBe(verdict);
        row.DeliveryAttempts.ShouldBe(3);
        (await IncidentCountAsync(h, kind)).ShouldBe(0);

        await RecoverWarningAsync(h, fault, kind, removeAgent, parkedId: id);
        h.Adapter.SubmittedBodies.Count.ShouldBe(truncated ? 1 : 0);
    }

    [Test]
    public async Task C2758_Boot_wedge_commits_cancellation_and_relaunches_despite_incident_outage()
    {
        var fault = new IncidentFault();
        await using var h = await SessionMessageQueueBootWedgeTests.CreateBootWedgeHarnessAsync(
            options => options.AddInterceptors(fault));
        await using var db = h.CreateObserverContext();
        await db.AgentSessions.Where(s => s.Id == h.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.AgentKind, AgentKind.Codex));
        var taskId = await SessionMessageQueueBootWedgeTests.SeedDispatchedTaskAsync(h);
        var id = await SeedAsync(h, attempts: 1);
        await h.Queue.HandleDeliveryFailureAsync(h.SessionId, [id], DeliveryVerdict.NoSubmitOutput, default);

        fault.Hits.ShouldBeGreaterThan(0);
        (await RowAsync(h, id)).Status.ShouldBe(QueuedMessageStatus.Canceled);
        h.Adapter.Killed.ShouldBeTrue();
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId)).BootWedgeRelaunchCount.ShouldBe(1);
        fault.Refuse = false;
        await h.Queue.FlushStrandedQueuesAsync(default);
        (await IncidentCountAsync(h, AgentIncidentKind.BootWedged)).ShouldBe(1);
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId)).BootWedgeRelaunchCount.ShouldBe(1);
    }

    [Test]
    public async Task C2758_Reporting_pending_verdict_survives_audit_archival()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var fault = new IncidentFault();
        await using var h = await WithFaultAsync(fault, connectionString: schema.ConnectionString);
        var id = await SeedAsync(h, attempts: 1, origin: QueuedMessageOrigin.Ui);
        await h.Queue.HandleDeliveryFailureAsync(h.SessionId, [id], DeliveryVerdict.NoSubmitOutput, default);
        fault.Hits.ShouldBe(1);
        await using var db = h.CreateObserverContext();
        var audit = new AuditStore(db);
        var cutoff = h.Now.AddDays(1);
        await audit.ArchiveFullContentBatchAsync(cutoff, 100, default);
        var pending = await db.AuditRecords.SingleAsync(a => a.EventType == AuditEventType.QueueDeliveryPendingReport);
        pending.FullContent.ShouldNotBeNull();

        fault.Refuse = false;
        await h.Queue.FlushStrandedQueuesAsync(default);
        (await IncidentCountAsync(h, AgentIncidentKind.DeliveryVerificationFailed)).ShouldBe(1);
        await audit.ArchiveFullContentBatchAsync(cutoff, 100, default);
        (await db.AuditRecords.AnyAsync(a => a.Id == pending.Id)).ShouldBeFalse();
    }

    [Test]
    public async Task C2769_Stop_during_boot_incident_finds_the_brief_already_relaunched()
    {
        using var stop = new CancellationTokenSource();
        var fault = new IncidentFault { Refuse = false };
        await using var h = await SessionMessageQueueBootWedgeTests.CreateBootWedgeHarnessAsync(
            options => options.AddInterceptors(fault));
        await using var db = h.CreateObserverContext();
        await db.AgentSessions.Where(s => s.Id == h.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.AgentKind, AgentKind.Codex));
        var taskId = await SessionMessageQueueBootWedgeTests.SeedDispatchedTaskAsync(h);
        var id = await SeedAsync(h, attempts: 1);
        h.Adapter.RenderedScreenOverride = "Booting MCP server: codex_apps (0s • esc to interrupt)";
        fault.BeforeIncidentSave = () =>
        {
            stop.Cancel();
            return Task.FromCanceled(stop.Token);
        };
        await Should.ThrowAsync<OperationCanceledException>(() =>
            h.Queue.HandleDeliveryFailureAsync(h.SessionId, [id], DeliveryVerdict.NoSubmitOutput, stop.Token));

        stop.IsCancellationRequested.ShouldBeTrue();
        (await RowAsync(h, id)).Status.ShouldBe(QueuedMessageStatus.Canceled);
        h.Adapter.Killed.ShouldBeTrue();
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
        task.BootWedgeRelaunchCount.ShouldBe(1);
        task.AgentSessionId.ShouldNotBe(h.SessionId);
        (await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == task.AgentSessionId
            && m.Origin == QueuedMessageOrigin.Delegation)).ShouldBe(1);
        (await IncidentCountAsync(h, AgentIncidentKind.BootWedged)).ShouldBe(0);

        fault.BeforeIncidentSave = null;
        await h.Queue.FlushStrandedQueuesAsync(default);
        var incident = await db.AgentIncidents.SingleAsync(i => i.SessionId == h.SessionId && i.Kind == AgentIncidentKind.BootWedged);
        incident.Message.ShouldContain("MCP boot line still visible");
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId)).BootWedgeRelaunchCount.ShouldBe(1);
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2769_Second_pool_wedge_reports_once_after_the_agent_is_released(bool incidentOutage)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var fault = new IncidentFault { Refuse = incidentOutage };
        await using var h = await SessionMessageQueueBootWedgeTests.CreateBootWedgeHarnessAsync(
            options => options.AddInterceptors(fault), schema.ConnectionString);
        await using var db = h.CreateObserverContext();
        await db.AgentSessions.Where(s => s.Id == h.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.AgentKind, AgentKind.Codex));
        await db.Agents.Where(a => a.Id == h.AgentId)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.IsPoolDelegate, true).SetProperty(a => a.BoardId, (Guid?)null));
        var taskId = await SessionMessageQueueBootWedgeTests.SeedDispatchedTaskAsync(h, relaunchCount: 1);
        var id = await SeedAsync(h, attempts: 1, sourceTaskId: taskId);
        // A registered adapter still appears live to pool release, even after a successful kill.
        h.Adapter.BeforeKill = () => h.Runtime.TryRemove(h.SessionId, out _);
        h.Runner.SessionResponse = new(h.SessionId, null, h.Now, "Exited", 0, AgentExitReason.KilledByRequest, 0);

        await h.Queue.HandleDeliveryFailureAsync(h.SessionId, [id], DeliveryVerdict.NoSubmitOutput, default);

        h.Adapter.Killed.ShouldBeTrue();
        (await RowAsync(h, id)).Status.ShouldBe(QueuedMessageStatus.Canceled);
        var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
        task.Status.ShouldBe(AgentTaskStatus.Failed);
        task.BootWedgeRelaunchCount.ShouldBe(1);
        (await db.Agents.AnyAsync(a => a.Id == h.AgentId)).ShouldBeFalse();
        if (incidentOutage)
        {
            fault.Hits.ShouldBe(1);
            (await db.AuditRecords.CountAsync(a => a.EventType == AuditEventType.QueueDeliveryPendingReport)).ShouldBe(1);
            fault.Refuse = false;
            await h.Queue.FlushStrandedQueuesAsync(default);
        }
        await AssertSessionReportAsync(h, AgentIncidentKind.BootWedged);
        await h.Queue.FlushStrandedQueuesAsync(default);
        await AssertSessionReportAsync(h, AgentIncidentKind.BootWedged);
        h.Adapter.KillGenerationCalls.ShouldHaveSingleItem();
        h.Adapter.KillCount.ShouldBe(0);
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    public async Task C2769_Flush_error_propagates_after_recovering_the_pending_incident()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var fault = new IncidentFault();
        Guid stranded = default;
        var flushFault = new ThrowOnceSaveInterceptor(when: db => db.ChangeTracker.Entries<SessionQueuedMessage>()
            .Any(e => e.Entity.Id == stranded && e.Entity.Status == QueuedMessageStatus.Sent));
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = false,
            ConnectionString = schema.ConnectionString,
            TimeProvider = QueueTestClock.SkippingDelays(),
            ConfigureDbContext = options => options.AddInterceptors(fault, flushFault),
        });
        var id = await SeedAsync(h, attempts: 3, origin: QueuedMessageOrigin.Ui);
        await h.Queue.HandleDeliveryFailureAsync(h.SessionId, [id], DeliveryVerdict.NoSubmitOutput, default);
        fault.Hits.ShouldBe(1);
        fault.Refuse = false;
        stranded = await h.SeedPendingMessageAsync("stranded brief", origin: QueuedMessageOrigin.Delegation);

        var error = await Should.ThrowAsync<InvalidOperationException>(() => h.Queue.FlushStrandedQueuesAsync(default));
        error.Message.ShouldContain(nameof(ThrowOnceSaveInterceptor));
        (await IncidentCountAsync(h, AgentIncidentKind.DeliveryVerificationFailed)).ShouldBe(1);
        (await RowAsync(h, stranded)).Status.ShouldBe(QueuedMessageStatus.Pending);
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    public async Task C2769_Slow_incident_repair_starts_after_stranded_delivery()
    {
        var fault = new IncidentFault();
        await using var h = await WithFaultAsync(fault);
        var baseline = await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        var id = await h.SeedPendingMessageAsync("opening brief", deliveryAttempts: 1,
            status: QueuedMessageStatus.Sent, baselineSequence: baseline);
        await h.Queue.HandleDeliveryFailureAsync(h.SessionId, [id], DeliveryVerdict.NoSubmitOutput, default);
        fault.Hits.ShouldBe(1);
        await h.InsertStoreVisibleTurnAsync("opening brief", "answered");
        const string body = "stranded delegation";
        var stranded = await h.SeedPendingMessageAsync(body, origin: QueuedMessageOrigin.Delegation);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fault.Refuse = false;
        fault.BeforeIncidentSave = () =>
        {
            entered.TrySetResult();
            return release.Task;
        };
        var sweep = h.Queue.FlushStrandedQueuesAsync(default);
        int flushed;
        try
        {
            await Task.WhenAny(entered.Task, sweep);
            entered.Task.IsCompleted.ShouldBeTrue();
            (await RowAsync(h, stranded)).DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
            h.Adapter.SubmittedBodies.ShouldBe([body]);
        }
        finally
        {
            release.TrySetResult();
            flushed = await sweep;
        }
        flushed.ShouldBe(1);
        (await IncidentCountAsync(h, AgentIncidentKind.DeliveryVerificationFailed)).ShouldBe(1);
        (await RowAsync(h, id)).DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(4)]
    public async Task C2769_Four_reports_per_sweep_including_unreadable_records(int unreadable)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var fault = new IncidentFault();
        await using var h = await WithFaultAsync(fault, connectionString: schema.ConnectionString);
        await using var db = h.CreateObserverContext();
        for (var i = 0; i < unreadable; i++)
            db.AuditRecords.Add(new AuditRecord
            {
                Id = Guid.NewGuid(), CreatedAt = h.Now.AddHours(-1),
                EventType = AuditEventType.QueueDeliveryPendingReport, FullContent = "[]",
            });
        await db.SaveChangesAsync();
        for (var i = unreadable; i < 5; i++)
        {
            var id = await SeedAsync(h, attempts: 1, origin: QueuedMessageOrigin.Ui);
            await h.Queue.HandleDeliveryFailureAsync(h.SessionId, [id], DeliveryVerdict.NoSubmitOutput, default);
        }
        fault.Hits.ShouldBe(5 - unreadable);
        fault.Refuse = false;
        await h.Queue.FlushStrandedQueuesAsync(default);
        (await IncidentCountAsync(h, AgentIncidentKind.DeliveryVerificationFailed)).ShouldBe(4 - unreadable);
        await h.Queue.FlushStrandedQueuesAsync(default);
        (await IncidentCountAsync(h, AgentIncidentKind.DeliveryVerificationFailed)).ShouldBe(5 - unreadable);
        (await db.AuditRecords.CountAsync(a => a.EventType == AuditEventType.QueueDeliveryPendingReport))
            .ShouldBe(unreadable);
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    public async Task C2769_Always_on_recovers_the_failed_generation_during_an_incident_outage()
    {
        var fault = new IncidentFault();
        await using var h = await WithFaultAsync(fault, alwaysOn: true);
        var id = await SeedAsync(h, attempts: 1, origin: QueuedMessageOrigin.Ui);
        var generation = (await RowAsync(h, id)).LastDeliveryGeneration.ShouldNotBeNull();
        await h.Queue.HandleDeliveryFailureAsync(h.SessionId, [id], DeliveryVerdict.NoSubmitOutput, default,
            capturedGeneration: generation);

        fault.Hits.ShouldBe(1);
        h.Adapter.KillGenerationCalls.ShouldBe([generation]);
        h.Adapter.Killed.ShouldBeTrue();
        var row = await RowAsync(h, id);
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        row.SentAt.ShouldBeNull();
        row.DeliveryAttempts.ShouldBe(1);
        row.DeliveryVerdict.ShouldBe(DeliveryVerdict.NoSubmitOutput);
        (await IncidentCountAsync(h, AgentIncidentKind.DeliveryVerificationFailed)).ShouldBe(0);
        fault.Refuse = false;
        await h.Queue.FlushStrandedQueuesAsync(default);
        (await IncidentCountAsync(h, AgentIncidentKind.DeliveryVerificationFailed)).ShouldBe(1);
        h.Adapter.KillGenerationCalls.ShouldHaveSingleItem();
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    public async Task C2769_Recovered_blind_matcher_report_keeps_the_refund_and_failure_detail()
    {
        var fault = new IncidentFault();
        await using var h = await WithFaultAsync(fault, alwaysOn: true);
        await h.Runtime.ObserveTranscriptAsync(
            SessionMessageQueueDeliveryVerificationTests.PoisonToolCall(h.SessionId, 1, h.Clock), default);
        await h.InsertStoreVisibleTurnAsync("earlier prompt", "earlier answer");
        var id = await h.SeedPendingMessageAsync("unconfirmed", deliveryAttempts: 1,
            baselineSequence: await h.CurrentTranscriptMaxSequenceAsync(), status: QueuedMessageStatus.Sent,
            lastDeliveryStartedAt: h.Now);
        await h.Queue.HandleDeliveryFailureAsync(h.SessionId, [id], DeliveryVerdict.NoTranscriptRecord, default,
            capturedGeneration: (await RowAsync(h, id)).LastDeliveryGeneration);
        fault.Hits.ShouldBe(1);
        (await IncidentCountAsync(h, AgentIncidentKind.DeliveryVerificationFailed)).ShouldBe(0);
        await h.MarkWorkingAsync();
        fault.Refuse = false;
        await h.Queue.FlushStrandedQueuesAsync(default);

        await using var db = h.CreateObserverContext();
        var incident = await db.AgentIncidents.SingleAsync(i => i.SessionId == h.SessionId);
        incident.Kind.ShouldBe(AgentIncidentKind.DeliveryVerificationFailed);
        incident.Severity.ShouldBe(AlertSeverity.Warning);
        incident.Message.ShouldContain("matcher was blind");
        incident.Message.ShouldContain("22001");
        incident.Message.ShouldContain("attempt was refunded");
        var row = await RowAsync(h, id);
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        row.DeliveryAttempts.ShouldBe(0);
        row.DeliveryVerdict.ShouldBe(DeliveryVerdict.NoTranscriptRecord);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    public async Task C2758_Reporting_screen_warning_follows_the_expectation_outcome()
    {
        await using var f = await ExpectationDeliveryFixture.CreateAsync(
            observable: false, clock: QueueTestClock.SkippingDelays());
        f.Harness.Adapter.OnSubmitted = _ => Task.CompletedTask;
        var nudge = await f.NudgeAsync();
        int? atOutcome = null;
        var result = await f.Sender.SendAsync(f.SessionId, await f.GenerationAsync(), f.Harness.AgentId, nudge.Body,
            (_, _) => Task.FromResult(true), default, async (_, _) =>
            {
                atOutcome = await IncidentCountAsync(f.Harness, AgentIncidentKind.DeliveryUnverified);
            });

        result.Reason.ShouldBe("screen_only_submit");
        atOutcome.ShouldBe(0);
        (await IncidentCountAsync(f.Harness, AgentIncidentKind.DeliveryUnverified)).ShouldBe(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2758_Reporting_screen_warning_is_retried_without_repeating_the_submit(bool removeAgent)
    {
        await using var schema = removeAgent ? await TestDbFixture.CreateIsolatedSchemaAsync() : null;
        var fault = new IncidentFault();
        await using var h = await WithFaultAsync(fault, connectionString: schema?.ConnectionString);
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;
        const string body = "submitted on an unobservable transcript";
        var id = await h.SeedPendingMessageAsync(body);
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        fault.Hits.ShouldBeGreaterThan(0);
        (await RowAsync(h, id)).DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        (await IncidentCountAsync(h, AgentIncidentKind.DeliveryUnverified)).ShouldBe(0);

        await RecoverWarningAsync(h, fault, AgentIncidentKind.DeliveryUnverified, removeAgent);
        h.Adapter.SubmittedBodies.ShouldBe([body]);
    }

    private static async Task RecoverWarningAsync(
        BridgeQueueHarness h, IncidentFault fault, AgentIncidentKind kind, bool removeAgent, Guid? parkedId = null)
    {
        if (removeAgent)
        {
            await using var db = h.CreateObserverContext();
            await db.AgentSupervisionStates.Where(s => s.AgentId == h.AgentId).ExecuteDeleteAsync();
            await db.Agents.Where(a => a.Id == h.AgentId).ExecuteDeleteAsync();
        }
        fault.Refuse = false;
        await h.Queue.FlushStrandedQueuesAsync(default);
        if (removeAgent)
            await AssertSessionReportAsync(h, kind, parkedId);
        else
            (await IncidentCountAsync(h, kind)).ShouldBe(1);
    }

    private static async Task AssertSessionReportAsync(BridgeQueueHarness h, AgentIncidentKind kind, Guid? parkedId = null)
    {
        await using var db = h.CreateObserverContext();
        var incidents = await db.AgentIncidents.Where(i => i.SessionId == h.SessionId && i.Kind == kind).ToListAsync();
        incidents.ShouldHaveSingleItem().AgentId.ShouldBeNull();
        var alerts = await db.Alerts.Where(a => a.SessionId == h.SessionId && a.Source == "supervisor").ToListAsync();
        if (parkedId is Guid id)
        {
            // A parked row also owes a separate lost-delivery page keyed by the message.
            var page = alerts.Single(a => a.Id == id);
            page.DedupKey.ShouldBe($"supervisor:DeliveryLost:{id:D}");
            alerts.Remove(page);
        }
        var alert = alerts.ShouldHaveSingleItem();
        alert.AgentId.ShouldBeNull();
        alert.DedupKey.ShouldBe($"supervisor:{kind}:{h.SessionId:D}");
        (await db.AuditRecords.AnyAsync(a => a.EventType == AuditEventType.QueueDeliveryPendingReport)).ShouldBeFalse();
    }

    private sealed class IncidentFault : SaveChangesInterceptor
    {
        public Func<Task>? BeforeIncidentSave { get; set; }
        public bool Refuse { get; set; } = true;
        public bool CrashAfterVerdict { get; set; }
        public int Hits { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<AgentIncident>().Any(e => e.State == EntityState.Added))
            {
                if (BeforeIncidentSave is not null)
                    await BeforeIncidentSave();
                if (Refuse)
                {
                    Hits++;
                    throw new TimeoutException("incident store unavailable");
                }
            }
            return result;
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (CrashAfterVerdict && eventData.Context!.ChangeTracker.Entries<SessionQueuedMessage>()
                .Any(e => e.Entity.DeliveryVerdict == DeliveryVerdict.NoSubmitOutput))
            {
                CrashAfterVerdict = false;
                Hits++;
                throw new InvalidOperationException("stop after committed verdict");
            }
            return ValueTask.FromResult(result);
        }
    }

    private static Task<Guid> SeedTypedAsync(
        BridgeQueueHarness h, int attempts, TimeSpan startedAgo,
        QueuedMessageOrigin origin = QueuedMessageOrigin.Delegation) =>
        h.SeedPendingMessageAsync(
            "opening brief", deliveryAttempts: attempts, status: QueuedMessageStatus.Sent,
            origin: origin, createdAtUtc: h.Now - TimeSpan.FromMinutes(10),
            lastDeliveryStartedAt: h.Now - startedAgo);

    private static async Task<Guid> SeedAsync(
        BridgeQueueHarness h, int attempts, QueuedMessageOrigin origin = QueuedMessageOrigin.Delegation,
        Guid? sourceTaskId = null)
    {
        var id = await h.SeedPendingMessageAsync(
            "opening brief", deliveryAttempts: attempts, status: QueuedMessageStatus.Sent, origin: origin);
        if (sourceTaskId is Guid taskId)
        {
            await using var db = h.CreateObserverContext();
            await db.SessionQueuedMessages.Where(m => m.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.SourceTaskId, taskId));
        }

        return id;
    }

    private static async Task<List<string>> TitlesAsync(BridgeQueueHarness h)
    {
        await using var db = h.CreateObserverContext();
        return await db.Alerts.Where(a => a.SessionId == h.SessionId)
            .OrderBy(a => a.CreatedAt).Select(a => a.Title).ToListAsync();
    }

    private static async Task<int> IncidentCountAsync(BridgeQueueHarness h, AgentIncidentKind kind)
    {
        await using var db = h.CreateObserverContext();
        return await db.AgentIncidents.CountAsync(i => i.SessionId == h.SessionId && i.Kind == kind);
    }

    private static async Task<SessionQueuedMessage> RowAsync(BridgeQueueHarness h, Guid id)
    {
        await using var db = h.CreateObserverContext();
        return await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == id);
    }

    private static async Task SetStatusAsync(BridgeQueueHarness h, SessionStatus status)
    {
        await using var db = h.CreateObserverContext();
        await db.AgentSessions.Where(s => s.Id == h.SessionId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, status));
    }

    private static async Task SetAgentStatusAsync(BridgeQueueHarness h, AgentStatus status)
    {
        await using var db = h.CreateObserverContext();
        await db.Agents.Where(a => a.Id == h.AgentId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, status));
    }
}
