using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9TaskSupervisionNoticeStoreTests
{
    [Test]
    public async Task Recovery_reads_keep_the_due_order_and_the_missing_notice_filter()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = DateTime.UnixEpoch.AddDays(10);
        var noticed = Phase9Rows.Task(now.AddHours(-2), status: AgentTaskStatus.Failed);
        var missing = Phase9Rows.Task(now.AddHours(-2), status: AgentTaskStatus.Failed);
        var noEvent = Phase9Rows.Task(now.AddHours(-2), status: AgentTaskStatus.Failed);
        var working = Phase9Rows.Task(now.AddHours(-2), status: AgentTaskStatus.Working);
        db.AgentTasks.AddRange(noticed, missing, noEvent, working);
        db.AgentTaskEvents.AddRange(
            Event(noticed.Id, now.AddMinutes(-9)), Event(missing.Id, now.AddMinutes(-8)),
            Event(missing.Id, now.AddMinutes(-3)), Event(working.Id, now.AddMinutes(-3)));
        var lateDelivery = Notice(noticed.Id, TaskSupervisionNoticePurpose.CeilingParent, now.AddMinutes(-30));
        lateDelivery.NextAttemptAt = now.AddMinutes(-1);
        var earlyDelivery = Notice(noticed.Id, TaskSupervisionNoticePurpose.CeilingParent, now.AddMinutes(-30));
        earlyDelivery.NextAttemptAt = now.AddMinutes(-5);
        var notYet = Notice(noticed.Id, TaskSupervisionNoticePurpose.CeilingParent, now.AddMinutes(-30));
        notYet.NextAttemptAt = now.AddMinutes(1);
        var watch = Notice(noticed.Id, TaskSupervisionNoticePurpose.FailureDelegate, now.AddMinutes(-4));
        watch.State = TaskSupervisionNoticeState.Told;
        watch.NextReportScanAt = null;
        var closed = Notice(noticed.Id, TaskSupervisionNoticePurpose.FailureDelegate, now.AddMinutes(-20));
        closed.State = TaskSupervisionNoticeState.Told;
        closed.ReportWatchClosedAt = now.AddMinutes(-2);
        var otherTask = Notice(working.Id, TaskSupervisionNoticePurpose.CeilingParent, now.AddMinutes(-30));
        otherTask.NextAttemptAt = now.AddMinutes(-6);
        db.TaskSupervisionNotices.AddRange(lateDelivery, earlyDelivery, notYet, watch, closed, otherTask);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new TaskSupervisionNoticeStore(db);
        (await store.ListDueAsync(noticed.Id, now, 24, default)).Select(n => n.Id)
            .ShouldBe([earlyDelivery.Id, watch.Id, lateDelivery.Id], "a watch orders by its scan clock, a delivery by its attempt clock");
        (await store.ListDueAsync(null, now, 2, default)).Select(n => n.Id).ShouldBe([otherTask.Id, earlyDelivery.Id]);
        db.ChangeTracker.Entries().ShouldBeEmpty("the due list is untracked");

        (await store.ListFailedWithoutNoticeAsync(null, 32, default)).Select(t => t.Id).ShouldBe([missing.Id]);
        (await store.ListFailedWithoutNoticeAsync(noticed.Id, 32, default)).ShouldBeEmpty();
        (await store.LatestFailedEventAsync(missing.Id, default)).At.ShouldBe(now.AddMinutes(-3));
        await Should.ThrowAsync<InvalidOperationException>(() => store.LatestFailedEventAsync(noEvent.Id, default));
    }

    [Test]
    public async Task Delivery_reads_track_the_loaded_notice_and_bound_the_receipt_scan()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = DateTime.UnixEpoch.AddDays(10);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now.AddHours(-1));
        db.AgentSessions.Add(session);
        var agentId = Guid.NewGuid();
        db.Agents.Add(new Agent { Id = agentId, Name = "notice" + Guid.NewGuid().ToString("N")[..6], Slug = "notice" + Guid.NewGuid().ToString("N")[..6] });
        var task = Phase9Rows.Task(now.AddMinutes(-30), session.Id, status: AgentTaskStatus.Failed);
        task.AgentId = agentId;
        var later = Phase9Rows.Task(now.AddMinutes(-20));
        later.AgentId = agentId;
        db.AgentTasks.AddRange(task, later);
        var notice = Notice(task.Id, TaskSupervisionNoticePurpose.FailureDelegate, now.AddMinutes(-10));
        db.TaskSupervisionNotices.Add(notice);
        var message = new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Body = "notice", SourceTaskSupervisionNoticeId = notice.Id,
            Origin = QueuedMessageOrigin.Delegation, Status = QueuedMessageStatus.Sent,
        };
        db.SessionQueuedMessages.Add(message);
        db.TranscriptEntries.AddRange(
            Entry(session.Id, 3, TranscriptKinds.UserPrompt, now.AddMinutes(-2)),
            Entry(session.Id, 5, TranscriptKinds.UserPrompt, now.AddMinutes(-9)),
            Entry(session.Id, 6, TranscriptKinds.AssistantText, now.AddMinutes(-1)),
            Entry(session.Id, 7, TranscriptKinds.UserPrompt, now.AddMinutes(-1)),
            Entry(session.Id, 9, TranscriptKinds.UserPrompt, now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new TaskSupervisionNoticeStore(db);
        var tracked = await store.LoadTrackedAsync(notice.Id, default);
        (await store.LoadTrackedAsync(notice.Id, default)).ShouldBeSameAs(tracked);
        store.TrackedNotices().ShouldBe([tracked]);
        (await store.FindNoticeMessageAsync(notice.Id, default)).ShouldNotBeNull().Id.ShouldBe(message.Id);
        (await store.ListPromptsAsync(session.Id, 3, now.AddMinutes(-5), 1, default)).Select(t => t.Sequence)
            .ShouldBe([7], "prompts above the floor created since the delivery started, in order, bounded");
        (await store.FindTaskAsync(task.Id, default)).ShouldNotBeNull();
        (await store.SessionExistsAsync(session.Id, default)).ShouldBeTrue();
        (await store.SessionExistsAsync(null, default)).ShouldBeFalse();
        (await store.SessionGenerationCurrentAsync(session.Id, session.StartedAt, default)).ShouldBeTrue();
        (await store.SessionGenerationCurrentAsync(session.Id, session.StartedAt.AddSeconds(1), default)).ShouldBeFalse();
        (await store.HasNewerTaskAsync(task.Id, task.CreatedAt, session.Id, agentId, default)).ShouldBeTrue("the agent's later task");
        (await store.HasNewerTaskAsync(task.Id, task.CreatedAt, session.Id, null, default)).ShouldBeFalse();
        db.ChangeTracker.Entries().Count().ShouldBe(1, "only the loaded notice is tracked");
    }

    private static AgentTaskEvent Event(Guid taskId, DateTime at) => new()
    {
        Id = Guid.NewGuid(), AgentTaskId = taskId, Type = AgentTaskEventType.Failed, At = at, Detail = "failed",
    };

    private static TaskSupervisionNotice Notice(Guid taskId, TaskSupervisionNoticePurpose purpose, DateTime created) => new()
    {
        Id = Guid.NewGuid(), TaskId = taskId, Attempt = 1, SourceEventId = Guid.NewGuid(), Purpose = purpose,
        Body = "notice", Digest = "d", CreatedAt = created, State = TaskSupervisionNoticeState.Pending,
        NextAttemptAt = created,
    };

    private static TranscriptEntry Entry(Guid sessionId, long sequence, string kind, DateTime created) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence, Kind = kind,
        Uuid = Guid.NewGuid().ToString("N"), CreatedAt = created,
    };
}
