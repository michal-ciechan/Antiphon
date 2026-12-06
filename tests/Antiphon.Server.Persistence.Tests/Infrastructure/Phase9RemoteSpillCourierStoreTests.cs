using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9RemoteSpillCourierStoreTests
{
    [Test]
    public async Task Spill_reads_scope_the_row_to_its_session_and_read_cwd_prompts_and_frozen_notes()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = new DateTime(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        var other = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        db.AgentSessions.AddRange(session, other);
        var task = Phase9Rows.Task(at);
        var noteEvent = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.LandRefused, At = at };
        var note = new AgentTaskLandNotification
        {
            Id = Guid.NewGuid(), TaskId = task.Id, SourceEventId = noteEvent.Id, Body = "note", Kind = LandNotificationKind.Outcome,
            State = LandNotificationState.Queued, CreatedAt = at, NextAttemptAt = at, CompletionDeliveryJson = "{\"frozen\":1}",
        };
        db.AddRange(task, noteEvent, note);
        SessionQueuedMessage Message(AgentSession owner, long sequence, Guid? source = null) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = owner.Id, Sequence = sequence, Body = "b", Status = QueuedMessageStatus.Pending,
            CreatedAt = at, SourceLandNotificationId = source,
        };
        var head = Message(session, 1, note.Id);
        var member = Message(session, 2);
        var foreign = Message(other, 1);
        db.SessionQueuedMessages.AddRange(head, member, foreign);
        long seq = 0;
        void Entry(string kind, string? text) => db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = ++seq, Kind = kind, Text = text, CreatedAt = at,
        });
        Entry(TranscriptKinds.UserPrompt, "first prompt");
        Entry(TranscriptKinds.UserPrompt, null);
        Entry(TranscriptKinds.AssistantText, "not a prompt");
        Entry(TranscriptKinds.UserPrompt, "second prompt");
        await db.SaveChangesAsync();
        await db.AgentSessions.Where(s => s.Id == session.Id).ExecuteUpdateAsync(u => u
            .SetProperty(s => s.RunnerId, "server2").SetProperty(s => s.RunnerStoreId, (Guid?)Guid.NewGuid()).SetProperty(s => s.RunnerCwd, "/srv/work"));
        db.ChangeTracker.Clear();

        var store = new RemoteSpillCourierStore(db);
        (await store.ReadRunnerCwdAsync(session.Id, default)).ShouldBe("/srv/work");
        (await store.ReadRunnerCwdAsync(other.Id, default)).ShouldBeNull();
        (await store.ListUserPromptTextsAsync(session.Id, default)).Order().ShouldBe(["first prompt", "second prompt"]);
        (await store.ReadCompletionDeliveryJsonAsync(note.Id, default)).ShouldBe("{\"frozen\":1}");
        (await store.ReadCompletionDeliveryJsonAsync(null, default)).ShouldBeNull();
        (await store.ListMemberSourcesAsync([head.Id, member.Id, Guid.NewGuid()], default)).OrderBy(m => m.Id)
            .ShouldBe(new[] { new SpillMemberSource(head.Id, note.Id), new SpillMemberSource(member.Id, null) }.OrderBy(m => m.Id));
        (await store.ListCompletionDeliveriesAsync([note.Id, Guid.NewGuid()], default))
            .ShouldBe([new SpillNoteDelivery(note.Id, "{\"frozen\":1}")]);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        (await store.FindQueuedMessageAsync(foreign.Id, session.Id, default)).ShouldBeNull("the row belongs to another session");
        var tracked = await store.FindQueuedMessageAsync(head.Id, session.Id, default);
        db.Entry(tracked!).State.ShouldBe(EntityState.Unchanged);
        var rows = await store.ListQueuedMessagesAsync([member.Id, foreign.Id], default);
        rows.Count.ShouldBe(2);
        rows.ShouldAllBe(r => db.Entry(r).State == EntityState.Unchanged);
    }
}
