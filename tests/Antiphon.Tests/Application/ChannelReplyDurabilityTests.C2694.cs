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

    /// <summary>
    /// One prompt through the real queue (the relaunch's continue is a System-origin WhenIdle row,
    /// an operator's is Ui-origin); the fake agent answers the typed prompt.
    /// </summary>
    private static async Task C2694TypeAsync(BridgeQueueHarness h, string body, QueuedMessageOrigin origin, string answer)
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
        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle,
            CancellationToken.None, origin: origin);
        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        typed.ShouldBe(body, "precondition: the queue typed the prompt");
        await C0374DrainAsync(h);
    }

    [Test]
    [Arguments("answer")]
    [Arguments("old-turn-ends")]
    [Arguments("operator")]
    [Arguments("launch-note")]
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
        else if (shape == "operator")
        {
            // The operator types into the session between the relaunch and the continue.
            await C2694TypeAsync(h, "what's the weather like", QueuedMessageOrigin.Ui, "Sunny all afternoon.");
        }
        else if (shape == "launch-note")
        {
            // A relaunch note (here the policy-refresh one) opens the turn after the interrupted one.
            await C2694TypeAsync(h, ChannelPreamble.WithSessionTag(ChannelPreamble.PolicyRefreshResumeBody("bundle orchestrator v7"),
                h.SessionId), QueuedMessageOrigin.System, ChannelContracts.NoReplyToken);
        }

        await C2694TypeAsync(h, C2694ContinuePrompt(h), QueuedMessageOrigin.System, C2694Answer);
        await Restarted(h).OnTurnEndAsync(h.SessionId, CancellationToken.None);
        await h.DrainOutboundAsync();

        h.Messaging.SentReplies.ShouldNotContain(r => r.ConversationId == chatY, "Y was never asked about");
        (await RowAsync(yId)).ChannelReplySettledAt.ShouldBeNull("Y's question was never answered");
        if (shape == "operator")
        {
            h.Messaging.SentReplies.ShouldBeEmpty("an operator's turn between the relaunch and the continue breaks the link");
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

    // ---- The real relaunch: AgentControlService's launch notes, then EnqueueResumeContinueAsync ----

    private const string C2694Question = "[Telegram \"Family\" — Mike 13:10] what time is dinner";

    /// <summary>A channel agent (preamble, bound chat X) on the real launch chain, with X owed by an interrupted turn.</summary>
    private static async Task<(BridgeQueueHarness H, string ChatX, Guid XId)> C2694InterruptedChannelAgentAsync(bool alwaysOn)
    {
        var h = await AgentSystemPromptLaunchTests.CreateHarnessAsync(alwaysOn, new BridgeQueueHarness.HarnessOptions
        {
            Outbound = new ChannelOutboundSettings { UnifiedRecoveryEnabled = true },
            Bridge = new ChannelBridgeSettings { Enabled = true, DebounceWindowMs = 0 },
        });
        await AgentSystemPromptLaunchTests.SetPreambleAsync(h, "You are {agentName}. Channels: {channels}.");
        var chatX = await h.BindChannelAsync();
        var xId = await h.SeedChannelCorrelationAsync(C2694Question, $"telegram:{chatX}");
        var seq = await h.CurrentTranscriptMaxSequenceAsync();
        await h.Runtime.PersistTranscriptAsync(h.SessionId,
        [
            C2694Event(h, seq + 1, TranscriptKinds.UserPrompt, "user", C2694Question),
            C2694Event(h, seq + 2, TranscriptKinds.AssistantText, "assistant", "Let me check the calendar."),
        ]);
        await C0374DrainAsync(h);
        return (h, chatX, xId);
    }

    /// <summary>
    /// The process is gone and the agent is started again through AgentControlService (Fresh: false).
    /// The new fake agent answers each typed body with <paramref name="answerFor"/>; a null answer
    /// dies before the TurnEnd. Everything the launch queued is then delivered turn by turn.
    /// </summary>
    private static async Task<IReadOnlyList<string>> C2694RelaunchAsync(BridgeQueueHarness h, Func<string, string?> answerFor)
    {
        await using (var db = CreateContext())
            await db.AgentSessions.Where(s => s.Id == h.SessionId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped));
        await h.Runtime.DisposeSessionAsync(h.SessionId);
        var factory = AgentSystemPromptLaunchTests.Factory(h);
        var before = factory.Created.Count;
        factory.ConfigureNext.Enqueue(a => a.OnSubmitted = async submitted =>
        {
            var answer = answerFor(submitted);
            var seq = await h.CurrentTranscriptMaxSequenceAsync();
            List<SessionRunnerTranscriptEvent> turn = [C2694Event(h, seq + 1, TranscriptKinds.UserPrompt, "user", submitted)];
            turn.Add(C2694Event(h, seq + 2, TranscriptKinds.AssistantText, "assistant", answer ?? "Picking up where I left off."));
            if (answer is not null)
                turn.Add(C2694Event(h, seq + 3, TranscriptKinds.TurnEnd, "assistant", null, TranscriptKinds.StopReasons.EndTurn));
            await h.Runtime.PersistTranscriptAsync(h.SessionId, turn);
        });

        await AgentSystemPromptLaunchTests.StartAsync(h, fresh: false);
        for (var i = 0; i < 4; i++)
            await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        await C0374DrainAsync(h);
        return factory.Created.Skip(before).ShouldHaveSingleItem().SubmittedBodies.ToList();
    }

    private static void C2694ShouldBeNoteThenContinue(BridgeQueueHarness h, IReadOnlyList<string> typed)
    {
        typed.Count.ShouldBe(2, "precondition: the relaunch typed its restart note and the continue");
        typed[0].ShouldStartWith(ChannelPreamble.SessionTag(h.SessionId), customMessage: "precondition: the restart note goes first");
        typed[0].ShouldEndWith(ChannelPreamble.RestartResumeBody, customMessage: "precondition: the restart note goes first");
        typed[1].ShouldBe(C2694ContinuePrompt(h), "precondition: the continue is the turn after the note, not after the interrupted one");
    }

    private static string? C2694Answers(BridgeQueueHarness h, string submitted) =>
        submitted == C2694ContinuePrompt(h) ? C2694Answer : ChannelContracts.NoReplyToken;

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2694_A_real_relaunch_types_its_restart_note_first_and_the_continue_still_answers_the_owed_chat_once(bool alwaysOn)
    {
        var (h, chatX, xId) = await C2694InterruptedChannelAgentAsync(alwaysOn);
        await using var _ = h;

        C2694ShouldBeNoteThenContinue(h, await C2694RelaunchAsync(h, s => C2694Answers(h, s)));
        await Restarted(h).OnTurnEndAsync(h.SessionId, CancellationToken.None);
        await h.DrainOutboundAsync();

        var reply = h.Messaging.SentReplies.ShouldHaveSingleItem("the owed chat gets exactly one reply");
        reply.ConversationId.ShouldBe(chatX);
        reply.Text.ShouldNotBeNull().ShouldContain(C2694Answer);
        (await RowAsync(xId)).ChannelReplySettledAt.ShouldNotBeNull();
    }

    [Test]
    public async Task C2694_A_second_relaunch_in_the_same_turn_still_answers_the_owed_chat_once()
    {
        var (h, chatX, xId) = await C2694InterruptedChannelAgentAsync(alwaysOn: true);
        await using var _ = h;

        // The first continue starts and the process dies again before its TurnEnd.
        C2694ShouldBeNoteThenContinue(h, await C2694RelaunchAsync(h,
            s => s == C2694ContinuePrompt(h) ? null : ChannelContracts.NoReplyToken));
        h.Messaging.SentReplies.ShouldBeEmpty("precondition: the first continue answered nothing");

        C2694ShouldBeNoteThenContinue(h, await C2694RelaunchAsync(h, s => C2694Answers(h, s)));
        await Restarted(h).OnTurnEndAsync(h.SessionId, CancellationToken.None);
        await h.DrainOutboundAsync();

        var reply = h.Messaging.SentReplies.ShouldHaveSingleItem("the owed chat gets exactly one reply");
        reply.ConversationId.ShouldBe(chatX);
        reply.Text.ShouldNotBeNull().ShouldContain(C2694Answer);
        (await RowAsync(xId)).ChannelReplySettledAt.ShouldNotBeNull();
    }

    /// <summary>
    /// Chat Y's message is waiting in the queue at the relaunch, so Y's turn is the one after the
    /// interrupted turn. The continue's answer never goes to Y. X gets no reply from the continue:
    /// its row stays owed and the TTL sweep reports it as ChannelReplyLost, as before CARD-2694.
    /// </summary>
    [Test]
    public async Task C2694_A_second_chat_waiting_at_the_relaunch_gets_only_its_own_answer_and_X_stays_owed()
    {
        var (h, chatX, xId) = await C2694InterruptedChannelAgentAsync(alwaysOn: true);
        await using var _ = h;
        var chatY = await h.BindChannelAsync();
        const string yQuestion = "[Telegram \"Other\" — Ola 13:11] is the car booked";
        const string yAnswer = "The car is booked for nine.";
        var yId = Guid.NewGuid();
        await using (var db = CreateContext())
        {
            var next = await db.SessionQueuedMessages.Where(m => m.AgentSessionId == h.SessionId).MaxAsync(m => m.Sequence) + 1;
            db.SessionQueuedMessages.Add(new Antiphon.Server.Domain.Entities.SessionQueuedMessage
            {
                Id = yId,
                AgentSessionId = h.SessionId,
                Body = yQuestion,
                Status = QueuedMessageStatus.Pending,
                Sequence = next,
                Origin = QueuedMessageOrigin.Channel,
                ConversationKey = $"telegram:{chatY}",
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var typed = await C2694RelaunchAsync(h, s =>
            s == C2694ContinuePrompt(h) ? C2694Answer : s.Contains(yQuestion, StringComparison.Ordinal) ? yAnswer : ChannelContracts.NoReplyToken);
        typed.Count.ShouldBe(3, "precondition: Y's waiting message, the restart note and the continue were typed");
        typed[0].ShouldContain(yQuestion, customMessage: "precondition: Y's turn is the one after the interrupted turn");
        typed[2].ShouldBe(C2694ContinuePrompt(h));
        await Restarted(h).OnTurnEndAsync(h.SessionId, CancellationToken.None);
        await h.DrainOutboundAsync();

        var reply = h.Messaging.SentReplies.ShouldHaveSingleItem("only Y is answered");
        reply.ConversationId.ShouldBe(chatY);
        reply.Text.ShouldNotBeNull().ShouldContain(yAnswer);
        reply.Text.ShouldNotContain(C2694Answer, customMessage: "X's answer never goes to Y");
        (await RowAsync(yId)).ChannelReplySettledAt.ShouldNotBeNull();
        (await RowAsync(xId)).ChannelReplySettledAt.ShouldBeNull("X gets nothing from the continue and stays owed for the TTL sweep");
    }
}
