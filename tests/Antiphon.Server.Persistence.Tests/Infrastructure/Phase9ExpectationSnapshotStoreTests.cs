using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ExpectationSnapshotStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Board_task_event_episode_backlog_and_activity_reads_scope_and_bound_as_the_snapshot_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-3951");
        var projectId = db.Boards.Single(b => b.Id == boardId).ProjectId;
        var (otherBoardId, otherCardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-3952");
        var otherProjectId = db.Boards.Single(b => b.Id == otherBoardId).ProjectId;
        var siblingBoard = new Board { Id = Guid.NewGuid(), ProjectId = projectId, Name = "sibling", CreatedAt = At, UpdatedAt = At };
        db.Boards.Add(siblingBoard);
        db.BoardColumns.Add(new BoardColumn
        {
            Id = Guid.NewGuid(), BoardId = siblingBoard.Id, StateKey = "backlog", Name = "Backlog", CardStatus = CardStatus.Backlog,
            CreatedAt = At, UpdatedAt = At,
        });
        await db.SaveChangesAsync();
        var siblingCardId = await Phase9Rows.AddCardAsync(db, siblingBoard.Id, "CARD-3953");
        var archivedCardId = await Phase9Rows.AddCardAsync(db, boardId, "CARD-3954");
        db.Cards.Single(c => c.Id == archivedCardId).ArchivedAt = At;

        var standing = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        standing.StandingAgentId = Guid.NewGuid();
        var live = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopping, At);
        live.CardId = cardId;
        var created = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Created, At);
        created.CardId = siblingCardId;
        db.AgentSessions.AddRange(standing, live, created);
        AgentTask Task(AgentTaskStatus status, Guid? card, Guid? project = null, DateTime? dispatched = null)
        {
            var task = Phase9Rows.Task(At.AddHours(-3), cardId: card, status: status);
            task.ProjectId = project;
            task.DispatchedAt = dispatched;
            db.AgentTasks.Add(task);
            return task;
        }
        var openOnCard = Task(AgentTaskStatus.Blocked, cardId);
        openOnCard.Result = "partial";
        var recentOnSibling = Task(AgentTaskStatus.Succeeded, siblingCardId, dispatched: At.AddMinutes(-10));
        Task(AgentTaskStatus.Succeeded, cardId, dispatched: At.AddMinutes(-31));
        Task(AgentTaskStatus.Succeeded, cardId, dispatched: At.AddMinutes(1));
        var cardless = Task(AgentTaskStatus.Queued, null, projectId);
        cardless.ParentSessionId = standing.Id;
        Task(AgentTaskStatus.Queued, null, otherProjectId);
        Task(AgentTaskStatus.Queued, otherCardId);
        var occupant = Task(AgentTaskStatus.Working, null, projectId);
        occupant.AgentSessionId = live.Id;
        occupant.RemoteWorktreePath = "/remote";
        Task(AgentTaskStatus.Working, null).RunnerId = "server2";
        Task(AgentTaskStatus.Dispatched, null).CapacityWaitRetained = true;
        Task(AgentTaskStatus.Working, null).Role = AgentTaskRole.Check;
        AgentTaskEvent Event(AgentTask task, AgentTaskEventType type, DateTime at) => new()
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = type, Detail = type.ToString(), At = at,
        };
        var dispatchedEvent = Event(openOnCard, AgentTaskEventType.Dispatched, At.AddMinutes(-5));
        var heldEvent = Event(openOnCard, AgentTaskEventType.HeldAged, At.AddMinutes(-4));
        db.AgentTaskEvents.AddRange(dispatchedEvent, heldEvent, Event(openOnCard, AgentTaskEventType.Check, At.AddMinutes(-1)),
            Event(openOnCard, AgentTaskEventType.Held, At.AddMinutes(1)));
        db.ExpectationWatchStates.Add(new ExpectationWatchState { Id = Guid.NewGuid(), DirectiveId = "snap", ConfigDigest = "d", UpdatedAt = At });
        ExpectationEpisode Episode(string subject, string digest, DateTime? resolved) => new()
        {
            Id = Guid.NewGuid(), DirectiveId = "snap", Kind = ExpectationEpisodeKind.UndeliveredNote, SubjectKey = subject,
            FirstObservedAt = At, LastObservedAt = At, ResolvedAt = resolved, Evidence = "e", ConfigDigest = digest,
        };
        db.ExpectationEpisodes.AddRange(Episode("open", "d", null), Episode("resolved", "d", At), Episode("old", "x", null));
        db.TranscriptEntries.AddRange(
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = live.Id, Sequence = 1, Kind = TranscriptKinds.AssistantText, Text = "work", Timestamp = At.AddMinutes(-6), CreatedAt = At },
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = live.Id, Sequence = 2, Kind = TranscriptKinds.UserPrompt, Text = "[expectation-nudge:x] go", Timestamp = At.AddMinutes(-2), CreatedAt = At },
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = live.Id, Sequence = 3, Kind = TranscriptKinds.AssistantText, Text = "ok [expectation-ack:x]", Timestamp = At.AddMinutes(-1), CreatedAt = At },
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = standing.Id, Sequence = 1, Kind = TranscriptKinds.ToolCall, CreatedAt = At.AddMinutes(-7) });
        db.AgentTaskLandRequests.AddRange(
            new AgentTaskLandRequest { Id = Guid.NewGuid(), TaskId = openOnCard.Id, State = LandRequestState.Running, IsPending = true, RequestedAt = At, LastEvaluatedAt = At, LastProgressAt = At.AddMinutes(-3) },
            new AgentTaskLandRequest { Id = Guid.NewGuid(), TaskId = recentOnSibling.Id, State = LandRequestState.Completed, IsPending = false, RequestedAt = At, LastEvaluatedAt = At, LastProgressAt = At });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ExpectationSnapshotStore(db);

        (await store.FindBoardAsync(boardId, default)).ShouldBe(new ExpectationBoardRow(boardId, projectId, null));
        (await store.FindBoardAsync(Guid.NewGuid(), default)).ShouldBeNull();
        var bindings = await store.ListCardBindingsAsync(boardId, projectId, default);
        bindings.Select(b => b.Id).Order().ShouldBe(new[] { cardId, archivedCardId, siblingCardId }.Order());
        bindings.Single(b => b.Id == siblingCardId).ShouldBe(new ExpectationCardBindingRow(siblingCardId, siblingBoard.Id, projectId));
        var scoped = await store.ListScopedTasksAsync([cardId, siblingCardId], projectId, At.AddMinutes(-30), At, default);
        scoped.Select(t => t.Id).Order().ShouldBe(new[] { openOnCard.Id, recentOnSibling.Id, cardless.Id, occupant.Id }.Order());
        scoped.Single(t => t.Id == openOnCard.Id).HasReport.ShouldBeTrue();
        scoped.Single(t => t.Id == occupant.Id).ShouldBe(new ExpectationTaskRow(occupant.Id, null, projectId, null,
            AgentTaskStatus.Working, AgentTaskRole.Docs, null, null, occupant.CreatedAt, live.Id, null, false, true));
        (await store.ListScopedTasksAsync([], projectId, At.AddMinutes(-30), At, default)).Select(t => t.Id).Order()
            .ShouldBe(new[] { cardless.Id, occupant.Id }.Order());
        (await store.MapStandingAgentsAsync([standing.Id, live.Id, Guid.NewGuid()], default))
            .ShouldBe(new Dictionary<Guid, Guid?> { [standing.Id] = standing.StandingAgentId, [live.Id] = null }, ignoreOrder: true);
        (await store.ListStintEventsAsync([openOnCard.Id], At, default)).OrderBy(e => e.At).ShouldBe(
        [
            new ExpectationEventRow(dispatchedEvent.Id, openOnCard.Id, AgentTaskEventType.Dispatched, dispatchedEvent.At, "Dispatched"),
            new ExpectationEventRow(heldEvent.Id, openOnCard.Id, AgentTaskEventType.HeldAged, heldEvent.At, "HeldAged"),
        ]);
        (await store.FindWatchStateAsync("snap", default)).ShouldNotBeNull().ConfigDigest.ShouldBe("d");
        (await store.ListOpenEpisodesAsync("snap", "d", default)).ShouldBe(
            [new ExpectationOpenEpisodeRow(ExpectationEpisodeKind.UndeliveredNote, "open", At, "e")]);
        (await store.ListBacklogCardsAsync(boardId, default)).ShouldHaveSingleItem().Id.ShouldBe(cardId);
        (await store.ListLiveSessionCardIdsAsync([cardId, siblingCardId], default)).ShouldBe([cardId]);
        (await store.ListOpenTaskCardIdsAsync([cardId, siblingCardId, otherCardId], default)).Order()
            .ShouldBe(new[] { cardId, otherCardId }.Order());
        (await store.MapSessionStatusesAsync([live.Id, created.Id], default))
            .ShouldBe(new Dictionary<Guid, SessionStatus> { [live.Id] = SessionStatus.Stopping, [created.Id] = SessionStatus.Created }, ignoreOrder: true);
        (await store.MapLastTaskActivityAsync([openOnCard.Id, cardless.Id], At, default))
            .ShouldBe(new Dictionary<Guid, DateTime> { [openOnCard.Id] = heldEvent.At }, ignoreOrder: true);
        (await store.MapLastTranscriptActivityAsync([live.Id, standing.Id], default))
            .ShouldBe(new Dictionary<Guid, DateTime> { [live.Id] = At.AddMinutes(-6), [standing.Id] = At.AddMinutes(-7) }, ignoreOrder: true);
        var land = (await store.ListPendingLandsAsync(default)).ShouldHaveSingleItem();
        land.ShouldBe(new ExpectationLandRow(land.Id, openOnCard.Id, LandRequestState.Running, At.AddMinutes(-3)));
        (await store.ListCapOccupantsAsync(default)).Select(t => t.Id).ShouldBe([occupant.Id]);
        (await store.FindSessionStartedAtAsync(live.Id, default)).ShouldBe(At);
        (await store.FindSessionStartedAtAsync(Guid.NewGuid(), default)).ShouldBeNull();
        store.Progress.ShouldBeOfType<TaskProgressStore>();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    [Test]
    public async Task Note_pages_eligibility_receipts_and_pruning_read_as_the_snapshot_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var agentId = Guid.NewGuid();
        var parent = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        parent.StandingAgentId = agentId;
        var foreign = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        foreign.StandingAgentId = Guid.NewGuid();
        var stopped = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, At);
        stopped.LastSeenAt = At.AddDays(-40);
        var stoppedWithTranscript = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Failed, At);
        stoppedWithTranscript.LastSeenAt = At.AddDays(-40);
        db.AgentSessions.AddRange(parent, foreign, stopped, stoppedWithTranscript);
        var task = Phase9Rows.Task(At);
        db.AgentTasks.Add(task);
        AgentTaskLandNotification Note(Guid session, LandNotificationState state, int minutes, bool legacy = false,
            string? delivery = null)
        {
            var source = new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Created, Detail = "d", At = At,
            };
            db.AgentTaskEvents.Add(source);
            var note = new AgentTaskLandNotification
            {
                Id = Guid.NewGuid(), TaskId = task.Id, SourceEventId = source.Id, Body = "note " + minutes,
                Kind = LandNotificationKind.Outcome, State = state, CreatedAt = At.AddMinutes(minutes), NextAttemptAt = At,
                ParentSessionId = session, IsLegacy = legacy, CompletionDeliveryJson = delivery,
            };
            db.AgentTaskLandNotifications.Add(note);
            return note;
        }
        var first = Note(parent.Id, LandNotificationState.Queued, 1);
        var second = Note(parent.Id, LandNotificationState.AwaitingReceipt, 2, delivery: "{\"x\":1}");
        var confirmed = Note(parent.Id, LandNotificationState.Confirmed, 3);
        var legacy = Note(parent.Id, LandNotificationState.Queued, 4, legacy: true);
        var foreignNote = Note(foreign.Id, LandNotificationState.Queued, 5);
        SessionQueuedMessage Message(Guid session, QueuedMessageOrigin origin, int minutes, string? header = "header",
            string? key = null, QueuedMessageStatus status = QueuedMessageStatus.Pending) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = session, Sequence = minutes, Body = "body " + minutes, SourceTaskId = task.Id,
            Origin = origin, NoteHeader = header, ConversationKey = key, Status = status, CreatedAt = At.AddMinutes(minutes),
            DeliveryAttempts = 1, LastDeliveryBaselineSequence = 5, LastDeliveryStartedAt = At.AddDays(-35),
            LastDeliveryGeneration = At,
        };
        var delegation = Message(parent.Id, QueuedMessageOrigin.Delegation, 1, status: QueuedMessageStatus.Sent);
        var check = Message(parent.Id, QueuedMessageOrigin.Check, 2, header: null, key: "check:" + task.Id);
        var headerless = Message(parent.Id, QueuedMessageOrigin.Delegation, 3, header: null);
        var canceled = Message(parent.Id, QueuedMessageOrigin.Delegation, 4, status: QueuedMessageStatus.Canceled);
        var foreignMessage = Message(foreign.Id, QueuedMessageOrigin.Delegation, 5);
        var oldSent = Message(stopped.Id, QueuedMessageOrigin.Delegation, 6, status: QueuedMessageStatus.Sent);
        db.SessionQueuedMessages.AddRange(delegation, check, headerless, canceled, foreignMessage, oldSent);
        db.TranscriptEntries.AddRange(
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = parent.Id, Sequence = 7, Kind = TranscriptKinds.UserPrompt, Text = "late", CreatedAt = At },
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = parent.Id, Sequence = 6, Kind = TranscriptKinds.UserPrompt, Text = "early", CreatedAt = At },
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = parent.Id, Sequence = 8, Kind = TranscriptKinds.QueuedUserPrompt, Text = "queued", CreatedAt = At },
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = parent.Id, Sequence = 4, Kind = TranscriptKinds.UserPrompt, Text = "below floor", CreatedAt = At },
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = stoppedWithTranscript.Id, Sequence = 1, Kind = TranscriptKinds.TurnEnd, CreatedAt = At });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ExpectationSnapshotStore(db);

        var outbox = await store.ListOutboxNotesAsync(agentId, null, null, default);
        outbox.Select(n => n.Id).ShouldBe([first.Id, second.Id]);
        outbox[1].ShouldBe(new ExpectationNoteRow(second.Id, task.Id, LandNotificationKind.Outcome, LandNotificationState.AwaitingReceipt,
            second.CreatedAt, parent.Id, null, null, "note 2", false, false, "{\"x\":1}", second.ContentDigest));
        (await store.ListOutboxNotesAsync(agentId, first.CreatedAt, first.Id, default)).Select(n => n.Id).ShouldBe([second.Id]);
        (await store.ListOutboxNotesAsync(agentId, first.CreatedAt, null, default)).Count.ShouldBe(2);
        (await store.ListEligibleOutboxNoteIdsAsync([first.Id, confirmed.Id, legacy.Id, foreignNote.Id], agentId, default))
            .ShouldBe([first.Id]);
        var queueNotes = await store.ListQueueNotesAsync(agentId, null, null, default);
        queueNotes.Select(m => m.Id).ShouldBe([delegation.Id, check.Id]);
        queueNotes[0].ShouldBe(new ExpectationQueueNoteRow(delegation.Id, task.Id, null, parent.Id, QueuedMessageOrigin.Delegation,
            null, "header", "body 1", QueuedMessageStatus.Sent, null, delegation.CreatedAt, 1, 5, At.AddDays(-35)));
        (await store.ListQueueNotesAsync(agentId, delegation.CreatedAt, delegation.Id, default)).Select(m => m.Id).ShouldBe([check.Id]);
        (await store.ListEligibleQueueNoteIdsAsync([delegation.Id, headerless.Id, canceled.Id, foreignMessage.Id], agentId, default))
            .ShouldBe([delegation.Id]);
        (await store.MapQueueRowsAsync([delegation.Id], default))[delegation.Id].ShouldBe(new ExpectationQueueRow(delegation.Id,
            parent.Id, QueuedMessageStatus.Sent, 1, 5, At.AddDays(-35), At));
        (await store.ListPrunedSessionIdsAsync([stopped.Id, stoppedWithTranscript.Id, parent.Id], At.AddDays(-30), default))
            .ShouldBe([stopped.Id]);
        (await store.ListCompletionDeliveryJsonAsync([task.Id], default)).ShouldBe(["{\"x\":1}"]);

        var floor = new ExpectationReceiptQuery(parent.Id, false, LandNotificationKind.Outcome, 5, null, 0);
        (await store.ListReceiptPromptTextsInOrderAsync(floor, default)).ShouldBe(["early", "late", "queued"]);
        (await store.ListReceiptPromptTextsAsync(floor with { IsLegacy = true }, default)).ShouldNotBeNull().Order()
            .ShouldBe(["early", "late"]);
        (await store.ListReceiptPromptTextsAsync(floor with { BaselineSequence = null }, default)).ShouldBeNull();
        (await store.ListReceiptPromptTextsInOrderAsync(floor with { BaselineSequence = null }, default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
