using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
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

    /// <summary>
    /// CARD-2871: a notice over the typing limit is a pointer in the recipient's prompt. The pointer is its receipt
    /// only when it names this queue row and the text behind it is still this notice.
    /// </summary>
    [Test]
    [Arguments("local-file", true)]
    [Arguments("local-held", true)]
    [Arguments("remote-held", true)]
    [Arguments("remote-released", true)]
    [Arguments("remote-released-late", true)]
    [Arguments("other-row", false)]
    [Arguments("local-file-missing", false)]
    [Arguments("local-file-changed", false)]
    [Arguments("local-no-folder", false)]
    [Arguments("held-changed", false)]
    [Arguments("remote-held-changed", false)]
    [Arguments("remote-released-unconfirmed", false)]
    [Arguments("remote-released-other-digest", false)]
    [Arguments("remote-released-no-path", false)]
    [Arguments("canceled-without-text", false)]
    [Arguments("path-only", false)]
    [Arguments("cut-pointer", false)]
    public async Task A_pointer_prompt_is_a_receipt_only_with_the_notice_behind_it(string arm, bool told)
    {
        var root = Directory.CreateTempSubdirectory("c2871-");
        try
        {
            var store = new InMemoryTaskSupervisionNoticeStore();
            var (notice, row) = PointerWorld(store, root.FullName, remote: arm.StartsWith("remote", StringComparison.Ordinal));
            var file = TypedBodySpill.InboxAbsolutePath(root.FullName, row.Id.ToString("D"));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (arm is "local-file" or "path-only" or "cut-pointer" or "local-no-folder" or "other-row")
                await File.WriteAllTextAsync(file, notice.Body);
            var prompt = row.Body;
            switch (arm)
            {
                case "local-held" or "remote-held": row.RemoteSpillBody = notice.Body; break;
                case "held-changed" or "remote-held-changed": row.RemoteSpillBody = notice.Body + "x"; break;
                case "remote-released-late": row.DeliveryVerdict = DeliveryVerdict.LateConfirmed; break;
                case "remote-released-unconfirmed": row.DeliveryVerdict = DeliveryVerdict.NoTranscriptRecord; break;
                case "remote-released-other-digest": row.ContentDigest = "other"; break;
                case "remote-released-no-path": row.RemoteSpillRelativePath = null; break;
                case "local-file-changed": await File.WriteAllTextAsync(file, notice.Body + "x"); break;
                case "local-no-folder": store.Sessions.Single().Cwd = ""; break;
                case "canceled-without-text":
                    row.Status = QueuedMessageStatus.Canceled;
                    row.DeliveryVerdict = DeliveryVerdict.SpillBodyMissing;
                    prompt = "An unrelated prompt from the operator.";
                    break;
                case "path-only": prompt = "Did you read " + TypedBodySpill.InboxRelativePath(row.Id.ToString("D")) + "?"; break;
                case "cut-pointer": prompt = row.Body[..(row.Body.Length / 2)]; break;
                case "other-row":
                    prompt = row.Body = row.Body.Replace(row.Id.ToString("D"), Guid.NewGuid().ToString("D"), StringComparison.Ordinal);
                    row.RemoteSpillBody = notice.Body;
                    break;
            }
            store.Transcript.Add(Prompt(row, 7, prompt));

            await Service(store).RecoverAsync(null, CancellationToken.None);

            var after = store.Notices.Snapshot().ShouldHaveSingleItem();
            after.State.ShouldBe(told ? TaskSupervisionNoticeState.Told : TaskSupervisionNoticeState.Pending);
            after.ConfirmingPromptSequence.ShouldBe(told ? 7 : null);
            if (told) after.ReasonCode.ShouldBeNull();
            else if (arm is not ("path-only" or "cut-pointer")) after.ReasonCode.ShouldBe("queue_pointer_content_mismatch");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task An_unproven_pointer_keeps_its_reason_when_the_recipient_is_gone_and_is_told_once_its_text_is_back()
    {
        var root = Directory.CreateTempSubdirectory("c2871-");
        try
        {
            var store = new InMemoryTaskSupervisionNoticeStore();
            var (notice, row) = PointerWorld(store, root.FullName, remote: false);
            store.Sessions.Single().Status = SessionStatus.Stopped;
            store.Transcript.Add(Prompt(row, 7, row.Body));

            await Service(store).RecoverAsync(null, CancellationToken.None);

            var open = store.Notices.Snapshot().ShouldHaveSingleItem();
            open.State.ShouldBe(TaskSupervisionNoticeState.Pending);
            open.ReasonCode.ShouldBe("queue_pointer_content_mismatch");
            open.NextAttemptAt.ShouldBe(Now.AddMinutes(1), "an unproven notice yields the bounded batch");

            var file = TypedBodySpill.InboxAbsolutePath(root.FullName, row.Id.ToString("D"));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, notice.Body);
            await Service(store, Now.AddMinutes(2)).RecoverAsync(null, CancellationToken.None);

            var after = store.Notices.Snapshot().ShouldHaveSingleItem();
            after.State.ShouldBe(TaskSupervisionNoticeState.Told);
            after.ReasonCode.ShouldBeNull();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>A failure notice whose queue row was typed as a pointer and released by the queue.</summary>
    private static (TaskSupervisionNotice Notice, SessionQueuedMessage Row) PointerWorld(
        InMemoryTaskSupervisionNoticeStore store, string cwd, bool remote)
    {
        var session = Session();
        session.Status = SessionStatus.Running;
        session.EndedAt = null;
        session.Cwd = cwd;
        session.RunnerCwd = remote ? "/runner/only" : null;
        store.Sessions.Add(session);
        var task = FailedTask(session.Id);
        store.Tasks.Add(task);
        var notice = Watch(task, session);
        notice.State = TaskSupervisionNoticeState.Pending;
        notice.NextAttemptAt = Now.AddMinutes(-1);
        notice.ReportWatchClosedAt = Now.AddMinutes(-5);
        notice.Body = "The task failed. " + new string('n', 2_000);
        store.Notices.Insert(notice);
        var id = Guid.NewGuid();
        var row = new SessionQueuedMessage
        {
            Id = id, AgentSessionId = session.Id, Origin = QueuedMessageOrigin.Supervision,
            SourceTaskSupervisionNoticeId = notice.Id, ContentDigest = notice.Digest, Status = QueuedMessageStatus.Sent,
            Body = TypedBodySpill.Fit(new TypedBodySpill.Request(notice.Body, 1_024, null,
                TypedBodySpill.InboxRelativePath(id.ToString("D")),
                ApiFallback: TypedBodySpill.InboxRelativePath(id.ToString("D")))).ToType,
            RemoteSpillRelativePath = TypedBodySpill.InboxRelativePath(id.ToString("D")),
            DeliveryAttempts = 1, LastDeliveryStartedAt = Now.AddMinutes(-4), LastDeliveryGeneration = session.StartedAt,
            LastDeliveryBaselineSequence = 3, DeliveryVerdict = DeliveryVerdict.Delivered,
        };
        row.Body.ShouldContain(TypedBodySpill.PointerHeadline);
        store.Messages.Add(row);
        return (notice, row);
    }

    private static TranscriptEntry Prompt(SessionQueuedMessage row, long sequence, string text) => new()
    {
        AgentSessionId = row.AgentSessionId, Sequence = sequence, Kind = TranscriptKinds.UserPrompt, Text = text,
        Timestamp = Now.AddMinutes(-3), CreatedAt = Now.AddMinutes(-3),
    };

    private static TaskSupervisionNoticeService Service(InMemoryTaskSupervisionNoticeStore store, DateTime? now = null) =>
        new(store, store.UnitOfWork, store, queue: null!, new FakeTimeProvider(new DateTimeOffset(now ?? Now)));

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
