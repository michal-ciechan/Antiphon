using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// The failure-delegate notice the failure transaction stages, over the in-memory
/// <see cref="ITaskSupervisionNoticeWriterStore"/> (CARD-1729 Phase 9). Delivery and report discovery stay on
/// PostgreSQL in <see cref="TaskSupervisionReceiptTests"/>.
/// </summary>
[Category("Unit")]
public sealed class TaskSupervisionNoticeWriterUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 9, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Live_failure_stages_one_pending_notice_at_the_fenced_generation_and_frontier()
    {
        var store = new InMemoryTaskSupervisionNoticeWriterStore();
        var session = new AgentSession { Id = Guid.NewGuid(), Status = SessionStatus.Running, StartedAt = Now.AddHours(-1) };
        store.Sessions.Add(session);
        store.Transcript.AddRange(Entry(session.Id, 4, Now.AddMinutes(-2)), Entry(session.Id, 9, null));
        var fence = Now.AddMinutes(-30);
        store.RuntimeActionFenceGeneration = fence;
        var (task, failed) = Failed(session.Id);

        await TaskSupervisionNoticeWriter.RecordFailureAsync(store, task, failed, Now, CancellationToken.None);
        await TaskSupervisionNoticeWriter.RecordFailureAsync(store, task, failed, Now, CancellationToken.None);

        var notice = store.Staged.ShouldHaveSingleItem("a staged notice for the same failure event is not duplicated");
        notice.State.ShouldBe(TaskSupervisionNoticeState.Pending);
        notice.SessionStartedAt.ShouldBe(fence, "the runtime-action fence names the accepted generation");
        notice.FailureFrontier.ShouldBe(9);
        notice.ReasonCode.ShouldBeNull();
        notice.Body.ShouldContain("Why Failed: boom");
    }

    [Test]
    public async Task Historical_failure_without_an_accepted_coordinate_is_not_applicable()
    {
        var store = new InMemoryTaskSupervisionNoticeWriterStore();
        var session = new AgentSession { Id = Guid.NewGuid(), Status = SessionStatus.Running, StartedAt = Now.AddHours(-1) };
        store.Sessions.Add(session);
        var (task, failed) = Failed(session.Id);
        store.Transcript.AddRange(Entry(session.Id, 3, failed.At), Entry(session.Id, 8, failed.At.AddSeconds(1)),
            Entry(session.Id, 12, null));

        await TaskSupervisionNoticeWriter.RecordFailureAsync(store, task, failed, Now, historical: true, reported: false, CancellationToken.None);

        var notice = store.Staged.ShouldHaveSingleItem();
        notice.State.ShouldBe(TaskSupervisionNoticeState.NotApplicable);
        notice.ReasonCode.ShouldBe("legacy_identity_unknown");
        notice.FailureFrontier.ShouldBe(3, "a historical frontier counts only rows stamped at or before the failure");
        notice.NextAttemptAt.ShouldBe(DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc));
    }

    [Test]
    public async Task A_stored_notice_for_the_same_event_suppresses_the_write()
    {
        var store = new InMemoryTaskSupervisionNoticeWriterStore();
        var (task, failed) = Failed(null);
        store.Notices.Add(new TaskSupervisionNotice
        {
            Id = Guid.NewGuid(), TaskId = task.Id, Attempt = task.Attempt, SourceEventId = failed.Id,
            Purpose = TaskSupervisionNoticePurpose.FailureDelegate,
        });

        await TaskSupervisionNoticeWriter.RecordFailureAsync(store, task, failed, Now, CancellationToken.None);

        store.Staged.ShouldBeEmpty();
    }

    private static (AgentTask Task, AgentTaskEvent Failed) Failed(Guid? sessionId)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Attempt = 2, AgentSessionId = sessionId, Status = AgentTaskStatus.Failed,
            DispatchedAt = Now.AddMinutes(-20), FailureReason = "boom",
        };
        var failed = new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = id, Type = AgentTaskEventType.Failed, At = Now.AddMinutes(-1), Detail = "detail",
        };
        return (task, failed);
    }

    private static TranscriptEntry Entry(Guid sessionId, long sequence, DateTime? timestamp) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence, Timestamp = timestamp,
        Kind = "assistant_text", Uuid = Guid.NewGuid().ToString("N"), CreatedAt = Now,
    };
}
