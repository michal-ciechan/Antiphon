using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Shouldly;

namespace Antiphon.Tests.TestHelpers;

/// <summary>What one received completion note has to show: one queue row, one complete caller prompt, the frozen rendering and its spill.</summary>
internal static class CompletionReceiptAssertions
{
    internal static async Task AssertReceivedOnceAsync(C544DeliveryRig rig, Guid taskId, string row, string[] headerBits,
        string? expectKind, bool? expectSpill)
    {
        var note = (await rig.NotificationAsync(taskId)).ShouldNotBeNull(row);
        if (row == "regenerated")
            Console.WriteLine($"C1940_NOTE state={note.State} error={note.LastErrorCode} attempts={note.EnqueueAttempts} next={note.NextAttemptAt:O} now={rig.World.Clock.GetUtcNow():O} rendering={note.CompletionDeliveryJson is not null}");
        var snapshot = TaskCompletionNotification.TryReadSnapshot(note.CompletionSnapshotJson).ShouldNotBeNull(row + ": snapshot");
        var delivery = TaskCompletionNotification.TryReadDelivery(note.CompletionDeliveryJson).ShouldNotBeNull(row + ": frozen rendering");
        var rows = await rig.RowsAsync(taskId);
        rows.Count.ShouldBe(1, row + ": exactly one queue row");
        var queued = rows[0];
        queued.SourceLandNotificationId.ShouldBe(note.Id, row);
        queued.AgentSessionId.ShouldBe(rig.World.CallerSessionId, row + ": snapshotted destination");
        queued.ConversationKey.ShouldBe($"task:{snapshot.RootTaskId:N}", row);
        queued.ContentDigest.ShouldBe(snapshot.NoteDigest, row);
        delivery.MemberQueueIds.ShouldContain(queued.Id, row);

        var prompts = await rig.CallerPromptsAsync();
        var carrying = prompts.Where(p => p.Text is not null && PromptSubmissionMatch.IsConfirmedBy(delivery.WireText, p.Text)).ToList();
        carrying.Count.ShouldBe(1, row + ": exactly one caller UserPrompt carries the wire text");
        PromptSubmissionMatch.IsCompleteIn(delivery.WireText, carrying[0].Text!).ShouldBeTrue(row + ": complete prompt");
        carrying[0].Sequence.ShouldBeGreaterThan(queued.LastDeliveryBaselineSequence ?? 0, row + ": above the attempt floor");
        TaskCompletionNotification.Sha256(delivery.WireText).ShouldBe(delivery.WireSha256, row);

        note.State.ShouldBe(LandNotificationState.Confirmed, $"{row}: {note.LastErrorCode}");
        note.ConfirmingPromptSequence.ShouldBe(carrying[0].Sequence, row);
        note.ContentDigest.ShouldBe(DelegationNoteDigest.Compute(snapshot.RawResult), row + ": raw digest identity");

        var logical = delivery.LogicalNote;
        foreach (var bit in headerBits)
        {
            snapshot.NoteHeader.ShouldContain(bit, Case.Sensitive, row + ": snapshot header " + bit);
            logical.ShouldContain(bit, Case.Sensitive, row + ": rendering keeps " + bit);
        }
        logical.ShouldStartWith(snapshot.NoteHeader, Case.Sensitive, row + ": header first");
        if (expectKind is not null)
            delivery.RenderingKind.Split('+')[0].ShouldBe(expectKind, row + ": rendering kind");
        if (expectKind == "distilled")
            logical.ShouldContain(C544DeliveryRig.Summary, Case.Sensitive, row);
        if (expectSpill is { } spill)
            (delivery.SpillPath is not null).ShouldBe(spill, row + ": spill");
        if (delivery.SpillPath is { } path)
        {
            (await AgentTaskLandNotificationService.FileHasSha256Async(path, delivery.SpillSha256, CancellationToken.None))
                .ShouldBeTrue(row + ": pointer content hash");
            var content = await File.ReadAllTextAsync(path);
            foreach (var bit in headerBits)
                content.ShouldContain(bit, Case.Sensitive, row + ": spilled content keeps " + bit);
        }
    }
}
