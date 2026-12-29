using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[Category("Slow")]
[NotInParallel("MessageQueue")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class ReviewEvidenceDeliveryTests
{
    private const string Warning = "review-evidence-warning=review_evidence_not_standalone";
    private static readonly string[] HeaderBits = [Warning, "fenced, quoted or indented", "bare lines before the next-stage block",
        "verification=Final", "scope=Unknown", "final-review=none", "next=land"];

    private static string Presented(string report, string kind)
    {
        var start = report.IndexOf(ReviewEvidence.Heading, StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0);
        var end = report.IndexOf("\n\n", start, StringComparison.Ordinal);
        end.ShouldBeGreaterThan(start);
        var block = report[start..end];
        var rendered = kind == "fence" ? "```\n" + block + "\n```"
            : string.Join("\n", block.Split('\n').Select(line => "> " + line));
        return report[..start] + rendered + report[end..];
    }

    private static Task<(Guid TaskId, string Report)> SettleWarningAsync(C544DeliveryRig rig, string kind = "fence",
        int padding = 0) => rig.SettleReviewAsync(padding: padding,
            transformReport: (_, report) => Presented(report, kind));

    private static async Task AssertWarningReceiptAsync(C544DeliveryRig rig, Guid taskId, string row,
        string? kind = null, bool? spill = null, bool expectLandHandoff = true)
    {
        var headerBits = expectLandHandoff ? HeaderBits : HeaderBits.Where(bit => bit != "next=land").ToArray();
        await CompletionReceiptAssertions.AssertReceivedOnceAsync(rig, taskId, row, headerBits, kind, spill);
        var note = (await rig.NotificationAsync(taskId))!;
        var snapshot = TaskCompletionNotification.TryReadSnapshot(note.CompletionSnapshotJson)!;
        var delivery = TaskCompletionNotification.TryReadDelivery(note.CompletionDeliveryJson)!;
        snapshot.NoteHeader.ShouldNotContain("review-evidence=", Case.Sensitive, row);
        snapshot.NoteHeader.ShouldNotContain("subject=", Case.Sensitive, row);
        snapshot.NoteHeader.ShouldNotContain("reviewed-sha=", Case.Sensitive, row);
        delivery.LogicalNote.ShouldNotContain("review-evidence=", Case.Sensitive, row);
        rig.Caller.SubmittedBodies.ShouldContain(body => PromptSubmissionMatch.IsCompleteIn(delivery.WireText, body), row);
        if (delivery.SpillPath is { } path)
            (await File.ReadAllTextAsync(path)).ShouldContain(Warning, Case.Sensitive, row);
    }

    [Test]
    public async Task C807_WarningReceipt()
    {
        foreach (var busy in new[] { false, true })
        foreach (var presentation in new[] { "fence", "quote" })
        foreach (var rendering in new[] { "raw-inline", "distilled-inline", "polled-inline", "raw-spill" })
        {
            var row = $"busy={busy} {presentation} {rendering}";
            var spill = rendering == "raw-spill";
            var distill = rendering == "distilled-inline";
            await using var rig = await C544DeliveryRig.CreateAsync(busy, spill, distill, postEvidenceSettleMs: 0);
            var (taskId, _) = await SettleWarningAsync(rig, presentation);
            var note = (await rig.NotificationAsync(taskId)).ShouldNotBeNull(row);
            var snapshot = TaskCompletionNotification.TryReadSnapshot(note.CompletionSnapshotJson).ShouldNotBeNull(row);
            snapshot.NoteHeader.ShouldContain(Warning, Case.Sensitive, row);
            rig.Caller.SubmittedBodies.ShouldBeEmpty(row + ": no enqueue receipt");
            if (distill)
            {
                rig.DistillQueue.TryDequeue(out var request).ShouldBeTrue(row);
                (await rig.Queue.TryApplyDistillationAsync(request, note.ContentDigest, C544DeliveryRig.Summary,
                    CancellationToken.None)).ShouldBeNull(row);
                var queued = await rig.RowAsync(taskId);
                queued.NoteHeader.ShouldContain(Warning, Case.Sensitive, row);
                queued.Body.ShouldContain(Warning, Case.Sensitive, row);
                queued.Body.ShouldContain(C544DeliveryRig.Summary, Case.Sensitive, row);
            }
            if (rendering == "polled-inline")
            {
                await using var scope = rig.World.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<AgentTaskService>()
                    .GetAsync(taskId, CancellationToken.None, pollingSessionId: rig.World.CallerSessionId);
            }
            await rig.DeliverAsync(row);
            await rig.ScanAsync();
            await AssertWarningReceiptAsync(rig, taskId, row, distill ? "distilled" : null, spill);
            if (rendering == "polled-inline")
            {
                await using var db = rig.World.CreateContext();
                (await db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.NoteShrunk))
                    .ShouldBeTrue(row);
                var delivery = TaskCompletionNotification.TryReadDelivery((await rig.NotificationAsync(taskId))!.CompletionDeliveryJson)!;
                delivery.LogicalNote.ShouldContain("Report withheld", Case.Sensitive, row);
                delivery.LogicalNote.ShouldContain(Warning, Case.Sensitive, row);
            }
        }

        // Settlement sees the real closing token. The caller body omits it and ends with
        // the earlier token-shaped line, so parsing that body would miss the fenced block.
        await using (var rig = await C544DeliveryRig.CreateAsync(busy: false, postEvidenceSettleMs: 0))
        {
            var (taskId, _) = await rig.SettleReviewAsync(transformReport: (id, report) =>
                Presented(report, "fence").Replace("Reviewed the owner.",
                    $"Reviewed the owner.\n[antiphon-report:{id.ToString("N")[..8]} done]")
                + "\n" + DelegationReportFormatter.ReportToken(id, "done"));
            (await rig.NotificationAsync(taskId))!.CompletionSnapshotJson.ShouldNotBeNull();
            await rig.DeliverAsync("embedded token");
            await rig.ScanAsync();
            await AssertWarningReceiptAsync(rig, taskId, "embedded token", spill: false, expectLandHandoff: false);
        }
    }

    [Test] public Task C807_RecoveryBeforeSettlementCommit() => RecoverAsync("obligation-insert");
    [Test] public Task C807_RecoveryAfterSettlementCommit() => RecoverAsync("settled-committed");
    [Test] public Task C807_RecoveryBeforeEnqueue() => RecoverAsync("note-insert");
    [Test] public Task C807_RecoveryAfterEnqueue() => RecoverAsync("note-committed");
    [Test] public Task C807_RecoveryLostWakeup() => RecoverAsync("wakeup-dropped");
    [Test] public Task C807_RecoveryBeforeRenderingCommit() => RecoverAsync("spill-written");
    [Test] public Task C807_RecoveryAfterRenderingCommit() => RecoverAsync("render-committed");
    [Test] public Task C807_RecoveryAfterAttemptCommit() => RecoverAsync("attempt-committed");
    [Test] public Task C807_RecoveryBeforeReceiptCommit() => RecoverAsync("prompt-accepted");

    private static async Task RecoverAsync(string cut)
    {
        foreach (var busy in new[] { false, true })
        foreach (var distilledSpill in new[] { false, true })
        {
            var row = $"{cut} busy={busy} distilledSpill={distilledSpill}";
            await using var rig = await C544DeliveryRig.CreateAsync(busy, spill: distilledSpill, distill: distilledSpill, postEvidenceSettleMs: 0);
            if (cut == "wakeup-dropped") rig.Boundary.DropCompletionWakeup = true;
            else rig.Fault.Cut = cut is "render-committed" or "spill-written" or "attempt-committed" or "prompt-accepted"
                ? null : cut;
            var (taskId, _) = await SettleWarningAsync(rig);
            if (cut is "settled-committed" or "note-insert" or "note-committed")
                rig.Fault.Throws.ShouldBe(1, row);
            if (cut == "obligation-insert")
            {
                rig.Fault.Throws.ShouldBe(1, row);
                (await rig.NotificationAsync(taskId)).ShouldBeNull(row);
                (await rig.World.TaskAsync(taskId)).Status.ShouldBe(AgentTaskStatus.Dispatched, row);
                await using (var db = rig.World.CreateContext())
                {
                    (await db.StageOutcomes.CountAsync(o => o.StageTaskId == taskId)).ShouldBe(0, row);
                    (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Warning)).ShouldBe(0, row);
                    (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Completed)).ShouldBe(0, row);
                }
                await rig.RestartAsync();
                var session = (await rig.World.TaskAsync(taskId)).AgentSessionId!.Value;
                await rig.World.Services.GetRequiredService<AgentTaskReplyService>().OnTurnEndAsync(session, CancellationToken.None);
            }
            var note = (await rig.NotificationAsync(taskId)).ShouldNotBeNull(row);
            var snapshot = TaskCompletionNotification.TryReadSnapshot(note.CompletionSnapshotJson).ShouldNotBeNull(row);
            snapshot.NoteHeader.ShouldContain(Warning, Case.Sensitive, row);
            if (cut == "settled-committed")
            {
                (await rig.World.TaskAsync(taskId)).Status.ShouldBe(AgentTaskStatus.Succeeded, row);
                await using var db = rig.World.CreateContext();
                (await db.StageOutcomes.CountAsync(o => o.StageTaskId == taskId)).ShouldBe(1, row);
                (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Warning)).ShouldBe(1, row);
                (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Completed)).ShouldBe(1, row);
            }
            if (cut == "wakeup-dropped")
            {
                rig.Boundary.DropCompletionWakeup.ShouldBeFalse(row + ": drop consumed");
                rig.Caller.SubmittedBodies.ShouldBeEmpty(row + ": lost wakeup typed nothing");
            }
            var oldQueue = await rig.RowsAsync(taskId);
            if (cut is "settled-committed" or "note-insert") oldQueue.ShouldBeEmpty(row);
            if (cut == "note-committed") oldQueue.ShouldHaveSingleItem(row);
            if (distilledSpill && cut is not ("settled-committed" or "note-insert"))
            {
                if (rig.DistillQueue.TryDequeue(out var request))
                    (await rig.Queue.TryApplyDistillationAsync(request, note.ContentDigest, C544DeliveryRig.Summary,
                        CancellationToken.None)).ShouldBeNull(row);
            }
            if (cut is "render-committed" or "spill-written" or "attempt-committed" or "prompt-accepted")
            {
                rig.Fault.TaskId = taskId;
                rig.Fault.Cut = cut;
                try
                {
                    if (busy) await rig.EndCallerTurnAsync();
                    else await rig.FlushAsync();
                    if (cut == "prompt-accepted") await rig.ScanAsync();
                }
                catch (IOException e) when (e.Message.StartsWith("c544 completion persistence cut", StringComparison.Ordinal)) { }
                rig.Fault.Throws.ShouldBe(1, row);
            }
            var atCut = TaskCompletionNotification.TryReadDelivery((await rig.NotificationAsync(taskId))!.CompletionDeliveryJson);
            if (cut == "render-committed") atCut.ShouldNotBeNull(row);
            if (cut == "spill-written") atCut.ShouldBeNull(row);
            if (cut is "render-committed" or "spill-written") rig.Caller.SubmittedBodies.ShouldBeEmpty(row);
            await rig.RestartAsync();
            rig.World.Clock.Advance(TimeSpan.FromMinutes(10));
            await rig.ScanAsync();
            if (rig.Busy) await rig.EndCallerTurnAsync();
            await rig.FlushAsync();
            await rig.ScanAsync();
            await AssertWarningReceiptAsync(rig, taskId, row, spill: distilledSpill ? null : false);
            var recovered = (await rig.NotificationAsync(taskId))!;
            recovered.Id.ShouldBe(note.Id, row);
            recovered.SourceEventId.ShouldBe(note.SourceEventId, row);
            var recoveredSnapshot = TaskCompletionNotification.TryReadSnapshot(recovered.CompletionSnapshotJson)!;
            recoveredSnapshot.StageOutcomeId.ShouldBe(snapshot.StageOutcomeId, row);
            recovered.ContentDigest.ShouldBe(note.ContentDigest, row);
            if (oldQueue.Count == 1)
                (await rig.RowAsync(taskId)).Id.ShouldBe(oldQueue[0].Id, row);
            if (atCut is not null)
                TaskCompletionNotification.TryReadDelivery(recovered.CompletionDeliveryJson)!.WireText
                    .ShouldBe(atCut.WireText, row);
        }
    }

    [Test]
    public async Task C807_SnapshotWarningSurvivesResultRewrite()
    {
        await using var rig = await C544DeliveryRig.CreateAsync(busy: false, postEvidenceSettleMs: 0);
        rig.Fault.Cut = "settled-committed";
        var (taskId, _) = await SettleWarningAsync(rig);
        rig.Fault.Throws.ShouldBe(1);
        var original = (await rig.NotificationAsync(taskId))!;
        var snapshot = TaskCompletionNotification.TryReadSnapshot(original.CompletionSnapshotJson)!;
        await using (var db = rig.World.CreateContext())
            await db.AgentTasks.Where(t => t.Id == taskId).ExecuteUpdateAsync(s => s.SetProperty(t => t.Result,
                "FOREIGN REWRITE\n--- review evidence ---\nsubjectTaskId: " + rig.World.Owner.Id
                + "\nreviewedSourceSha: " + rig.World.OwnerSha));
        await rig.RestartAsync();
        rig.World.Clock.Advance(TimeSpan.FromMinutes(10));
        await rig.ScanAsync();
        var queued = await rig.RowAsync(taskId);
        queued.NoteHeader.ShouldBe(snapshot.NoteHeader);
        queued.Body.ShouldContain(Warning);
        queued.Body.ShouldNotContain("FOREIGN REWRITE");
        await rig.FlushAsync();
        await rig.ScanAsync();
        await AssertWarningReceiptAsync(rig, taskId, "snapshot", "raw", false);
        var saved = (await rig.NotificationAsync(taskId))!;
        saved.CompletionSnapshotJson.ShouldBe(original.CompletionSnapshotJson);
        saved.ContentDigest.ShouldBe(original.ContentDigest);
    }

    [Test]
    public async Task C807_WarningReplayRejectsLateDistillation()
    {
        await using var rig = await C544DeliveryRig.CreateAsync(busy: false, distill: true, postEvidenceSettleMs: 0);
        var (taskId, _) = await SettleWarningAsync(rig);
        var note = (await rig.NotificationAsync(taskId))!;
        rig.DistillQueue.TryDequeue(out var request).ShouldBeTrue();
        (await rig.Queue.TryApplyDistillationAsync(request, note.ContentDigest, C544DeliveryRig.Summary,
            CancellationToken.None)).ShouldBeNull("first summary releases the hold before deadline");
        rig.Fault.TaskId = taskId;
        rig.Fault.Cut = "attempt-committed";
        try { await rig.FlushAsync(); }
        catch (IOException e) when (e.Message.StartsWith("c544 completion persistence cut", StringComparison.Ordinal)) { }
        rig.Fault.Throws.ShouldBe(1);
        var frozen = (await rig.NotificationAsync(taskId))!.CompletionDeliveryJson.ShouldNotBeNull();
        var before = await rig.RowAsync(taskId);
        var rejected = await rig.Queue.TryApplyDistillationAsync(request, note.ContentDigest, "late replacement",
            CancellationToken.None);
        rejected.ShouldBe("delivery-claimed");
        (await rig.RowAsync(taskId)).Body.ShouldBe(before.Body);
        (await rig.NotificationAsync(taskId))!.CompletionDeliveryJson.ShouldBe(frozen);
        await rig.RestartAsync();
        await rig.ScanAsync();
        await rig.FlushAsync();
        await rig.ScanAsync();
        await AssertWarningReceiptAsync(rig, taskId, "late", "distilled", false);
    }

    [Test]
    public async Task C807_DistillationDeadlineIsNotRenewed()
    {
        foreach (var cut in new[] { "settled-committed", "note-committed" })
        {
            await using var rig = await C544DeliveryRig.CreateAsync(busy: false, distill: true, postEvidenceSettleMs: 0);
            rig.Fault.Cut = cut;
            var (taskId, _) = await SettleWarningAsync(rig);
            rig.Fault.Throws.ShouldBe(1, cut);
            var snapshot = TaskCompletionNotification.TryReadSnapshot((await rig.NotificationAsync(taskId))!.CompletionSnapshotJson)!;
            var deadline = snapshot.DistillDeadlineAt.ShouldNotBeNull();
            if (cut == "note-committed") (await rig.RowsAsync(taskId)).ShouldHaveSingleItem(cut);
            else (await rig.RowsAsync(taskId)).ShouldBeEmpty(cut);
            await rig.RestartAsync();
            rig.World.Clock.Advance(TimeSpan.FromSeconds(30));
            await rig.ScanAsync();
            var row = await rig.RowAsync(taskId);
            (row.HoldUntil!.Value - deadline).Duration().ShouldBeLessThan(TimeSpan.FromMilliseconds(1), cut);
            rig.DistillQueue.TryDequeue(out _).ShouldBeFalse(cut);
            await rig.FlushAsync();
            rig.Caller.SubmittedBodies.ShouldBeEmpty(cut);
            rig.World.Clock.Advance(deadline - rig.World.Clock.GetUtcNow().UtcDateTime + TimeSpan.FromSeconds(5));
            await rig.FlushAsync();
            await rig.ScanAsync();
            await AssertWarningReceiptAsync(rig, taskId, cut + " deadline", "raw", false);
        }
    }

    [Test]
    public async Task C807_HeaderOnlyPromptIsNotReceipt()
    {
        foreach (var form in new[] { "header", "prefix", "id" })
        {
            await using var rig = await C544DeliveryRig.CreateAsync(busy: false, postEvidenceSettleMs: 0);
            var (taskId, _) = await SettleWarningAsync(rig);
            var note = (await rig.NotificationAsync(taskId))!;
            rig.SubmitTransform = wire => form switch
            {
                "header" => wire.ReplaceLineEndings("\n").Split('\n')[0],
                "prefix" => wire[..(wire.Length / 2)],
                _ => $"notification {note.Id:N} task {taskId:N}",
            };
            await rig.FlushAsync();
            await rig.ScanAsync();
            var refused = (await rig.NotificationAsync(taskId))!;
            refused.State.ShouldNotBe(LandNotificationState.Confirmed, form);
            refused.ConfirmingPromptSequence.ShouldBeNull(form);
            if (form == "id")
            {
                rig.SubmitTransform = null;
                await rig.RestartAsync();
                rig.World.Clock.Advance(TimeSpan.FromMinutes(10));
                await rig.ScanAsync();
                await rig.FlushAsync();
                await rig.ScanAsync();
                await AssertWarningReceiptAsync(rig, taskId, form, "raw", false);
            }
            else
            {
                await rig.RestartAsync();
                rig.World.Clock.Advance(TimeSpan.FromMinutes(10));
                await rig.ScanAsync();
                await rig.FlushAsync();
                await rig.ScanAsync();
                var parked = (await rig.NotificationAsync(taskId))!;
                parked.State.ShouldNotBe(LandNotificationState.Confirmed, form + ": incomplete replay parked");
                parked.ConfirmingPromptSequence.ShouldBeNull(form);
                var rendering = TaskCompletionNotification.TryReadDelivery(parked.CompletionDeliveryJson)!;
                (await rig.CallerPromptsAsync()).ShouldNotContain(p =>
                    p.Text != null && PromptSubmissionMatch.IsCompleteIn(rendering.WireText, p.Text), form);
            }
        }
    }

    [Test]
    public async Task C807_SpillWarningRequiresMatchingFile()
    {
        foreach (var mode in new[] { "missing", "tampered" })
        {
            await using var rig = await C544DeliveryRig.CreateAsync(busy: false, spill: true, postEvidenceSettleMs: 0);
            var (taskId, _) = await SettleWarningAsync(rig);
            await rig.DeliverAsync(mode);
            var delivery = TaskCompletionNotification.TryReadDelivery((await rig.NotificationAsync(taskId))!.CompletionDeliveryJson)!;
            var path = delivery.SpillPath.ShouldNotBeNull();
            var bytes = await File.ReadAllBytesAsync(path);
            if (mode == "missing") File.Delete(path);
            else await File.WriteAllTextAsync(path, "tampered");
            await rig.ScanAsync();
            var refused = (await rig.NotificationAsync(taskId))!;
            refused.State.ShouldNotBe(LandNotificationState.Confirmed, mode);
            refused.ConfirmingPromptSequence.ShouldBeNull(mode);
            refused.LastErrorCode.ShouldBe("completion_pointer_content_mismatch", mode);
            await File.WriteAllBytesAsync(path, bytes);
            rig.World.Clock.Advance(TimeSpan.FromMinutes(10));
            await rig.ScanAsync();
            await AssertWarningReceiptAsync(rig, taskId, mode + "-restored", "raw", true);
        }
    }

    [Test]
    public async Task C807_ReceiptQueryRequiresDestinationKindAndFloor()
    {
        await using var rig = await C544DeliveryRig.CreateAsync(busy: false, postEvidenceSettleMs: 0);
        var (taskId, _) = await SettleWarningAsync(rig);
        await rig.DeliverAsync("query");
        await rig.ScanAsync();
        await AssertWarningReceiptAsync(rig, taskId, "query", "raw", false);
        var note = (await rig.NotificationAsync(taskId))!;
        var delivery = TaskCompletionNotification.TryReadDelivery(note.CompletionDeliveryJson)!;
        var prompts = await rig.CallerPromptsAsync();
        var complete = prompts.Single(p => p.Sequence == note.ConfirmingPromptSequence);
        complete.Kind.ShouldBe(TranscriptKinds.UserPrompt);
        var floor = (await rig.RowAsync(taskId)).LastDeliveryBaselineSequence.ShouldNotBeNull();
        complete.Sequence.ShouldBeGreaterThan(floor);
        PromptSubmissionMatch.IsCompleteIn(delivery.WireText, complete.Text!).ShouldBeTrue();

        var session = rig.World.CallerSessionId;
        var now = DateTime.UtcNow;
        var candidates = new[]
        {
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = Guid.NewGuid(), Sequence = floor + 1,
                Kind = TranscriptKinds.UserPrompt, Text = delivery.WireText, Timestamp = now },
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = session, Sequence = floor + 1,
                Kind = TranscriptKinds.AssistantText, Text = delivery.WireText, Timestamp = now },
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = session, Sequence = floor + 1,
                Kind = TranscriptKinds.QueuedUserPrompt, Text = delivery.WireText, Timestamp = now },
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = session, Sequence = floor,
                Kind = TranscriptKinds.UserPrompt, Text = delivery.WireText, Timestamp = now },
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = session, Sequence = floor - 1,
                Kind = TranscriptKinds.UserPrompt, Text = delivery.WireText, Timestamp = now },
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = session, Sequence = floor + 2,
                Kind = TranscriptKinds.UserPrompt, Text = delivery.WireText, Timestamp = now },
        };
        var selected = LandNoteReceipt.Prompts(candidates.AsQueryable(), session, false,
            LandNotificationKind.TaskCompletion, floor, now, 30)!.ToArray();
        selected.Select(x => x.Id).ShouldBe(new[] { candidates[5].Id });
        LandNoteReceipt.IsReceipt(delivery.WireText, selected[0].Text!).ShouldBeTrue();
        LandNoteReceipt.Prompts(candidates.AsQueryable(), session, false,
            LandNotificationKind.TaskCompletion, null, null, 30).ShouldBeNull();
        var old = new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = session, Sequence = floor + 3,
            Kind = TranscriptKinds.UserPrompt, Text = delivery.WireText, Timestamp = now.AddMinutes(-2) };
        LandNoteReceipt.Prompts(new[] { old }.AsQueryable(), session, false,
            LandNotificationKind.TaskCompletion, null, now, 30)!.ShouldBeEmpty();
    }

    [Test]
    public async Task C807_LegacyWarningReceipt()
    {
        foreach (var busy in new[] { false, true })
        foreach (var form in new[] { "fence", "quote" })
        {
            var row = $"busy={busy} {form}";
            await using var rig = await C544DeliveryRig.CreateAsync(busy, postEvidenceSettleMs: 0);
            var created = await rig.World.CreateTaskAsync(rig.World.FinalReview());
            await using (var db = rig.World.CreateContext())
            {
                var task = await db.AgentTasks.SingleAsync(t => t.Id == created.Id);
                task.VerificationProfileVersion = null;
                task.VerificationRound = null;
                await db.SaveChangesAsync();
            }
            var session = await rig.World.DispatchAsync(created.Id);
            var report = Presented(C544World.ReviewReport(created.Id, rig.World.Owner.Id, rig.World.OwnerSha,
                "Full", found: false), form);
            await rig.World.SeedTurnAsync(session, created.Id, report);
            await rig.World.Services.GetRequiredService<AgentTaskReplyService>().OnTurnEndAsync(session, CancellationToken.None);
            (await rig.NotificationAsync(created.Id)).ShouldNotBeNull(row + ": an unprofiled end is stored too (CARD-2865)");
            var queued = await rig.RowAsync(created.Id);
            queued.NoteHeader.ShouldContain(Warning, Case.Sensitive, row);
            await rig.DeliverAsync(row);
            var prompts = await rig.CallerPromptsAsync();
            var carrying = prompts.Where(p => p.Text is not null && PromptSubmissionMatch.IsCompleteIn(queued.Body, p.Text)).ToList();
            carrying.ShouldHaveSingleItem(row);
            carrying[0].Sequence.ShouldBeGreaterThan(queued.LastDeliveryBaselineSequence ?? 0, row);
            carrying[0].Text.ShouldContain(Warning, Case.Sensitive, row);
        }
    }
}
