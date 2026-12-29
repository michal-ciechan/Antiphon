using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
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
    [Arguments("local-bom-and-crlf", true)]
    [Arguments("local-file-missing", true)]
    [Arguments("local-file-missing-late", true)]
    [Arguments("local-file-missing-unconfirmed", false)]
    [Arguments("local-file-missing-other-digest", false)]
    [Arguments("local-file-missing-no-path", false)]
    [Arguments("local-restarted-in-another-folder", true)]
    [Arguments("local-file-changed-same-length", false)]
    [Arguments("local-file-is-a-folder", false)]
    [Arguments("no-headline", false)]
    [Arguments("other-recipient", false)]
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
    [Arguments("before-baseline", false)]
    [Arguments("before-typing", false)]
    [Arguments("assistant-quotes-it", false)]
    [Arguments("person-quotes-it", false)]
    public async Task A_pointer_prompt_is_a_receipt_only_with_the_notice_behind_it(string arm, bool told)
    {
        var root = Directory.CreateTempSubdirectory("c2871-");
        try
        {
            var store = new InMemoryTaskSupervisionNoticeStore();
            var (notice, row) = PointerWorld(store, root.FullName, remote: arm.StartsWith("remote", StringComparison.Ordinal),
                arm == "local-bom-and-crlf" ? "\uFEFFThe task failed.\r\nline\rlone\n" + new string('n', 2_000) : null);
            var file = TypedBodySpill.InboxAbsolutePath(root.FullName, row.Id.ToString("D"));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (arm is not "local-file-is-a-folder" && !arm.StartsWith("local-file-missing", StringComparison.Ordinal)
                && !arm.StartsWith("remote", StringComparison.Ordinal))
                await File.WriteAllTextAsync(file, notice.Body);
            var prompt = Prompt(row, 7, row.Body);
            var noReceipt = false;
            switch (arm)
            {
                case "local-held" or "remote-held": row.RemoteSpillBody = notice.Body; break;
                case "held-changed" or "remote-held-changed": row.RemoteSpillBody = notice.Body + "x"; break;
                case "remote-released-late" or "local-file-missing-late": row.DeliveryVerdict = DeliveryVerdict.LateConfirmed; break;
                case "remote-released-unconfirmed" or "local-file-missing-unconfirmed": row.DeliveryVerdict = DeliveryVerdict.NoTranscriptRecord; break;
                case "remote-released-other-digest" or "local-file-missing-other-digest": row.ContentDigest = "other"; break;
                case "remote-released-no-path" or "local-file-missing-no-path": row.RemoteSpillRelativePath = null; break;
                case "local-file-changed": await File.WriteAllTextAsync(file, notice.Body + "x"); break;
                case "local-file-changed-same-length": await File.WriteAllTextAsync(file, notice.Body[..^1] + "x"); break;
                case "local-file-is-a-folder": Directory.CreateDirectory(file); break;
                case "local-restarted-in-another-folder":
                    store.Sessions.Single().StartedAt = Now.AddSeconds(-30);
                    store.Sessions.Single().Cwd = Path.Combine(root.FullName, "elsewhere");
                    break;
                case "no-headline":
                    prompt.Text = row.Body = "Read " + row.RemoteSpillRelativePath + " in full before you do anything else.";
                    row.RemoteSpillBody = notice.Body;
                    break;
                case "other-recipient":
                    // The notice's recipient quotes a row that was typed to someone else.
                    row.AgentSessionId = Guid.NewGuid();
                    row.RemoteSpillBody = notice.Body;
                    break;
                case "local-no-folder": store.Sessions.Single().Cwd = ""; break;
                case "canceled-without-text":
                    row.Status = QueuedMessageStatus.Canceled;
                    row.DeliveryVerdict = DeliveryVerdict.SpillBodyMissing;
                    prompt.Text = "An unrelated prompt from the operator.";
                    break;
                case "path-only": noReceipt = true; prompt.Text = "Did you read " + row.RemoteSpillRelativePath + "?"; break;
                case "cut-pointer": noReceipt = true; prompt.Text = row.Body[..(row.Body.Length / 2)]; break;
                case "before-baseline": noReceipt = true; prompt.Sequence = 3; break;
                case "before-typing": noReceipt = true; prompt.CreatedAt = Now.AddMinutes(-5); break;
                case "assistant-quotes-it": noReceipt = true; prompt.Kind = TranscriptKinds.AssistantText; break;
                case "person-quotes-it":
                    noReceipt = true;
                    prompt.Text = "Why did this not arrive?\n> " + row.Body.Replace("\n", "\n> ", StringComparison.Ordinal);
                    break;
                case "other-row":
                    prompt.Text = row.Body = row.Body.Replace(row.Id.ToString("D"), Guid.NewGuid().ToString("D"), StringComparison.Ordinal);
                    row.RemoteSpillBody = notice.Body;
                    break;
            }
            store.Transcript.Add(prompt);

            await Service(store).RecoverAsync(null, CancellationToken.None);

            var after = store.Notices.Snapshot().ShouldHaveSingleItem();
            after.State.ShouldBe(told ? TaskSupervisionNoticeState.Told : TaskSupervisionNoticeState.Pending);
            after.ConfirmingPromptSequence.ShouldBe(told ? 7 : null);
            if (told) after.ReasonCode.ShouldBeNull();
            else after.ReasonCode.ShouldBe(noReceipt ? null : "queue_pointer_content_mismatch");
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
            var file = TypedBodySpill.InboxAbsolutePath(root.FullName, row.Id.ToString("D"));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, "someone else's text");

            await Service(store).RecoverAsync(null, CancellationToken.None);

            var open = store.Notices.Snapshot().ShouldHaveSingleItem();
            open.State.ShouldBe(TaskSupervisionNoticeState.Pending);
            open.ReasonCode.ShouldBe("queue_pointer_content_mismatch");
            open.NextAttemptAt.ShouldBe(Now.AddMinutes(1), "an unproven notice yields the bounded batch");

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

    [Test]
    public async Task A_stale_mismatch_reason_goes_when_the_prompt_is_no_longer_there()
    {
        var store = new InMemoryTaskSupervisionNoticeStore();
        var (notice, _) = PointerWorld(store, "/no/such/folder", remote: true);
        notice.ReasonCode = "queue_pointer_content_mismatch";
        store.Notices.Update(notice);

        await Service(store).RecoverAsync(null, CancellationToken.None);

        var after = store.Notices.Snapshot().ShouldHaveSingleItem();
        after.State.ShouldBe(TaskSupervisionNoticeState.Pending);
        after.ReasonCode.ShouldBeNull("nothing was received, so nothing is unproven");
    }

    [Test]
    public async Task A_pointer_never_leads_through_another_sessions_folder()
    {
        var root = Directory.CreateTempSubdirectory("c2871-");
        try
        {
            var store = new InMemoryTaskSupervisionNoticeStore();
            var (notice, row) = PointerWorld(store, root.FullName, remote: false);
            var file = TypedBodySpill.InboxAbsolutePath(root.FullName, row.Id.ToString("D"));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, notice.Body);
            var session = store.Sessions.Single();
            (await OwnedSpillPointer.LeadsToAsync(row, notice.Body, notice.Digest, session, CancellationToken.None)).ShouldBeTrue();

            session.Id = Guid.NewGuid();

            (await OwnedSpillPointer.LeadsToAsync(row, notice.Body, notice.Digest, session, CancellationToken.None)).ShouldBeFalse();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task A_folder_that_does_not_answer_costs_one_wait_and_is_asked_again_once_it_answers()
    {
        var folder = Path.Combine(Path.GetTempPath(), "c2871-slow-" + Guid.NewGuid().ToString("N"));
        var first = Path.Combine(folder, "first.md");
        using var disk = new ManualResetEventSlim();
        var reads = 0;
        OwnedSpillPointer.FileContent Read()
        {
            Interlocked.Increment(ref reads);
            disk.Wait();
            return OwnedSpillPointer.FileContent.Same;
        }
        var wait = TimeSpan.FromMilliseconds(100);
        try
        {
            (await OwnedSpillPointer.ReadAsync(first, Read, wait, CancellationToken.None))
                .ShouldBe(OwnedSpillPointer.FileContent.Unknown);
            foreach (var file in new[] { first, Path.Combine(folder, "second.md") })
                // An unbounded wait here would never end: the disk still does not answer.
                (await OwnedSpillPointer.ReadAsync(file, Read, Timeout.InfiniteTimeSpan, CancellationToken.None))
                    .ShouldBe(OwnedSpillPointer.FileContent.Unknown);
        }
        finally
        {
            disk.Set();
        }

        await ShortPoll.UntilAsync(async () => await OwnedSpillPointer.ReadAsync(first, Read, Timeout.InfiniteTimeSpan,
            CancellationToken.None) == OwnedSpillPointer.FileContent.Same);
        reads.ShouldBe(1, "the answer that came late is used");
    }

    /// <summary>
    /// CARD-2871: a row the recipient's queue holds back is looked at and left alone. The queue is null here, so any
    /// call to it would leave queue_enqueue_failed.
    /// </summary>
    [Test]
    public async Task A_queued_notice_that_was_never_typed_is_not_enqueued_again()
    {
        var store = new InMemoryTaskSupervisionNoticeStore();
        var row = UntypedWorld(store, TaskSupervisionNoticePurpose.FailureDelegate);

        await Service(store).RecoverAsync(null, CancellationToken.None);

        var after = store.Notices.Snapshot().ShouldHaveSingleItem();
        after.State.ShouldBe(TaskSupervisionNoticeState.Pending);
        after.ReasonCode.ShouldBeNull();
        after.QueueMessageId.ShouldBe(row.Id);
        after.NextAttemptAt.ShouldBe(Now.AddMinutes(1));
    }

    [Test]
    [Arguments(TaskSupervisionNoticePurpose.LateFailedParent, TaskSupervisionNoticeState.Superseded)]
    [Arguments(TaskSupervisionNoticePurpose.CeilingParent, TaskSupervisionNoticeState.NotApplicable)]
    [Arguments(TaskSupervisionNoticePurpose.FailureDelegate, TaskSupervisionNoticeState.NotApplicable)]
    public async Task A_canceled_queue_row_ends_its_notice_with_a_reason(
        TaskSupervisionNoticePurpose purpose, TaskSupervisionNoticeState ended)
    {
        var store = new InMemoryTaskSupervisionNoticeStore();
        UntypedWorld(store, purpose).Status = QueuedMessageStatus.Canceled;

        await Service(store).RecoverAsync(null, CancellationToken.None);
        await Service(store, Now.AddHours(1)).RecoverAsync(null, CancellationToken.None);

        var after = store.Notices.Snapshot().Single(n => n.Purpose == purpose);
        after.State.ShouldBe(ended);
        after.ReasonCode.ShouldBe("queue_message_canceled");
        after.ToldAt.ShouldBeNull();
        after.NextAttemptAt.ShouldBe(DateTime.MaxValue, "it is never due again");
    }

    private static SessionQueuedMessage UntypedWorld(InMemoryTaskSupervisionNoticeStore store, TaskSupervisionNoticePurpose purpose)
    {
        var (notice, row) = PointerWorld(store, "/no/such/folder", remote: false);
        notice.Purpose = purpose;
        store.Notices.Update(notice);
        row.Body = notice.Body;
        row.Status = QueuedMessageStatus.Pending;
        row.RemoteSpillRelativePath = null;
        row.DeliveryVerdict = null;
        row.DeliveryAttempts = 0;
        row.LastDeliveryStartedAt = row.LastDeliveryGeneration = null;
        row.LastDeliveryBaselineSequence = null;
        return row;
    }

    /// <summary>A failure notice whose queue row was typed as a pointer and released by the queue.</summary>
    private static (TaskSupervisionNotice Notice, SessionQueuedMessage Row) PointerWorld(
        InMemoryTaskSupervisionNoticeStore store, string cwd, bool remote, string? body = null)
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
        notice.Body = body ?? "The task failed. " + new string('n', 2_000);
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
