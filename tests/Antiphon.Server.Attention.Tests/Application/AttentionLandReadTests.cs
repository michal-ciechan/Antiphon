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
using static Antiphon.Tests.Application.AttentionServiceFixture;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class AttentionLandReadTests
{
    private static readonly DateTime Now = new(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Mixed_notes_keep_the_original_entries_with_a_fixed_query_budget()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var counter = new FullCommandCounter();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, counter));
        var busy = Caller(TranscriptKinds.UserPrompt);
        var idle = Caller(TranscriptKinds.UserPrompt, TranscriptKinds.TurnEnd);
        var restarted = Caller(TranscriptKinds.UserPrompt, TranscriptKinds.SessionRestartBoundary);
        var busyNote = Note(db, busy, 1);
        var idleNote = Note(db, idle, 2, kind: LandNotificationKind.DispatchBase);
        var restartedNote = Note(db, restarted, 3, kind: LandNotificationKind.ProviderInputWait);
        var parked = Note(db, idle, 4, attempts: 3, minutes: 1);
        var typed = Note(db, busy, 5, attempts: 1, sent: true);
        Note(db, idle, 6, minutes: 1); // Below warning age and still deliverable.
        Note(db, busy, 7).ConfirmedAt = Now;
        await db.SaveChangesAsync();
        var original = await OriginalEntriesAsync(db);
        counter.Reset();

        var items = await BuildService(new FakeRunnerClient(), db: db).BuildLandItemsAsync(Now, default);

        // Characterized on the per-note implementation. Check membership and each caller's
        // own verdict before checking the SQL budget, including two rows for the same caller.
        items.Count.ShouldBe(5);
        items.Select(i => i.LandNotificationId).Order().ShouldBe(original.Keys.Cast<Guid?>().Order());
        Check(busyNote, AttentionKind.LandOutcomeUnconfirmed, "Task completion", "queued; caller busy");
        Check(idleNote, AttentionKind.DispatchWarningUnconfirmed, "Dispatch warning", "queued; caller idle");
        Check(restartedNote, AttentionKind.CallerNoteUndelivered, "Provider input decision", "queued; caller idle");
        Check(parked, AttentionKind.LandOutcomeUnconfirmed, "Task completion", "attempted; receipt unconfirmed", true);
        Check(typed, AttentionKind.LandOutcomeUnconfirmed, "Task completion", "attempted; receipt unconfirmed");
        counter.Total.ShouldBe(5, counter.Roster()); // requests, intents, joined notes, busy, history

        void Check(AgentTaskLandNotification note, AttentionKind kind, string label, string state, bool isParked = false)
        {
            var item = items.Single(i => i.LandNotificationId == note.Id);
            var old = original[note.Id];
            (item.Kind, item.TaskId, item.SessionId, item.MessageId, item.Title, item.SinceUtc)
                .ShouldBe((kind, (Guid?)old.TaskId, old.SessionId, (Guid?)old.MessageId, old.Title, (DateTime?)note.CreatedAt));
            old.State.ShouldBe(state);
            item.Headline.ShouldBe($"{label} notification: AwaitingReceipt; {state}");
            item.Severity.ShouldBe(isParked ? AlertSeverity.Error : AlertSeverity.Warning);
            item.Evidence.ShouldEndWith($"parked={isParked}; {note.Body}");
            item.Actions.ShouldBe([AttentionAction.OpenDrawer]);
        }

        Guid Caller(params string[] kinds)
        {
            var id = Guid.NewGuid();
            db.AgentSessions.Add(new AgentSession { Id = id, CreatedAt = Now.AddHours(-1), Status = SessionStatus.Running });
            for (var i = 0; i < kinds.Length; i++)
                db.TranscriptEntries.Add(new TranscriptEntry
                {
                    Id = Guid.NewGuid(), AgentSessionId = id, Sequence = i + 1, Kind = kinds[i], CreatedAt = Now,
                });
            return id;
        }
    }

    // The original three lookups per eligible note, limited to this fixture's queued notes.
    // Keep these outside the measured window. In particular a restart ends the caller's turn.
    private sealed record OriginalEntry(Guid TaskId, string Title, Guid MessageId, Guid? SessionId, string State);

    private static async Task<Dictionary<Guid, OriginalEntry>> OriginalEntriesAsync(AppDbContext db)
    {
        var store = new AttentionStore(db);
        var entries = new Dictionary<Guid, OriginalEntry>();
        foreach (var note in await db.AgentTaskLandNotifications.AsNoTracking()
            .Where(n => n.ConfirmedAt == null).ToListAsync())
        {
            var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == note.QueueMessageId);
            if (Now - note.CreatedAt < TimeSpan.FromMinutes(5) && row.DeliveryAttempts < 3) continue;
            var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == note.TaskId);
            var busy = (await store.IsWorkingBatchAsync([row.AgentSessionId], nameof(OriginalEntriesAsync), default))[row.AgentSessionId];
            var state = row.DeliveryAttempts == 0 ? (busy ? "queued; caller busy" : "queued; caller idle")
                : "attempted; receipt unconfirmed";
            entries.Add(note.Id, new OriginalEntry(task.Id, task.Title, row.Id, note.ParentSessionId, state));
        }
        return entries;
    }

    [Test]
    public async Task Evidence_limits_the_body_but_keeps_the_routing_and_the_original_note()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var id = Guid.NewGuid();
        db.AgentSessions.Add(new AgentSession { Id = id, CreatedAt = Now });
        var head = new string('x', 400);
        var completion = Note(db, id, 1);
        var warning = Note(db, id, 2, kind: LandNotificationKind.DispatchBase);
        var fullBody = head + new string('y', 600);
        completion.Body = warning.Body = fullBody;
        await db.SaveChangesAsync();

        var items = await BuildService(new FakeRunnerClient(), db: db).BuildLandItemsAsync(Now, default);

        foreach (var note in new[] { completion, warning })
        {
            var item = items.Single(i => i.LandNotificationId == note.Id);
            item.Evidence.ShouldContain($"notification={note.Id:N}");
            item.Evidence.ShouldEndWith($"parked=False; {head}…");
            (await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id)).Body.ShouldBe(fullBody);
        }
    }

    [Test]
    public async Task Refused_land_keeps_a_full_detail_excerpt_after_all_four_shas()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = AddTask(db, "refused land");
        var at = Now.AddMinutes(-10);
        var request = db.AgentTaskLandRequests.Add(new AgentTaskLandRequest
        {
            Id = Guid.NewGuid(), TaskId = task.Id, ReplyTo = AgentTaskReplyTo.Session,
            ParentSessionId = Guid.NewGuid(), RequestedAt = at, LastEvaluatedAt = at, LastProgressAt = at,
            State = LandRequestState.Completed, IsPending = false,
            ExpectedSourceSha = new string('a', 64), LocalBeforeSha = new string('b', 64),
            RemoteSourceSha = new string('c', 64), CandidateSourceSha = new string('d', 64),
        }).Entity;
        var refusal = Event(db, task.Id, AgentTaskEventType.LandRefused, at);
        refusal.LandRequestId = request.Id;
        refusal.Detail = "Refused: the reviewed SHA differs from the pushed branch tip. Review the current tip before retrying."
            + string.Concat(Enumerable.Repeat("\r\nAdditional diagnostic.", 20));
        var note = LandNotificationPayload.Create(request, refusal, LandNotificationKind.Outcome);
        db.AgentTaskLandNotifications.Add(note);
        await db.SaveChangesAsync();

        var items = await BuildService(new FakeRunnerClient(), db: db).BuildLandItemsAsync(Now, default);

        var item = items.Single(i => i.LandNotificationId == note.Id);
        item.Evidence.ShouldEndWith(refusal.Detail.ReplaceLineEndings("\n")[..400] + "…");
    }

    [Test]
    public async Task Mixed_historical_groups_need_one_read_including_folded_evidence()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var counter = new FullCommandCounter();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, counter));
        for (int i = 0; i < 3; i++)
        {
            var task = AddTask(db, $"group-{i}");
            Event(db, task.Id, AgentTaskEventType.Landed, Now.AddMinutes(-10));
            Event(db, task.Id, AgentTaskEventType.LandRefused, Now.AddMinutes(-5));
        }
        await db.SaveChangesAsync();
        counter.Reset();

        var items = await BuildService(new FakeRunnerClient(), db: db).BuildLandItemsAsync(Now, default);

        items.Count.ShouldBe(3);
        foreach (var item in items)
        {
            item.Kind.ShouldBe(AttentionKind.LandLegacyUnverified);
            item.SinceUtc.ShouldBe(Now.AddMinutes(-5));
            item.Evidence.ShouldEndWith("receipts=2.\nLanded");
        }
        counter.Total.ShouldBe(4, counter.Roster()); // requests, intents, empty notes, history
    }

    private static AgentTaskLandNotification Note(AppDbContext db, Guid caller, int sequence, int attempts = 0,
        bool sent = false, int minutes = 10, LandNotificationKind kind = LandNotificationKind.TaskCompletion)
    {
        var task = AddTask(db, $"task-note-{sequence}");
        if (kind == LandNotificationKind.DispatchBase) task.Status = AgentTaskStatus.Working;
        var at = Now.AddMinutes(-minutes);
        var source = Event(db, task.Id, AgentTaskEventType.Completed, at);
        var messageId = Guid.NewGuid();
        var note = db.AgentTaskLandNotifications.Add(new AgentTaskLandNotification
        {
            Id = Guid.NewGuid(), TaskId = task.Id, SourceEventId = source.Id, Kind = kind,
            ParentSessionId = caller, ReplyTo = AgentTaskReplyTo.Session, CreatedAt = at, NextAttemptAt = at,
            Body = $"note-{sequence}", QueueMessageId = messageId, State = LandNotificationState.AwaitingReceipt,
        }).Entity;
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = messageId, SourceLandNotificationId = note.Id, AgentSessionId = caller,
            Sequence = sequence, Body = note.Body, CreatedAt = at, DeliveryAttempts = attempts,
            Status = sent ? QueuedMessageStatus.Sent : QueuedMessageStatus.Pending,
        });
        return note;
    }

    private static AgentTask AddTask(AppDbContext db, string title)
    {
        var id = Guid.NewGuid();
        return db.AgentTasks.Add(new AgentTask
        {
            Id = id, RootTaskId = id, Title = title, CreatedAt = Now.AddHours(-1),
            Status = AgentTaskStatus.Succeeded, ReplyTo = AgentTaskReplyTo.Session,
        }).Entity;
    }

    private static AgentTaskEvent Event(AppDbContext db, Guid task, AgentTaskEventType type, DateTime at) =>
        db.AgentTaskEvents.Add(new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task, At = at, Type = type, Detail = type.ToString(),
        }).Entity;
}
