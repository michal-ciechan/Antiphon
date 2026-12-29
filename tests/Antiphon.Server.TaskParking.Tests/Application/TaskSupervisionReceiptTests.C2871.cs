using System.Text;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public sealed partial class TaskSupervisionReceiptTests
{
    // The harness has no delivery profile, so the queue types at most the inbox conhost's 1,024 bytes.
    private const int TypingLimit = 1_024;

    /// <summary>
    /// CARD-2871: over the typing limit the recipient's prompt holds a pointer to the inbox file, not the notice.
    /// That prompt is the receipt all the same, and one byte decides which of the two is typed.
    /// </summary>
    [Test]
    [Arguments("local", TypingLimit)]
    [Arguments("local", TypingLimit + 1)]
    [Arguments("remote", TypingLimit)]
    [Arguments("remote", TypingLimit + 1)]
    public async Task C2871_Notice_on_either_side_of_the_typing_limit_is_told_once(string placement, int bytes)
    {
        await using var h = await TaskCeilingHarness.CreateAsync();
        await using var parent = await OpenPlacedAsync(h, placement);
        var notice = await SizedHoldNoticeAsync(h, bytes);
        await parent.MarkIdleAsync();

        await RecoverAsync(parent, h.Clock);

        var typed = parent.Adapter.SubmittedBodies.ShouldHaveSingleItem();
        if (bytes > TypingLimit) typed.ShouldContain(TypedBodySpill.PointerHeadline);
        else typed.ShouldBe(notice.Body);
        await AssertToldOnceAsync(h, parent, notice.Id);
    }

    /// <summary>CARD-2871: the ordinary case. A late report is usually longer than the limit.</summary>
    [Test]
    [Arguments("local")]
    [Arguments("remote")]
    public async Task C2871_Long_late_report_is_told_to_its_caller(string placement)
    {
        await using var h = await TaskCeilingHarness.CreateAsync(role: AgentTaskRole.Deploy,
            kind: TranscriptKinds.Thinking, lastAgeMinutes: 21);
        await using var parent = await OpenPlacedAsync(h, placement);
        await h.SweepAsync();
        await parent.MarkIdleAsync();
        await parent.Queue.OnTurnEndAsync(parent.SessionId, CancellationToken.None);
        var before = parent.Adapter.SubmittedBodies.Count;
        await h.AppendAsync(TranscriptKinds.AssistantText, "Completed the authorized work. " + new string('r', 1_500)
            + "\n--- next stage ---\nnext: review\nhandoff: inspect\nartifact: none\n"
            + DelegationReportFormatter.ReportToken(h.TaskId, "done"), "finish");
        await h.AppendAsync(TranscriptKinds.TurnEnd, apiCallId: "finish", stopReason: "end_turn");
        await h.Replies.OnTurnEndAsync(h.SessionId, CancellationToken.None);
        await parent.MarkIdleAsync();

        await RecoverAsync(parent, h.Clock);

        var typed = parent.Adapter.SubmittedBodies.Skip(before).ShouldHaveSingleItem();
        typed.ShouldContain(TypedBodySpill.PointerHeadline);
        await using var db = h.Context();
        var notice = await db.TaskSupervisionNotices.AsNoTracking()
            .SingleAsync(n => n.TaskId == h.TaskId && n.Purpose == TaskSupervisionNoticePurpose.LateFailedParent);
        await AssertToldOnceAsync(h, parent, notice.Id);
        (await new AttentionStore(db).ListOpenSupervisionNoticesAsync(CancellationToken.None))
            .ShouldBeEmpty("a told late report no longer waits for the caller");
    }

    /// <summary>
    /// CARD-2871: a notice the previous server delivered as a pointer and left Pending. The first pass settles it from
    /// the rows it already has. The recipient gets nothing a second time.
    /// </summary>
    [Test]
    [Arguments("local")]
    [Arguments("local-file-deleted")]
    [Arguments("remote")]
    public async Task C2871_Notice_left_pending_by_the_previous_server_is_told_without_typing_again(string placement)
    {
        await using var h = await TaskCeilingHarness.CreateAsync();
        await using var parent = await OpenPlacedAsync(h, placement);
        var notice = await DeliveredAndLeftPendingAsync(h, parent);
        if (placement == "local-file-deleted")
        {
            // The recipient tidied its folder after reading. The queue saw the whole prompt before that.
            await using var db = h.Context();
            var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.SourceTaskSupervisionNoticeId == notice.Id);
            var path = TypedBodySpill.InboxAbsolutePath(parent.TempRoot, row.Id.ToString("D"));
            File.Exists(path).ShouldBeTrue();
            File.Delete(path);
        }

        await RecoverAsync(parent, h.Clock);

        await AssertToldOnceAsync(h, parent, notice.Id);
    }

    /// <summary>
    /// CARD-2871: the inbox file holds another text, so nothing shows that the recipient could read the notice. It is
    /// neither Told nor typed again, and the attention feed shows it.
    /// </summary>
    [Test]
    public async Task C2871_Pointer_to_another_text_stays_open_and_visible()
    {
        await using var h = await TaskCeilingHarness.CreateAsync();
        await using var parent = await OpenPlacedAsync(h, "local");
        var notice = await DeliveredAndLeftPendingAsync(h, parent);
        await using (var db = h.Context())
        {
            var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.SourceTaskSupervisionNoticeId == notice.Id);
            var path = TypedBodySpill.InboxAbsolutePath(parent.TempRoot, row.Id.ToString("D"));
            (await File.ReadAllTextAsync(path)).ShouldBe(notice.Body);
            await File.AppendAllTextAsync(path, "x");
        }

        for (var pass = 0; pass < 3; pass++)
        {
            await RecoverAsync(parent, h.Clock);
            h.Clock.Advance(TimeSpan.FromMinutes(2));
        }

        parent.Adapter.SubmittedBodies.ShouldHaveSingleItem("an unproven receipt never types the notice again");
        await using var verify = h.Context();
        var open = await verify.TaskSupervisionNotices.AsNoTracking().SingleAsync(n => n.Id == notice.Id);
        open.State.ShouldBe(TaskSupervisionNoticeState.Pending);
        open.ReasonCode.ShouldBe("queue_pointer_content_mismatch");
        open.ConfirmingPromptSequence.ShouldBeNull();
        (await new AttentionStore(verify).ListOpenSupervisionNoticesAsync(CancellationToken.None))
            .ShouldHaveSingleItem("it must not stay open where nobody sees it").Id.ShouldBe(notice.Id);
    }

    /// <summary>
    /// CARD-2871: somebody canceled the queue row before it was typed. The notice ends with that reason. No later pass
    /// or turn end queues or types it again.
    /// </summary>
    [Test]
    public async Task C2871_Notice_whose_queue_row_was_canceled_ends_and_is_never_sent()
    {
        await using var h = await TaskCeilingHarness.CreateAsync();
        await using var parent = await OpenPlacedAsync(h, "local");
        var notice = await SizedHoldNoticeAsync(h, TypingLimit + 500);
        await parent.MarkWorkingAsync();
        await RecoverAsync(parent, h.Clock);
        Guid queued;
        await using (var db = h.Context())
        {
            var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.SourceTaskSupervisionNoticeId == notice.Id);
            row.Status.ShouldBe(QueuedMessageStatus.Pending);
            row.DeliveryAttempts.ShouldBe(0);
            queued = row.Id;
        }

        await parent.Queue.CancelAsync(parent.SessionId, queued, CancellationToken.None);
        await parent.MarkIdleAsync();
        for (var pass = 0; pass < 3; pass++)
        {
            h.Clock.Advance(TimeSpan.FromMinutes(20));
            await RecoverAsync(parent, h.Clock);
            await parent.Queue.OnTurnEndAsync(parent.SessionId, CancellationToken.None);
        }

        parent.Adapter.SubmittedBodies.ShouldBeEmpty();
        await using var verify = h.Context();
        var ended = await verify.TaskSupervisionNotices.AsNoTracking().SingleAsync(n => n.TaskId == h.TaskId);
        ended.State.ShouldBe(TaskSupervisionNoticeState.NotApplicable);
        ended.ReasonCode.ShouldBe("queue_message_canceled");
        (await verify.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.SourceTaskSupervisionNoticeId != null))
            .Status.ShouldBe(QueuedMessageStatus.Canceled, "no second row was made for it");
    }

    private static async Task<BridgeQueueHarness> OpenPlacedAsync(TaskCeilingHarness h, string placement)
    {
        var bridge = await OpenAsync(h, h.ParentId, services: s => s.AddSingleton<RemoteSpillCourier>());
        await using var db = h.Context();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == h.ParentId);
        session.Cwd = bridge.TempRoot;
        if (placement == "remote")
        {
            // The server cannot see the runner's folder, so the file is never there to read.
            session.RunnerId = "c2871-runner";
            session.RunnerStoreId = Guid.NewGuid();
            session.RunnerCwd = "/runner/only/c2871";
        }
        await db.SaveChangesAsync();
        return bridge;
    }

    /// <summary>A real hold notice whose text is padded to exactly <paramref name="bytes"/>.</summary>
    private static async Task<TaskSupervisionNotice> SizedHoldNoticeAsync(TaskCeilingHarness h, int bytes)
    {
        await h.SweepAsync();
        await using var db = h.Context();
        var notice = await db.TaskSupervisionNotices.AsNoTracking().SingleAsync(n => n.TaskId == h.TaskId);
        notice.Purpose.ShouldBe(TaskSupervisionNoticePurpose.CeilingParent);
        notice.Body += "\n" + new string('p', bytes - Encoding.UTF8.GetByteCount(notice.Body) - 1);
        Encoding.UTF8.GetByteCount(notice.Body).ShouldBe(bytes);
        notice.Digest = DelegationNoteDigest.Compute(notice.Body);
        // The producer writes both once and EF refuses to change them; only the size is staged here.
        await db.TaskSupervisionNotices.Where(n => n.Id == notice.Id).ExecuteUpdateAsync(u => u
            .SetProperty(n => n.Body, notice.Body).SetProperty(n => n.Digest, notice.Digest));
        return notice;
    }

    private static async Task<TaskSupervisionNotice> DeliveredAndLeftPendingAsync(TaskCeilingHarness h, BridgeQueueHarness parent)
    {
        var notice = await SizedHoldNoticeAsync(h, TypingLimit + 500);
        await parent.MarkIdleAsync();
        await RecoverAsync(parent, h.Clock);
        parent.Adapter.SubmittedBodies.ShouldHaveSingleItem().ShouldContain(TypedBodySpill.PointerHeadline);
        await using var db = h.Context();
        var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.SourceTaskSupervisionNoticeId == notice.Id);
        row.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        row.RemoteSpillBody.ShouldBeNull("the queue drops the text with the complete prompt");
        var left = await db.TaskSupervisionNotices.SingleAsync(n => n.Id == notice.Id);
        left.State = TaskSupervisionNoticeState.Pending;
        left.ToldAt = null;
        left.ConfirmingPromptSequence = null;
        left.NextAttemptAt = h.Clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync();
        return left;
    }

    private static async Task AssertToldOnceAsync(TaskCeilingHarness h, BridgeQueueHarness parent, Guid noticeId)
    {
        await using (var db = h.Context())
        {
            var told = await db.TaskSupervisionNotices.AsNoTracking().SingleAsync(n => n.Id == noticeId);
            var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.SourceTaskSupervisionNoticeId == noticeId);
            var receipt = (await PromptsAsync(h, parent.SessionId, told.RecipientFloor))
                .Where(p => p.Text == row.Body).ShouldHaveSingleItem();
            told.State.ShouldBe(TaskSupervisionNoticeState.Told);
            told.ConfirmingPromptSequence.ShouldBe(receipt.Sequence);
            told.ReasonCode.ShouldBeNull();
        }
        var typed = parent.Adapter.SubmittedBodies.Count;
        h.Clock.Advance(TimeSpan.FromMinutes(2));
        await parent.MarkIdleAsync();
        await RecoverAsync(parent, h.Clock);
        parent.Adapter.SubmittedBodies.Count.ShouldBe(typed, "a told notice is never typed again");
    }
}
