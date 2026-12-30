using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class SessionMessageQueueDeliveryVerificationTests
{
    private static readonly string Refinement = "[antiphon-task:529ee60b] REFINEMENT\n\n"
        + new string('a', PromptSubmissionMatch.MatchWindowChars) + "\nStop before the push.";

    private static string Paste(string text) => $"<pasted_content id=\"6768\">\n{text}\n</pasted_content id=\"6768\">";

    /// <summary>Claude 2.1.354 draws four hexadecimal characters. An idle session's user record adds blank lines around the frame.</summary>
    [Test]
    [Arguments(TranscriptKinds.QueuedUserPrompt, "6768", "", "")]
    [Arguments(TranscriptKinds.QueuedUserPrompt, "e72b", "", "")]
    [Arguments(TranscriptKinds.UserPrompt, "6768", "", "")]
    [Arguments(TranscriptKinds.UserPrompt, "4bab", "\n\n", "\n")]
    public async Task C2889_Claude_receipt_confirms_the_entire_refinement_once(string kind, string id, string before, string after)
    {
        await using var h = await ObservableHarnessAsync();
        h.Adapter.OnSubmitted = text => h.InsertTranscriptEntryAsync(kind, before + Paste(text).Replace("6768", id) + after);
        var receipt = await h.Queue.EnqueueAsync(h.SessionId, Refinement, MessageSendMode.Now, CancellationToken.None);
        receipt.LastDelivery.ShouldNotBeNull().ConfirmedBy.ShouldBe(DeliveryConfirmedBy.Transcript);
        h.Adapter.SubmittedBodies.ShouldBe([Refinement]);
        await using var db = CreateContext();
        (await IncidentsOfAsync(db, h.AgentId)).ShouldBeEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2889_A_parked_refinement_with_its_own_stored_receipt_is_never_typed_again(bool sendNow)
    {
        await using var h = await ObservableHarnessAsync();
        var floor = await h.CurrentTranscriptMaxSequenceAsync();
        var id = await h.SeedPendingMessageAsync(Refinement, deliveryAttempts: 3, baselineSequence: floor,
            origin: QueuedMessageOrigin.Delegation, deliveryVerdict: DeliveryVerdict.Truncated,
            conversationKey: MidTurnInterruptPolicy.ConversationKey(Guid.NewGuid(), Guid.NewGuid()));
        await h.InsertTranscriptEntryAsync(TranscriptKinds.QueuedUserPrompt, Paste(Refinement + " another request"));
        await h.InsertTranscriptEntryAsync(TranscriptKinds.QueuedUserPrompt, Paste(Refinement));
        if (sendNow)
        {
            var result = await h.Queue.RequireSendNowAsync(h.SessionId, id, CancellationToken.None);
            result.LastDelivery.ShouldNotBeNull().ConfirmedBy.ShouldBe(DeliveryConfirmedBy.Transcript);
            h.Adapter.Inputs.ShouldBeEmpty();
        }
        else
        {
            const string next = "Next message goes out immediately";
            await h.SeedPendingMessageAsync(next);
            var result = await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);
            result.LateConfirmedMessageIds.ShouldHaveSingleItem().ShouldBe(id);
            h.Adapter.SubmittedBodies.ShouldBe([next]);
        }
        await using var db = CreateContext();
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
        (row.Status, row.DeliveryVerdict, row.DeliveryAttempts, row.Body)
            .ShouldBe((QueuedMessageStatus.Sent, DeliveryVerdict.LateConfirmed, 3, Refinement));
        (await IncidentsOfAsync(db, h.AgentId)).ShouldBeEmpty();
    }

    [Test]
    [Arguments("short", "Truncated")]
    [Arguments("long", "Mismatched")]
    [Arguments("changed", "Mismatched")]
    [Arguments("outside", "Mismatched")]
    [Arguments("wrong-id", "Mismatched")]
    public async Task C2889_A_different_receipt_parks_without_claiming_added_text_was_cut_off(string shape, string expected)
    {
        await using var h = await ObservableHarnessAsync();
        var recorded = shape switch
        {
            "short" => Paste(Refinement[..^5]),
            "long" => Paste(Refinement + " more"),
            "changed" => Paste(Refinement[..^1] + "?"),
            "outside" => "someone's draft " + Paste(Refinement),
            _ => Paste(Refinement).Replace("</pasted_content id=\"6768\">", "</pasted_content id=\"6769\">"),
        };
        var id = await h.SeedPendingMessageAsync(Refinement, deliveryAttempts: 1,
            baselineSequence: await h.CurrentTranscriptMaxSequenceAsync());
        await h.InsertTranscriptEntryAsync(TranscriptKinds.QueuedUserPrompt, recorded);
        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);
        h.Adapter.Inputs.ShouldBeEmpty();
        await using var db = CreateContext();
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
        (row.Status, row.DeliveryVerdict.ToString(), row.DeliveryAttempts)
            .ShouldBe((QueuedMessageStatus.Pending, expected, 3));
        var incident = (await IncidentsOfAsync(db, h.AgentId)).ShouldHaveSingleItem();
        if (shape == "short")
            incident.ShouldContain($"{PromptSubmissionMatch.Normalize(Refinement[..^5]).Length} characters");
        else
        {
            incident.ShouldNotContain("truncated", Case.Insensitive);
            incident.ShouldContain("different");
        }
    }

    [Test]
    [Arguments(AgentKind.Codex)]
    [Arguments(AgentKind.Grok)]
    public async Task C2889_Another_providers_user_text_is_not_a_Claude_receipt(AgentKind kind)
    {
        await using var h = await ObservableHarnessAsync();
        await SetKindAsync(h, kind);
        var id = await h.SeedPendingMessageAsync(Refinement, deliveryAttempts: 3,
            baselineSequence: await h.CurrentTranscriptMaxSequenceAsync());
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, Paste(Refinement));
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);
        h.Adapter.Inputs.ShouldBeEmpty();
        await using var db = CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.Id == id)).Status.ShouldBe(QueuedMessageStatus.Pending);
    }
}
