using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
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
    /// One prompt through the real queue (the relaunch's continue is a System-origin WhenIdle row
    /// carrying the interrupted prompt, an operator's is Ui-origin); the fake agent answers the typed prompt.
    /// </summary>
    private static async Task C2694TypeAsync(BridgeQueueHarness h, string body, QueuedMessageOrigin origin, string answer,
        long? resumes = null)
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
            CancellationToken.None, origin: origin, resumesPromptSequence: resumes);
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
        var interrupted = seq + 1;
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

        await C2694TypeAsync(h, C2694ContinuePrompt(h), QueuedMessageOrigin.System, C2694Answer, resumes: interrupted);
        await Restarted(h).OnTurnEndAsync(h.SessionId, CancellationToken.None);
        await h.DrainOutboundAsync();

        h.Messaging.SentReplies.ShouldNotContain(r => r.ConversationId == chatY, "Y was never asked about");
        (await RowAsync(yId)).ChannelReplySettledAt.ShouldBeNull("Y's question was never answered");
        // The operator changed the subject: that turn answers the terminal, never X; the continue
        // turn resumes the interrupted work, so its answer is X's.
        h.Messaging.SentReplies.ShouldNotContain(r => r.Text != null && r.Text.Contains("Sunny"), "the operator's answer goes to no chat");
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
    /// dies before the TurnEnd. Everything the launch queued is then delivered turn by turn. With
    /// <paramref name="remoteControl"/> the launch also types <c>/remote-control</c> (a real turn)
    /// and <c>/rename</c> (local-command records) first, as a real Claude records them.
    /// </summary>
    private static async Task<IReadOnlyList<string>> C2694RelaunchAsync(BridgeQueueHarness h, Func<string, string?> answerFor,
        bool remoteControl = false)
    {
        await using (var db = CreateContext())
            await db.AgentSessions.Where(s => s.Id == h.SessionId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped));
        await h.Runtime.DisposeSessionAsync(h.SessionId);
        var factory = AgentSystemPromptLaunchTests.Factory(h);
        var before = factory.Created.Count;
        factory.ConfigureNext.Enqueue(a =>
        {
            a.OnSubmitted = async submitted =>
            {
                var answer = answerFor(submitted);
                var seq = await h.CurrentTranscriptMaxSequenceAsync();
                List<SessionRunnerTranscriptEvent> turn = [C2694Event(h, seq + 1, TranscriptKinds.UserPrompt, "user", submitted)];
                turn.Add(C2694Event(h, seq + 2, TranscriptKinds.AssistantText, "assistant", answer ?? "Picking up where I left off."));
                if (answer is not null)
                    turn.Add(C2694Event(h, seq + 3, TranscriptKinds.TurnEnd, "assistant", null, TranscriptKinds.StopReasons.EndTurn));
                await h.Runtime.PersistTranscriptAsync(h.SessionId, turn);
            };
            if (!remoteControl)
                return;
            a.PromptOutput = "/remote-control is active";
            a.OnPrompt = async (typed, _) =>
            {
                if (a.StartedSessionId is null)
                    return;
                var seq = await h.CurrentTranscriptMaxSequenceAsync();
                await h.Runtime.PersistTranscriptAsync(h.SessionId, typed == "/remote-control"
                    ?
                    [
                        C2694Event(h, seq + 1, TranscriptKinds.UserPrompt, "user", typed),
                        C2694Event(h, seq + 2, TranscriptKinds.AssistantText, "assistant", "Remote control is active."),
                        C2694Event(h, seq + 3, TranscriptKinds.TurnEnd, "assistant", null, TranscriptKinds.StopReasons.EndTurn),
                    ]
                    :
                    [
                        C2694Event(h, seq + 1, TranscriptKinds.UserPrompt, "user",
                            $"<command-name>/rename</command-name>\n<command-args>{typed["/rename ".Length..]}</command-args>"),
                        C2694Event(h, seq + 2, TranscriptKinds.UserPrompt, "user", "<local-command-stdout>Session renamed</local-command-stdout>"),
                    ]);
            };
        });

        await AgentSystemPromptLaunchTests.StartAsync(h, fresh: false, remoteControl: remoteControl);
        for (var i = 0; i < 4; i++)
            await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        await C0374DrainAsync(h);
        var adapter = factory.Created.Skip(before).ShouldHaveSingleItem();
        if (remoteControl)
        {
            adapter.Prompts[0].ShouldBe("/remote-control", "precondition: the relaunch typed /remote-control first");
            adapter.Prompts[1].ShouldStartWith("/rename ", customMessage: "precondition: then /rename");
        }
        return adapter.SubmittedBodies.ToList();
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

    private static async Task C2694ShouldAnswerXOnceAsync(BridgeQueueHarness h, string chatX, Guid xId)
    {
        await Restarted(h).OnTurnEndAsync(h.SessionId, CancellationToken.None);
        await h.DrainOutboundAsync();
        var reply = h.Messaging.SentReplies.ShouldHaveSingleItem("the owed chat gets exactly one reply");
        reply.ConversationId.ShouldBe(chatX);
        reply.Text.ShouldNotBeNull().ShouldContain(C2694Answer);
        (await RowAsync(xId)).ChannelReplySettledAt.ShouldNotBeNull();
    }

    /// <summary>A Pending row queued on the session before the relaunch (a chat's message or a waiting System note).</summary>
    private static async Task<Guid> C2694QueueBeforeRelaunchAsync(BridgeQueueHarness h, string body, QueuedMessageOrigin origin,
        string? conversationKey = null)
    {
        var id = Guid.NewGuid();
        await using var db = CreateContext();
        var next = await db.SessionQueuedMessages.Where(m => m.AgentSessionId == h.SessionId).MaxAsync(m => m.Sequence) + 1;
        db.SessionQueuedMessages.Add(new Antiphon.Server.Domain.Entities.SessionQueuedMessage
        {
            Id = id,
            AgentSessionId = h.SessionId,
            Body = body,
            Status = QueuedMessageStatus.Pending,
            Sequence = next,
            Origin = origin,
            ConversationKey = conversationKey,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>The TTL sweep run by a dispatcher whose clock is past <see cref="ChannelBridgeSettings.PendingReplyTtlMinutes"/>.</summary>
    private static Task<int> C2694SweepPastTtlAsync(BridgeQueueHarness h)
    {
        var settings = h.Provider.GetRequiredService<IOptions<ChannelBridgeSettings>>();
        var late = new FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(settings.Value.PendingReplyTtlMinutes + 5));
        return new ChannelReplyDispatcher(h.Provider.GetRequiredService<IServiceScopeFactory>(), h.Messaging, settings, late,
            NullLogger<ChannelReplyDispatcher>.Instance).SweepStaleCorrelationsAsync(CancellationToken.None);
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    public async Task C2694_A_real_relaunch_types_its_restart_note_first_and_the_continue_still_answers_the_owed_chat_once(
        bool alwaysOn, bool remoteControl)
    {
        var (h, chatX, xId) = await C2694InterruptedChannelAgentAsync(alwaysOn);
        await using var _ = h;

        C2694ShouldBeNoteThenContinue(h, await C2694RelaunchAsync(h, s => C2694Answers(h, s), remoteControl));
        await C2694ShouldAnswerXOnceAsync(h, chatX, xId);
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
        await C2694ShouldAnswerXOnceAsync(h, chatX, xId);
    }

    /// <summary>
    /// The process dies again inside the restart note's turn, before the first continue was typed.
    /// The second relaunch interrupts the note's turn, which owes nothing; the first continue still
    /// carries X's prompt, and X is answered once.
    /// </summary>
    [Test]
    public async Task C2694_A_relaunch_during_the_restart_note_turn_still_answers_the_owed_chat_once()
    {
        var (h, chatX, xId) = await C2694InterruptedChannelAgentAsync(alwaysOn: true);
        await using var _ = h;

        var first = await C2694RelaunchAsync(h, s => s.EndsWith(ChannelPreamble.RestartResumeBody, StringComparison.Ordinal) ? null : C2694Answers(h, s));
        first.ShouldHaveSingleItem("precondition: the note turn died before the continue was typed")
            .ShouldEndWith(ChannelPreamble.RestartResumeBody);

        var second = await C2694RelaunchAsync(h, s => C2694Answers(h, s));
        second.Count(b => b == C2694ContinuePrompt(h)).ShouldBe(1, "precondition: one continue is typed");
        await C2694ShouldAnswerXOnceAsync(h, chatX, xId);
    }

    /// <summary>A System note waiting in the queue at the death goes out before the restart note.</summary>
    [Test]
    public async Task C2694_A_waiting_system_note_before_the_restart_note_does_not_break_the_link()
    {
        var (h, chatX, xId) = await C2694InterruptedChannelAgentAsync(alwaysOn: true);
        await using var _ = h;
        const string waiting = "[System note from Antiphon: your context was compacted; carry on with the work in hand.]";
        await C2694QueueBeforeRelaunchAsync(h, waiting, QueuedMessageOrigin.System);

        var typed = (await C2694RelaunchAsync(h, s => C2694Answers(h, s))).ToList();
        typed.ShouldContain(waiting, "precondition: the waiting note was typed");
        typed.IndexOf(waiting).ShouldBeLessThan(typed.IndexOf(C2694ContinuePrompt(h)), "precondition: the note went first");
        await C2694ShouldAnswerXOnceAsync(h, chatX, xId);
    }

    /// <summary>
    /// Chat Y's message is waiting in the queue at the relaunch, so Y's turn comes before the continue.
    /// Y gets only Y's answer and the continue answers X. When the continue dies instead, the TTL
    /// sweep reports X lost exactly once and Y gets nothing more.
    /// </summary>
    [Test]
    [Arguments("answers")]
    [Arguments("continue-dies")]
    public async Task C2694_A_second_chat_waiting_at_the_relaunch_gets_only_its_own_answer(string shape)
    {
        var (h, chatX, xId) = await C2694InterruptedChannelAgentAsync(alwaysOn: true);
        await using var _ = h;
        var chatY = await h.BindChannelAsync();
        const string yQuestion = "[Telegram \"Other\" — Ola 13:11] is the car booked";
        const string yAnswer = "The car is booked for nine.";
        var yId = await C2694QueueBeforeRelaunchAsync(h, yQuestion, QueuedMessageOrigin.Channel, $"telegram:{chatY}");

        var typed = await C2694RelaunchAsync(h, s =>
            s == C2694ContinuePrompt(h) ? (shape == "answers" ? C2694Answer : null)
            : s.Contains(yQuestion, StringComparison.Ordinal) ? yAnswer : ChannelContracts.NoReplyToken);
        typed.Count.ShouldBe(3, "precondition: Y's waiting message, the restart note and the continue were typed");
        typed[0].ShouldContain(yQuestion, customMessage: "precondition: Y's turn comes before the continue");
        typed[2].ShouldBe(C2694ContinuePrompt(h));
        await Restarted(h).OnTurnEndAsync(h.SessionId, CancellationToken.None);
        await h.DrainOutboundAsync();
        await C2694SweepPastTtlAsync(h);
        await h.DrainOutboundAsync();

        var toY = h.Messaging.SentReplies.Where(r => r.ConversationId == chatY).ToList();
        toY.ShouldHaveSingleItem("Y gets exactly one message").Text.ShouldNotBeNull().ShouldContain(yAnswer);
        toY[0].Text!.ShouldNotContain(C2694Answer, customMessage: "X's answer never goes to Y");
        (await RowAsync(yId)).ChannelReplySettledAt.ShouldNotBeNull();
        (await RowAsync(xId)).ChannelReplySettledAt.ShouldNotBeNull();
        await using var db = CreateContext();
        var lost = await db.AgentIncidents.Where(i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.ChannelReplyLost)
            .ToListAsync();
        if (shape == "answers")
        {
            h.Messaging.SentReplies.Where(r => r.ConversationId == chatX).ShouldHaveSingleItem("X gets exactly one reply")
                .Text.ShouldNotBeNull().ShouldContain(C2694Answer);
            lost.ShouldBeEmpty();
            return;
        }

        h.Messaging.SentReplies.ShouldNotContain(r => r.Text != null && r.Text.Contains(C2694Answer), "nobody gets an answer that was never given");
        lost.ShouldHaveSingleItem("X is reported lost exactly once");
    }
}
