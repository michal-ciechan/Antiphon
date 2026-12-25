using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2694: a session relaunched in the middle of a turn that owes a chat message writes a
/// restart boundary and queues <see cref="AgentSessionSettings.ResumeContinuePrompt"/>. The continue
/// turn's answer belongs to the chat the interrupted turn owed — exactly once, never to another
/// chat, and not a second time when the interrupted turn's own end also arrives.
/// </summary>
public partial class ChannelReplyDurabilityTests
{
    private const string C2694Answer = "Dinner is at seven.";

    private static string C2694ContinuePrompt(BridgeQueueHarness h) =>
        h.Provider.GetRequiredService<IOptions<AgentSessionSettings>>().Value.ResumeContinuePrompt;

    private static SessionRunnerTranscriptEvent C2694Event(
        BridgeQueueHarness h, long seq, string kind, string role, string? text, string? stopReason = null) =>
        new(h.SessionId, seq, kind, Guid.NewGuid().ToString("D"), null, h.Clock.GetUtcNow(), role, text,
            null, null, null, null, stopReason);

    /// <summary>A whole turn as the runner reports it: prompt, answer, TurnEnd.</summary>
    private static async Task C2694TurnAsync(BridgeQueueHarness h, string prompt, string answer)
    {
        var seq = await h.CurrentTranscriptMaxSequenceAsync();
        await h.Runtime.PersistTranscriptAsync(h.SessionId,
        [
            C2694Event(h, seq + 1, TranscriptKinds.UserPrompt, "user", prompt),
            C2694Event(h, seq + 2, TranscriptKinds.AssistantText, "assistant", answer),
            C2694Event(h, seq + 3, TranscriptKinds.TurnEnd, "assistant", null, TranscriptKinds.StopReasons.EndTurn),
        ]);
        await C0374DrainAsync(h);
    }

    /// <summary>
    /// The relaunch's continue, as <c>EnqueueResumeContinueAsync</c> sends it: a System-origin
    /// WhenIdle row through the real queue; the fake agent answers the typed prompt.
    /// </summary>
    private static async Task C2694ContinueAsync(BridgeQueueHarness h, string answer)
    {
        string? typed = null;
        h.Adapter.OnSubmitted = async submitted =>
        {
            typed = submitted;
            var seq = await h.CurrentTranscriptMaxSequenceAsync();
            await h.Runtime.PersistTranscriptAsync(h.SessionId,
            [
                C2694Event(h, seq + 1, TranscriptKinds.UserPrompt, "user", submitted),
                C2694Event(h, seq + 2, TranscriptKinds.AssistantText, "assistant", answer),
                C2694Event(h, seq + 3, TranscriptKinds.TurnEnd, "assistant", null, TranscriptKinds.StopReasons.EndTurn),
            ]);
        };
        await h.Queue.EnqueueAsync(h.SessionId, C2694ContinuePrompt(h), MessageSendMode.WhenIdle,
            CancellationToken.None, origin: QueuedMessageOrigin.System);
        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        typed.ShouldBe(C2694ContinuePrompt(h), "precondition: the queue typed the continue prompt");
        await C0374DrainAsync(h);
    }

    [Test]
    [Arguments("answer")]
    [Arguments("old-turn-ends")]
    [Arguments("not-adjacent")]
    public async Task C2694_A_continue_turn_after_a_mid_turn_relaunch_answers_the_owed_chat_once(string shape)
    {
        await using var h = await CreateHarnessAsync();
        var chatX = await h.BindChannelAsync();
        var chatY = await h.BindChannelAsync();
        var yId = await h.SeedChannelCorrelationAsync(
            "[Telegram \"Other\" — Ola 13:09] is the car booked", $"telegram:{chatY}");
        const string prompt = "[Telegram \"Family\" — Mike 13:10] what time is dinner";
        var xId = await h.SeedChannelCorrelationAsync(prompt, $"telegram:{chatX}");

        // The channel turn starts and the process dies before its TurnEnd.
        var seq = await h.CurrentTranscriptMaxSequenceAsync();
        await h.Runtime.PersistTranscriptAsync(h.SessionId,
        [
            C2694Event(h, seq + 1, TranscriptKinds.UserPrompt, "user", prompt),
            C2694Event(h, seq + 2, TranscriptKinds.AssistantText, "assistant", "Let me check the calendar."),
        ]);
        await C0374DrainAsync(h);

        // The relaunch proves nothing is running and writes the boundary.
        (await h.Runtime.WriteRestartBoundaryIfInterruptedAsync(h.SessionId, CancellationToken.None))
            .ShouldBeTrue("precondition: the relaunch found the turn interrupted");
        await C0374DrainAsync(h);
        h.Messaging.SentReplies.ShouldBeEmpty("precondition: the interrupted turn answered nothing");
        (await RowAsync(xId)).ChannelReplySettledAt.ShouldBeNull("precondition: X is still owed");

        if (shape == "old-turn-ends")
        {
            // The interrupted turn's own answer and end arrive after the boundary.
            seq = await h.CurrentTranscriptMaxSequenceAsync();
            await h.Runtime.PersistTranscriptAsync(h.SessionId,
            [
                C2694Event(h, seq + 1, TranscriptKinds.AssistantText, "assistant", C2694Answer),
                C2694Event(h, seq + 2, TranscriptKinds.TurnEnd, "assistant", null, TranscriptKinds.StopReasons.EndTurn),
            ]);
            await C0374DrainAsync(h);
        }
        else if (shape == "not-adjacent")
        {
            await C2694TurnAsync(h, "what's the weather like", "Sunny all afternoon.");
        }

        await C2694ContinueAsync(h, C2694Answer);
        await Restarted(h).OnTurnEndAsync(h.SessionId, CancellationToken.None);
        await h.DrainOutboundAsync();

        h.Messaging.SentReplies.ShouldNotContain(r => r.ConversationId == chatY, "Y was never asked about");
        (await RowAsync(yId)).ChannelReplySettledAt.ShouldBeNull("Y's question was never answered");
        if (shape == "not-adjacent")
        {
            h.Messaging.SentReplies.ShouldBeEmpty("a continue that does not open the next turn links nothing");
            (await RowAsync(xId)).ChannelReplySettledAt.ShouldBeNull("the row stays owed for the TTL sweep");
            return;
        }

        var reply = h.Messaging.SentReplies.ShouldHaveSingleItem("the owed chat gets exactly one reply");
        reply.ConversationId.ShouldBe(chatX);
        reply.Text.ShouldNotBeNull().ShouldContain(C2694Answer);
        (await RowAsync(xId)).ChannelReplySettledAt.ShouldNotBeNull();
        await using var db = CreateContext();
        (await db.AgentIncidents.CountAsync(i =>
            i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.ChannelReplyLost)).ShouldBe(0);
    }
}
