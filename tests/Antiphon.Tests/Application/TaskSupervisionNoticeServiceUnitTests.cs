using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Supervision recovery decisions that reach no recipient queue, over the in-memory
/// <see cref="ITaskSupervisionNoticeStore"/> (CARD-1729 Phase 9). Delivery, receipts and late report forwarding stay on
/// PostgreSQL in <see cref="TaskSupervisionReceiptTests"/>.
/// </summary>
[Category("Unit")]
public sealed class TaskSupervisionNoticeServiceUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 9, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Recovery_writes_a_missing_historical_failure_notice_once()
    {
        var store = new InMemoryTaskSupervisionNoticeStore();
        var task = FailedTask(sessionId: null);
        store.Tasks.Add(task);
        store.Events.Add(FailedEvent(task.Id, Now.AddMinutes(-5)));
        store.Events.Add(FailedEvent(task.Id, Now.AddMinutes(-2)));

        await Service(store).RecoverAsync(null, CancellationToken.None);
        await Service(store).RecoverAsync(null, CancellationToken.None);

        var notice = store.Notices.Snapshot().ShouldHaveSingleItem();
        notice.TaskId.ShouldBe(task.Id);
        notice.SourceEventId.ShouldBe(store.Events[1].Id, "the newest Failed event is the source");
        notice.State.ShouldBe(TaskSupervisionNoticeState.NotApplicable);
        notice.ReportWatchCloseReason.ShouldBe("legacy_identity_unknown");
        store.Discovered.ShouldBeEmpty("a closed watch is never scanned");
    }

    [Test]
    public async Task A_due_watch_whose_task_moved_on_is_superseded_without_discovery()
    {
        var store = new InMemoryTaskSupervisionNoticeStore();
        var session = Session();
        store.Sessions.Add(session);
        var task = FailedTask(session.Id);
        store.Tasks.Add(task);
        store.Notices.Insert(Watch(task, session));
        task.Attempt++;

        await Service(store).RecoverAsync(task.Id, CancellationToken.None);

        var notice = store.Notices.Snapshot().ShouldHaveSingleItem();
        notice.State.ShouldBe(TaskSupervisionNoticeState.Superseded);
        notice.ReportWatchCloseReason.ShouldBe("report_attribution_superseded");
        notice.ReportWatchClosedAt.ShouldBe(Now);
        store.Discovered.ShouldBeEmpty();
    }

    [Test]
    public async Task A_current_watch_runs_discovery_and_backs_off_its_next_scan()
    {
        var store = new InMemoryTaskSupervisionNoticeStore();
        var session = Session();
        store.Sessions.Add(session);
        var task = FailedTask(session.Id);
        store.Tasks.Add(task);
        var watch = Watch(task, session);
        watch.ReportScanAttempts = 2;
        store.Notices.Insert(watch);
        var newer = FailedTask(Guid.NewGuid());
        newer.CreatedAt = task.CreatedAt.AddMinutes(-1);
        store.Tasks.Add(newer);

        await Service(store).RecoverAsync(task.Id, CancellationToken.None);

        store.Discovered.ShouldBe([watch.Id]);
        var notice = store.Notices.Snapshot().ShouldHaveSingleItem();
        notice.ReportScanAttempts.ShouldBe(3);
        notice.NextReportScanAt.ShouldBe(Now.AddMinutes(4));
        notice.ReportWatchClosedAt.ShouldBeNull();
    }

    private static TaskSupervisionNoticeService Service(InMemoryTaskSupervisionNoticeStore store) =>
        new(store, store.UnitOfWork, store, queue: null!, new FakeTimeProvider(new DateTimeOffset(Now)));

    private static AgentSession Session() => new()
    {
        Id = Guid.NewGuid(), Status = SessionStatus.Stopped, StartedAt = Now.AddHours(-1), EndedAt = Now.AddMinutes(-1),
    };

    private static AgentTask FailedTask(Guid? sessionId)
    {
        var id = Guid.NewGuid();
        return new AgentTask
        {
            Id = id, RootTaskId = id, Attempt = 1, AgentSessionId = sessionId, Status = AgentTaskStatus.Failed,
            CreatedAt = Now.AddMinutes(-30), DispatchedAt = Now.AddMinutes(-29), FailureReason = "boom",
        };
    }

    private static AgentTaskEvent FailedEvent(Guid taskId, DateTime at) => new()
    {
        Id = Guid.NewGuid(), AgentTaskId = taskId, Type = AgentTaskEventType.Failed, At = at, Detail = "failed",
    };

    private static TaskSupervisionNotice Watch(AgentTask task, AgentSession session) => new()
    {
        Id = Guid.NewGuid(), TaskId = task.Id, Attempt = task.Attempt, SourceEventId = Guid.NewGuid(),
        Purpose = TaskSupervisionNoticePurpose.FailureDelegate, SessionId = session.Id,
        SessionStartedAt = session.StartedAt, DispatchedAt = task.DispatchedAt, RecipientSessionId = session.Id,
        RecipientStartedAt = session.StartedAt, Body = "notice", Digest = "d", CreatedAt = Now.AddMinutes(-10),
        State = TaskSupervisionNoticeState.NotApplicable, NextAttemptAt = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc),
        NextReportScanAt = Now.AddMinutes(-1),
    };
}
