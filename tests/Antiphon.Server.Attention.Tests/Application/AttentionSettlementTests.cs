using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.AttentionServiceFixture;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class AttentionSettlementTests
{
    private static readonly DateTime Now = new(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime At = Now.AddHours(-1);

    [Test]
    public async Task Late_reports_include_the_new_pending_notice_and_all_32_untold_superseded_ones()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var expected = new List<Guid>();
        for (int i = 0; i < 33; i++)
        {
            var task = AddTask(db, AgentTaskStatus.Failed);
            // The original failure was read before the late report existed.
            task.ReceivedReportCompletedAt = task.CompletedAt;
            task.ReceivedReportSessionId = task.ParentSessionId;
            var notice = Late(db, task, i == 32 ? TaskSupervisionNoticeState.Pending : TaskSupervisionNoticeState.Superseded);
            notice.CreatedAt = At.AddMinutes(i + 1);
            expected.Add(task.Id);
        }
        Late(db, AddTask(db, AgentTaskStatus.Failed), TaskSupervisionNoticeState.Told);
        await db.SaveChangesAsync();

        var items = await Service(db).BuildSupervisionNoticeItemsAsync(default);
        items.Select(i => i.TaskId!.Value).ShouldBe(expected);
    }

    /// <summary>CARD-2871: only a Pending notice that no sweep can settle; an ordinary one is still on its way.</summary>
    [Test]
    [Arguments(TaskSupervisionNoticePurpose.CeilingParent)]
    [Arguments(TaskSupervisionNoticePurpose.FailureDelegate)]
    public async Task A_notice_of_another_purpose_shows_only_while_its_pointer_is_unproven(TaskSupervisionNoticePurpose purpose)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        TaskSupervisionNotice Notice(TaskSupervisionNoticeState state, string? reason)
        {
            var notice = Late(db, AddTask(db, AgentTaskStatus.Working), state);
            notice.Purpose = purpose;
            notice.ReasonCode = reason;
            return notice;
        }
        var unproven = Notice(TaskSupervisionNoticeState.Pending, "queue_pointer_content_mismatch");
        Notice(TaskSupervisionNoticeState.Pending, null);
        Notice(TaskSupervisionNoticeState.Pending, "recipient_not_running");
        Notice(TaskSupervisionNoticeState.Superseded, "queue_pointer_content_mismatch");
        Notice(TaskSupervisionNoticeState.Told, null);
        await db.SaveChangesAsync();

        var item = (await Service(db).BuildSupervisionNoticeItemsAsync(default)).ShouldHaveSingleItem();

        item.TaskId.ShouldBe(unproven.TaskId);
        item.Evidence.ShouldContain("reason=queue_pointer_content_mismatch");
    }

    [Test]
    public async Task Only_a_linked_success_after_failure_resolves_an_untold_late_report()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var followUp = AddTask(db, AgentTaskStatus.Failed, AddCard(db));
        var repair = AddTask(db, AgentTaskStatus.Failed, AddCard(db));
        var branch = AddTask(db, AgentTaskStatus.Failed, AddCard(db));
        var retry = AddTask(db, AgentTaskStatus.Failed, AddCard(db));
        var open = AddTask(db, AgentTaskStatus.Failed, AddCard(db));
        var cardless = AddTask(db, AgentTaskStatus.Failed);
        foreach (var task in new[] { followUp, repair, branch, retry, open, cardless })
            Late(db, task, TaskSupervisionNoticeState.Superseded);
        // The same role replaces the failed work, and so does a Debug or Code task.
        followUp.Role = AgentTaskRole.Merge;
        repair.Role = AgentTaskRole.Code;
        branch.Role = AgentTaskRole.Review;
        var merged = AddTask(db, AgentTaskStatus.Succeeded, followUp.CardId, 10);
        merged.Role = AgentTaskRole.Merge;
        merged.FollowUpOfTaskId = followUp.Id;
        var repaired = AddTask(db, AgentTaskStatus.Succeeded, repair.CardId, 10);
        repaired.Role = AgentTaskRole.Debug;
        repaired.RepairSourceTaskId = repair.Id;
        var coded = AddTask(db, AgentTaskStatus.Succeeded, branch.CardId, 10);
        coded.Role = AgentTaskRole.Code;
        branch.WorktreeBranch = coded.WorktreeBranch = "feat/fix";
        retry.Attempt++;
        retry.Status = AgentTaskStatus.Succeeded;
        retry.DispatchedAt = At.AddMinutes(1);
        retry.CompletedAt = At.AddMinutes(10);
        AddTask(db, AgentTaskStatus.Failed, open.CardId, 10).RepairSourceTaskId = open.Id;
        AddTask(db, AgentTaskStatus.Succeeded, open.CardId, -10).FollowUpOfTaskId = open.Id;
        AddTask(db, AgentTaskStatus.Succeeded, open.CardId, 1).FollowUpOfTaskId = open.Id; // Created at failure.
        AddTask(db, AgentTaskStatus.Succeeded, null, 10);
        await db.SaveChangesAsync();

        var items = await Service(db).BuildSupervisionNoticeItemsAsync(default);
        items.Select(i => i.TaskId!.Value).ShouldBe([open.Id, cardless.Id], ignoreOrder: true);
    }

    [Test]
    [Arguments("other-review")]
    [Arguments("already-running")]
    [Arguments("report-after-success")]
    [Arguments("follow-up-review-found")]
    [Arguments("follow-up-investigate")]
    public async Task Unrelated_or_overlapping_success_leaves_the_late_report_visible(string scenario)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var failed = AddTask(db, AgentTaskStatus.Failed, AddCard(db));
        failed.Role = AgentTaskRole.Code;
        failed.WorktreeBranch = "feat/slice-5";
        var notice = Late(db, failed, TaskSupervisionNoticeState.Superseded);
        var sibling = AddTask(db, AgentTaskStatus.Succeeded, failed.CardId, 10);
        sibling.Role = scenario == "other-review" ? AgentTaskRole.Review : AgentTaskRole.Code;
        sibling.WorktreeBranch = "feat/slice-6";
        if (scenario == "already-running")
        {
            sibling.CreatedAt = At.AddSeconds(-30);
            sibling.WorktreeBranch = failed.WorktreeBranch;
        }
        if (scenario == "report-after-success")
            notice.CreatedAt = At.AddMinutes(11);
        if (scenario.StartsWith("follow-up"))
        {
            // It examined the failed work; nothing replaced it.
            sibling.FollowUpOfTaskId = failed.Id;
            sibling.Role = scenario == "follow-up-investigate" ? AgentTaskRole.Investigate : AgentTaskRole.Review;
        }
        if (scenario == "follow-up-review-found")
            db.StageOutcomes.Add(new StageOutcome
            {
                Id = Guid.NewGuid(), StageTaskId = sibling.Id, CardId = sibling.CardId, Stage = OrchestrationStage.Review,
                Source = StageOutcomeSource.Delegate, RecordedAt = sibling.CompletedAt!.Value,
                Outcome = StageOutcomeKind.Found, ReviewedSourceSha = new string('a', 40),
            });
        await db.SaveChangesAsync();

        var items = await Service(db).BuildSupervisionNoticeItemsAsync(default);
        items.ShouldHaveSingleItem().TaskId.ShouldBe(failed.Id);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Completion_requires_this_settlement_and_this_caller(bool keyed)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var received = AddTask(db);
        var earlier = AddTask(db);
        var replaced = AddTask(db);
        var unread = AddTask(db);
        var blocked = AddTask(db, AgentTaskStatus.Blocked);
        foreach (var task in new[] { received, earlier, replaced, unread, blocked })
        {
            if (task != unread)
            {
                task.ReceivedReportCompletedAt = task == earlier ? At.AddSeconds(-1) : At;
                task.ReceivedReportSessionId = task == replaced ? Guid.NewGuid() : task.ParentSessionId;
            }
            if (keyed) Note(db, task, LandNotificationKind.TaskCompletion);
            else Message(db, task, QueuedMessageOrigin.Delegation, $"task:{task.Id:N}");
        }
        Note(db, received, LandNotificationKind.ProviderInputWait);
        await db.SaveChangesAsync();

        var items = (await Service(db).GetAsync(default, includeProgressProbe: false)).Items;
        var kind = keyed ? AttentionKind.LandOutcomeUnconfirmed : AttentionKind.CallerNoteUndelivered;
        items.Where(i => i.Kind == kind && (keyed || i.MessageId != null))
            .Select(i => i.TaskId!.Value).ShouldBe([earlier.Id, replaced.Id, unread.Id, blocked.Id], ignoreOrder: true);
        items.ShouldContain(i => i.Kind == AttentionKind.CallerNoteUndelivered && i.TaskId == received.Id
            && i.Headline.Contains("Provider input decision"));
    }

    [Test]
    public async Task Aged_notes_follow_their_own_request_and_leave_the_refusal_visible()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = AddTask(db);
        Guid Request(bool pending) => db.AgentTaskLandRequests.Add(new AgentTaskLandRequest
        {
            Id = Guid.NewGuid(), TaskId = task.Id, RequestedAt = At, LastEvaluatedAt = At, LastProgressAt = At,
            State = pending ? LandRequestState.Queued : LandRequestState.Completed, IsPending = pending,
        }).Entity.Id;
        var ended = Request(false);
        var pending = Request(true);
        Note(db, task, LandNotificationKind.Aged, ended);
        var open = Note(db, task, LandNotificationKind.Aged, pending);
        var refused = Note(db, task, LandNotificationKind.Outcome, ended);
        await db.SaveChangesAsync();

        // Inspect membership before the feed folds multiple receipts for one task.
        var notes = await new AttentionStore(db).ListUnconfirmedLandNotesAsync(400, 400, default);
        notes.Select(n => n.Id).ShouldBe([open.Id, refused.Id], ignoreOrder: true);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Dispatch_warnings_end_with_the_task_even_before_materialization(bool materialized)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var counter = new FullCommandCounter();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, counter));
        var working = AddTask(db, AgentTaskStatus.Working);
        var blocked = AddTask(db, AgentTaskStatus.Blocked);
        foreach (var task in new[] { working, blocked, AddTask(db, AgentTaskStatus.Canceled) })
        {
            if (materialized) Note(db, task, LandNotificationKind.DispatchBase);
            else db.AgentTaskDispatchWarningIntents.Add(new AgentTaskDispatchWarningIntent
            {
                Id = Guid.NewGuid(), TaskId = task.Id, NotificationId = Guid.NewGuid(),
                DispatchEventId = AddEvent(db, task, AgentTaskEventType.Dispatched),
                ReplyTo = task.ReplyTo, ParentSessionId = task.ParentSessionId, CreatedAt = At, NextAttemptAt = At,
            });
        }
        await db.SaveChangesAsync();
        counter.Reset();

        var items = await Service(db).BuildLandItemsAsync(Now, default);
        items.Where(i => i.Kind == AttentionKind.DispatchWarningUnconfirmed).Select(i => i.TaskId!.Value)
            .ShouldBe([working.Id, blocked.Id], ignoreOrder: true);
        counter.Total.ShouldBeLessThanOrEqualTo(5, counter.Roster());
    }

    [Test]
    public async Task A_parked_keyed_warning_still_needs_a_delivery_decision_after_the_task_ends()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = AddTask(db);
        var note = Note(db, task, LandNotificationKind.DispatchBase);
        var message = new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = task.ParentSessionId!.Value, SourceLandNotificationId = note.Id,
            Sequence = 1, Body = note.Body, CreatedAt = At, DeliveryAttempts = 3, Status = QueuedMessageStatus.Pending,
        };
        note.QueueMessageId = message.Id;
        db.SessionQueuedMessages.Add(message);
        await db.SaveChangesAsync();

        var items = await Service(db).BuildLandItemsAsync(Now, default);
        items.Single(i => i.MessageId == message.Id).Evidence.ShouldContain("parked=True");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Check_notes_end_with_the_task_but_blocked_is_open(bool keyed)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var blocked = AddTask(db, AgentTaskStatus.Blocked);
        foreach (var task in new[] { blocked, AddTask(db, AgentTaskStatus.Failed), AddTask(db) })
        {
            if (keyed) Note(db, task, LandNotificationKind.LegacyCheckNote);
            else Message(db, task, QueuedMessageOrigin.Check, AgentTaskCheckService.ConversationKey(task.Id));
        }
        await db.SaveChangesAsync();

        var items = (await Service(db).GetAsync(default, includeProgressProbe: false)).Items;
        items.Where(i => i.LandNotificationId != null || i.Kind == AttentionKind.CallerNoteUndelivered && i.MessageId != null)
            .Select(i => i.TaskId!.Value).ShouldBe([blocked.Id]);
    }

    [Test]
    public async Task A_once_typed_pending_Check_stays_visible_after_failure()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = AddTask(db, AgentTaskStatus.Failed);
        var message = Message(db, task, QueuedMessageOrigin.Check, AgentTaskCheckService.ConversationKey(task.Id));
        message.DeliveryAttempts = 1;
        await db.SaveChangesAsync();

        var items = (await Service(db).GetAsync(default, includeProgressProbe: false)).Items;
        items.Single(i => i.MessageId == message.Id).Kind.ShouldBe(AttentionKind.CallerNoteUndelivered);
    }

    [Test]
    public async Task Investigations_count_only_recent_incidents_and_show_the_latest_per_session()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var first = AddSession(db);
        var second = AddSession(db);
        void Incident(Guid session, int hours) => db.AgentIncidents.Add(new AgentIncident
        {
            Id = Guid.NewGuid(), SessionId = session, Kind = AgentIncidentKind.OrchestratorInvestigation,
            Message = $"case {hours}", CreatedAt = Now.AddHours(-hours),
        });
        Incident(first, 25);
        Incident(first, 1);
        Incident(first, 24);
        Incident(second, 2);
        await db.SaveChangesAsync();

        var items = (await Service(db).GetAsync(default, includeProgressProbe: false)).Items
            .Where(i => i.Kind == AttentionKind.OrchestratorInvestigation).ToList();
        items.Count.ShouldBe(2);
        var recent = items.Single(i => i.SessionId == first);
        recent.SinceUtc.ShouldBe(Now.AddHours(-1));
        recent.Headline.ShouldContain("2 investigations");
        recent.Headline.ShouldContain("case 1");
        items.Single(i => i.SessionId == second).Headline.ShouldContain("1 investigation");
    }

    [Test]
    public async Task Only_a_later_bound_Review_verdict_on_the_same_card_resolves_the_warning()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        AgentTask Review(Guid? card, int minutes, StageOutcomeKind outcome = StageOutcomeKind.Clean, bool bound = true)
        {
            var task = AddTask(db, AgentTaskStatus.Succeeded, card, minutes);
            task.Role = AgentTaskRole.Review;
            task.Stage = OrchestrationStage.Review;
            db.StageOutcomes.Add(new StageOutcome
            {
                Id = Guid.NewGuid(), StageTaskId = task.Id, CardId = card, Stage = OrchestrationStage.Review,
                Source = StageOutcomeSource.Delegate, RecordedAt = task.CompletedAt!.Value, Outcome = outcome,
                ReviewedSourceSha = bound ? new string('a', 40) : null,
            });
            return task;
        }
        var clean = Review(AddCard(db), 0, bound: false);
        var found = Review(AddCard(db), 0, bound: false);
        var open = Review(AddCard(db), 0, bound: false);
        var cardless = Review(null, 0, bound: false);
        Review(clean.CardId, 10);
        Review(found.CardId, 10, StageOutcomeKind.Found);
        Review(open.CardId, -1);
        Review(open.CardId, 0);
        Review(open.CardId, 1, StageOutcomeKind.Skipped);
        Review(open.CardId, 2, StageOutcomeKind.Found, bound: false);
        Review(open.CardId, 3).Status = AgentTaskStatus.Failed;
        Review(open.CardId, 4).Role = AgentTaskRole.Code;
        Review(null, 1);
        await db.SaveChangesAsync();

        var rows = await new AttentionStore(db).ListUnboundReviewsAsync(Now.AddDays(-1), default);
        rows.Select(r => r.ReviewId).ShouldBe([open.Id, cardless.Id], ignoreOrder: true);
    }

    private static AttentionService Service(AppDbContext db) =>
        BuildService(new FakeRunnerClient(), db: db, timeProvider: new FakeTimeProvider(Now));

    private static Guid AddSession(AppDbContext db) =>
        db.AgentSessions.Add(new AgentSession { Id = Guid.NewGuid(), CreatedAt = At.AddHours(-1) }).Entity.Id;

    private static AgentTask AddTask(AppDbContext db, AgentTaskStatus status = AgentTaskStatus.Succeeded,
        Guid? card = null, int minutes = 0)
    {
        var id = Guid.NewGuid();
        return db.AgentTasks.Add(new AgentTask
        {
            Id = id, RootTaskId = id, CardId = card, Title = "delegate", Status = status,
            CreatedAt = At.AddMinutes(minutes - 1), CompletedAt = status == AgentTaskStatus.Working ? null : At.AddMinutes(minutes),
            ParentSessionId = AddSession(db), ReplyTo = AgentTaskReplyTo.Session,
        }).Entity;
    }

    private static Guid AddCard(AppDbContext db)
    {
        var column = db.BoardColumns.Local.SingleOrDefault();
        if (column == null)
        {
            var project = new Project { Id = Guid.NewGuid(), Name = "attention" };
            var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "attention" };
            column = new BoardColumn { Id = Guid.NewGuid(), BoardId = board.Id, StateKey = "backlog", Name = "Backlog" };
            db.AddRange(project, board, column);
        }
        return db.Cards.Add(new Card
        {
            Id = Guid.NewGuid(), BoardId = column.BoardId, BoardColumnId = column.Id,
            Identifier = $"CARD-{2833 + db.Cards.Local.Count}", Title = "attention",
        }).Entity.Id;
    }

    private static TaskSupervisionNotice Late(AppDbContext db, AgentTask task, TaskSupervisionNoticeState state) =>
        db.TaskSupervisionNotices.Add(new TaskSupervisionNotice
        {
            Id = Guid.NewGuid(), TaskId = task.Id, Attempt = task.Attempt, SourceEventId = AddEvent(db, task, AgentTaskEventType.Failed),
            RecipientSessionId = task.ParentSessionId,
            Purpose = TaskSupervisionNoticePurpose.LateFailedParent, State = state, CreatedAt = At, NextAttemptAt = At,
        }).Entity;

    private static Guid AddEvent(AppDbContext db, AgentTask task, AgentTaskEventType type) =>
        db.AgentTaskEvents.Add(new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, At = At, Type = type,
        }).Entity.Id;

    private static AgentTaskLandNotification Note(AppDbContext db, AgentTask task, LandNotificationKind kind,
        Guid? request = null) => db.AgentTaskLandNotifications.Add(new AgentTaskLandNotification
        {
            Id = Guid.NewGuid(), TaskId = task.Id, ParentSessionId = task.ParentSessionId, ReplyTo = task.ReplyTo,
            CreatedAt = At, NextAttemptAt = At, Kind = kind, RequestId = request, Body = "caller note",
            SourceEventId = AddEvent(db, task, kind == LandNotificationKind.Outcome
                ? AgentTaskEventType.LandRefused : AgentTaskEventType.Completed),
        }).Entity;

    private static SessionQueuedMessage Message(AppDbContext db, AgentTask task, QueuedMessageOrigin origin, string key) =>
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = task.ParentSessionId!.Value, Sequence = 1, Origin = origin,
            CreatedAt = At, Body = "caller note", ConversationKey = key,
            SourceTaskId = origin == QueuedMessageOrigin.Check ? null : task.Id,
        }).Entity;
}
