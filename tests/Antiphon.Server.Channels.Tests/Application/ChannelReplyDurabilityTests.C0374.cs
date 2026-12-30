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
/// CARD-0374: a channel turn that dies on a retryable API error queues an API-error resume. The
/// resumed turn's answer belongs to the chat the dead turn owed — exactly once, never to another
/// chat — and a turn that is not that linked resume still answers nothing.
/// </summary>
public partial class ChannelReplyDurabilityTests
{
    private const string C0374Answer = "Dinner is at seven.";

    private static ApiErrorRecoverySettings C0374Settings(BridgeQueueHarness h) =>
        h.Provider.GetRequiredService<IOptions<SupervisionSettings>>().Value.ApiErrorRecovery;

    /// <summary>
    /// The X channel turn dies on a Transient 529 stub. Asserts the precondition every witness
    /// rests on: nothing was sent, the row is still owed, and a recovery row was adopted.
    /// </summary>
    private static async Task<Guid> C0374DieOnApiErrorAsync(BridgeQueueHarness h, string chatId, string prompt)
    {
        var messageId = await h.SeedChannelCorrelationAsync(prompt, $"telegram:{chatId}");
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, prompt);
        await h.InsertApiErrorStubAsync("API Error: 529 Overloaded", "server_error", 529);
        await h.Dispatcher.OnTurnEndAsync(h.SessionId, CancellationToken.None);
        await h.DrainOutboundAsync();

        h.Messaging.SentReplies.ShouldBeEmpty("precondition: the dead turn's withhold sent nothing");
        (await RowAsync(messageId)).ChannelReplySettledAt.ShouldBeNull("precondition: the row is still owed");
        await using var db = CreateContext();
        (await db.ApiErrorRecoveries.CountAsync(r => r.AgentSessionId == h.SessionId))
            .ShouldBe(1, "precondition: the death was adopted into a recovery row");
        return messageId;
    }

    [Test]
    [Arguments("transient")]
    [Arguments("task-marker")]
    [Arguments("wall")]
    public async Task C0374_An_api_error_resume_publishes_the_dead_turns_answer_once(string shape)
    {
        await using var h = await CreateHarnessAsync();
        var chatId = await h.BindChannelAsync();
        var messageId = await C0374DieOnApiErrorAsync(
            h, chatId, "[Telegram \"Family\" — Mike 12:00] what time is dinner");

        var settings = C0374Settings(h);
        var resume = shape switch
        {
            "transient" => settings.TransientPrompt,
            "task-marker" => "[antiphon-task:1a2b3c4d] " + settings.TransientPrompt,
            "wall" => settings.WallPrompt,
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
        };
        await h.InsertTurnAsync(resume, C0374Answer);
        await h.Dispatcher.OnTurnEndAsync(h.SessionId, CancellationToken.None);
        await h.DrainOutboundAsync();

        var reply = h.Messaging.SentReplies.ShouldHaveSingleItem("the resumed answer reaches the owed chat once");
        reply.ConversationId.ShouldBe(chatId);
        reply.Text.ShouldNotBeNull().ShouldContain(C0374Answer);
        (await RowAsync(messageId)).ChannelReplySettledAt.ShouldNotBeNull();
        (await h.Dispatcher.PendingCountAsync(h.SessionId)).ShouldBe(0);

        await Restarted(h).OnTurnEndAsync(h.SessionId, CancellationToken.None);
        await h.DrainOutboundAsync();
        h.Messaging.SentReplies.Count.ShouldBe(1, "a restart does not answer the resumed turn twice");

        await using var db = CreateContext();
        (await db.AgentIncidents.CountAsync(i =>
            i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.ChannelReplyLost)).ShouldBe(0);
    }

    [Test]
    public async Task C0374_A_second_resume_after_a_repeated_api_error_and_a_restart_still_publishes_once()
    {
        await using var h = await CreateHarnessAsync();
        var chatId = await h.BindChannelAsync();
        var messageId = await C0374DieOnApiErrorAsync(
            h, chatId, "[Telegram \"Family\" — Mike 12:05] what time is dinner");
        var resume = C0374Settings(h).TransientPrompt;

        // The first resume dies on its own API error.
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, resume);
        await h.InsertApiErrorStubAsync("API Error: 529 Overloaded", "server_error", 529);
        await Restarted(h).OnTurnEndAsync(h.SessionId, CancellationToken.None);
        await h.DrainOutboundAsync();

        h.Messaging.SentReplies.ShouldBeEmpty();
        (await RowAsync(messageId)).ChannelReplySettledAt.ShouldBeNull();
        await using (var db = CreateContext())
        {
            (await db.ApiErrorRecoveries.CountAsync(r => r.AgentSessionId == h.SessionId)).ShouldBe(2);
        }

        await h.InsertTurnAsync(resume, C0374Answer);
        await Restarted(h).OnTurnEndAsync(h.SessionId, CancellationToken.None);
        await h.DrainOutboundAsync();

        var reply = h.Messaging.SentReplies.ShouldHaveSingleItem("the second resume answers the chat once");
        reply.ConversationId.ShouldBe(chatId);
        reply.Text.ShouldNotBeNull().ShouldContain(C0374Answer);
        (await RowAsync(messageId)).ChannelReplySettledAt.ShouldNotBeNull();
    }

    [Test]
    public async Task C0374_A_resume_answers_only_the_chat_its_dead_turn_owed()
    {
        await using var h = await CreateHarnessAsync();
        var chatX = await h.BindChannelAsync();
        var chatY = await h.BindChannelAsync();
        var yId = await h.SeedChannelCorrelationAsync(
            "[Telegram \"Other\" — Ola 12:09] is the car booked", $"telegram:{chatY}");

        var xId = await C0374DieOnApiErrorAsync(
            h, chatX, "[Telegram \"Family\" — Mike 12:10] what time is dinner");
        await h.InsertTurnAsync(C0374Settings(h).TransientPrompt, C0374Answer);
        await h.Dispatcher.OnTurnEndAsync(h.SessionId, CancellationToken.None);
        await h.DrainOutboundAsync();

        h.Messaging.SentReplies.ShouldHaveSingleItem("exactly one reply in total")
            .ConversationId.ShouldBe(chatX);
        h.Messaging.SentReplies.ShouldNotContain(r => r.ConversationId == chatY);
        (await RowAsync(xId)).ChannelReplySettledAt.ShouldNotBeNull();
        (await RowAsync(yId)).ChannelReplySettledAt.ShouldBeNull("Y's question was never answered");
    }

    [Test]
    [Arguments("operator")]
    [Arguments("supervision")]
    [Arguments("not-adjacent")]
    [Arguments("settled")]
    public async Task C0374_A_turn_that_is_not_the_linked_resume_answers_nothing(string shape)
    {
        await using var h = await CreateHarnessAsync();
        var chatX = await h.BindChannelAsync();
        var resume = C0374Settings(h).TransientPrompt;

        if (shape == "settled")
        {
            // CARD-0360: a transport death settles X with one notice at withhold time.
            await StampGrokAsync(h.SessionId);
            var settledId = await h.SeedChannelCorrelationAsync(TransportPrompt, $"telegram:{chatX}");
            await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, TransportPrompt);
            await h.InsertTranscriptEntryAsync(
                TranscriptKinds.TurnEnd,
                TransportText,
                stopReason: TranscriptKinds.StopReasons.Error,
                isApiError: true,
                apiErrorClass: TranscriptKinds.ApiErrorClasses.Transport);
            await h.Dispatcher.OnTurnEndAsync(h.SessionId, CancellationToken.None);
            await h.DrainOutboundAsync();

            h.Messaging.SentReplies.ShouldHaveSingleItem("precondition: the transport notice")
                .ConversationId.ShouldBe(chatX);
            (await RowAsync(settledId)).ChannelReplySettledAt.ShouldNotBeNull("precondition: X is settled");
            await using (var db = CreateContext())
            {
                (await db.ApiErrorRecoveries.CountAsync(r => r.AgentSessionId == h.SessionId))
                    .ShouldBe(1, "precondition: the transport death was adopted");
            }

            // An unrelated owed chat keeps the dispatcher's open set non-empty.
            var chatY = await h.BindChannelAsync();
            var yId = await h.SeedChannelCorrelationAsync(
                "[Telegram \"Other\" — Ola 12:19] is the car booked", $"telegram:{chatY}");

            await h.InsertTurnAsync(resume, C0374Answer);
            await h.Dispatcher.OnTurnEndAsync(h.SessionId, CancellationToken.None);
            await h.DrainOutboundAsync();

            h.Messaging.SentReplies.Count(r => r.ConversationId == chatX)
                .ShouldBe(1, "the transport notice is the only message X is owed");
            h.Messaging.SentReplies.ShouldNotContain(r => r.ConversationId == chatY);
            (await RowAsync(yId)).ChannelReplySettledAt.ShouldBeNull();
            return;
        }

        var xId = await C0374DieOnApiErrorAsync(
            h, chatX, "[Telegram \"Family\" — Mike 12:20] what time is dinner");
        switch (shape)
        {
            case "operator":
                await h.InsertTurnAsync("what's the weather like", "Sunny all afternoon.");
                break;
            case "supervision":
                await h.InsertTurnAsync("Status check: report your progress.", "Still reading the logs.");
                break;
            case "not-adjacent":
                await h.InsertTurnAsync("what's the weather like", "Sunny all afternoon.");
                await h.Dispatcher.OnTurnEndAsync(h.SessionId, CancellationToken.None);
                await h.DrainOutboundAsync();
                await h.InsertTurnAsync(resume, C0374Answer);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(shape), shape, null);
        }

        await h.Dispatcher.OnTurnEndAsync(h.SessionId, CancellationToken.None);
        await h.DrainOutboundAsync();

        h.Messaging.SentReplies.ShouldNotContain(r => r.ConversationId == chatX);
        (await RowAsync(xId)).ChannelReplySettledAt.ShouldBeNull("the row stays owed for the TTL sweep");
    }

    private sealed record C0374Death(string Class, int? Status, string Text);

    private static readonly C0374Death C0374Overloaded = new("server_error", 529, "API Error: 529 Overloaded");

    /// <summary>
    /// One turn as the session's runner reports it: the prompt, then the answer or the API-error death.
    /// Grok dies on a lone TurnEnd (stop_reason error, IsApiError), a coordinator turn boundary
    /// (CARD-0281). Claude writes one record, so its AssistantText and TurnEnd share a uuid and a
    /// message id; its stop_sequence stub is not a boundary and is routed by the AssistantText action.
    /// </summary>
    private static async Task<SessionRunnerTranscriptEvent[]> C0374TurnAsync(
        BridgeQueueHarness h, string prompt, string? answer, C0374Death? death, bool claude = false)
    {
        var seq = await h.CurrentTranscriptMaxSequenceAsync();
        var opened = new SessionRunnerTranscriptEvent(h.SessionId, seq + 1, TranscriptKinds.UserPrompt,
            Guid.NewGuid().ToString("D"), null, h.Clock.GetUtcNow(), "user", prompt, null, null, null, null, null);
        if (claude)
        {
            var uuid = Guid.NewGuid().ToString("D");
            var messageId = Guid.NewGuid().ToString("D");
            bool? isApiError = death is null ? null : true;
            return
            [
                opened,
                new(h.SessionId, seq + 2, TranscriptKinds.AssistantText, uuid, null, null,
                    "assistant", death?.Text ?? answer, null, null, null, null, null, ApiCallId: messageId,
                    IsApiError: isApiError, ApiErrorClass: death?.Class, ApiErrorStatus: death?.Status),
                new(h.SessionId, seq + 3, TranscriptKinds.TurnEnd, uuid, null, null,
                    "assistant", null, null, null, null, null,
                    death is null ? TranscriptKinds.StopReasons.EndTurn : "stop_sequence", ApiCallId: messageId,
                    IsApiError: isApiError, ApiErrorClass: death?.Class, ApiErrorStatus: death?.Status),
            ];
        }
        if (death is not null)
            return
            [
                opened,
                new(h.SessionId, seq + 2, TranscriptKinds.TurnEnd, Guid.NewGuid().ToString("D"), null, null,
                    "assistant", death.Text, null, null, null, null, TranscriptKinds.StopReasons.Error,
                    IsApiError: true, ApiErrorClass: death.Class, ApiErrorStatus: death.Status),
            ];
        return
        [
            opened,
            new(h.SessionId, seq + 2, TranscriptKinds.AssistantText, Guid.NewGuid().ToString("D"), null, null,
                "assistant", answer, null, null, null, null, null),
            new(h.SessionId, seq + 3, TranscriptKinds.TurnEnd, Guid.NewGuid().ToString("D"), null, null,
                "assistant", null, null, null, null, null, TranscriptKinds.StopReasons.EndTurn),
        ];
    }

    /// <summary>The production action path: the runtime persists the batch, the coordinator routes it.</summary>
    private static async Task C0374DrainAsync(BridgeQueueHarness h)
    {
        await h.Provider.GetRequiredService<SessionRuntimeActionCoordinator>()
            .DrainPageAsync(h.SessionId, CancellationToken.None);
        await h.DrainOutboundAsync();
    }

    /// <summary>
    /// The due recovery rung fires through <c>FireOneAsync</c> and the real queue; the fake agent
    /// answers the typed resume with <paramref name="answer"/> or dies on <paramref name="death"/>.
    /// </summary>
    private static async Task C0374FireResumeAsync(
        BridgeQueueHarness h, string? answer, C0374Death? death, bool claude)
    {
        string? typed = null;
        h.Adapter.OnSubmitted = async submitted =>
        {
            typed = submitted;
            await h.Runtime.PersistTranscriptAsync(h.SessionId, await C0374TurnAsync(h, submitted, answer, death, claude));
        };
        await using (var db = CreateContext())
        {
            // Make the open rung due now instead of waiting out its one-minute interval.
            (await db.ApiErrorRecoveries
                .Where(r => r.AgentSessionId == h.SessionId && r.ResolvedAt == null && r.NextAttemptAt != null)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.NextAttemptAt, h.Now.AddMinutes(-1))))
                .ShouldBe(1, "precondition: exactly one open recovery rung");
        }

        await h.Provider.GetRequiredService<ApiErrorRecoveryService>().SweepAsync(CancellationToken.None);
        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        typed.ShouldNotBeNull("precondition: FireOneAsync enqueued a resume and the queue typed it");
        ApiErrorRecoveryService.IsResumePrompt(typed, C0374Settings(h)).ShouldBeTrue();
        await C0374DrainAsync(h);
    }

    [Test]
    [Arguments("answer")]
    [Arguments("transport")]
    [Arguments("auth")]
    [Arguments("unowned")]
    [Arguments("claude-answer")]
    [Arguments("claude-auth")]
    public async Task C0374_A_fired_resume_through_the_coordinator_settles_the_owed_chat_once(string shape)
    {
        var claude = shape.StartsWith("claude-", StringComparison.Ordinal);
        var next = claude ? shape["claude-".Length..] : shape;
        await using var h = await CreateHarnessAsync();
        var chatX = await h.BindChannelAsync();
        if (!claude)
            await StampGrokAsync(h.SessionId);
        await using (var kinds = CreateContext())
        {
            (await kinds.AgentSessions.Where(s => s.Id == h.SessionId).Select(s => s.AgentKind).SingleAsync())
                .ShouldBe(claude ? AgentKind.ClaudeCode : AgentKind.Grok);
        }
        const string prompt = "[Telegram \"Family\" — Mike 12:30] what time is dinner";
        var xId = await h.SeedChannelCorrelationAsync(prompt, $"telegram:{chatX}");

        // The channel turn dies on a Transient 529.
        await h.Runtime.PersistTranscriptAsync(
            h.SessionId, await C0374TurnAsync(h, prompt, null, C0374Overloaded, claude));
        await C0374DrainAsync(h);
        h.Messaging.SentReplies.ShouldBeEmpty("precondition: the dead turn's withhold sent nothing");
        (await RowAsync(xId)).ChannelReplySettledAt.ShouldBeNull("precondition: the row is still owed");
        await using (var adopted = CreateContext())
        {
            (await adopted.ApiErrorRecoveries.CountAsync(r => r.AgentSessionId == h.SessionId))
                .ShouldBe(1, "the coordinator's withhold adopted the death");
        }

        var transport = new C0374Death(TranscriptKinds.ApiErrorClasses.Transport, null, TransportText);
        if (next == "unowned")
        {
            // A turn that owns no row (an operator prompt) dies on a transport error: nothing to
            // withhold or notify, and the action must not fail on the empty list.
            await h.Runtime.PersistTranscriptAsync(h.SessionId,
                await C0374TurnAsync(h, "what's the weather like", null, transport));
            await C0374DrainAsync(h);
            h.Messaging.SentReplies.ShouldBeEmpty();
            (await RowAsync(xId)).ChannelReplySettledAt.ShouldBeNull("X is still owed");
            await using var actions = CreateContext();
            (await actions.SessionRuntimeActions.CountAsync(a => a.AgentSessionId == h.SessionId && a.FailureReason != null))
                .ShouldBe(0, "no action is retained as failed");
            return;
        }

        // The first resume dies too: on another 529, on a transport error, or on an auth error.
        var death = next switch
        {
            "answer" => C0374Overloaded,
            "transport" => transport,
            "auth" => new C0374Death("authentication_failed", null,
                "API Error: 401 {\"type\":\"authentication_error\",\"message\":\"OAuth token has expired.\"}"),
            _ => throw new ArgumentOutOfRangeException(nameof(next), next, null),
        };
        await C0374FireResumeAsync(h, null, death, claude);

        await using var db = CreateContext();
        if (next == "answer")
        {
            h.Messaging.SentReplies.ShouldBeEmpty("a retryable death of the resume keeps the row owed");
            (await RowAsync(xId)).ChannelReplySettledAt.ShouldBeNull();

            await C0374FireResumeAsync(h, C0374Answer, null, claude);
            var reply = h.Messaging.SentReplies.ShouldHaveSingleItem("the second resume answers the chat once");
            reply.ConversationId.ShouldBe(chatX);
            reply.Text.ShouldNotBeNull().ShouldContain(C0374Answer);
            (await RowAsync(xId)).ChannelReplySettledAt.ShouldNotBeNull();
            (await db.AgentIncidents.CountAsync(i =>
                i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.ChannelReplyLost)).ShouldBe(0);
            return;
        }

        // CARD-0360: the owed chat gets one accurate notice at once, and the row is settled.
        var notice = h.Messaging.SentReplies.ShouldHaveSingleItem("the resume's death sends the owed chat one notice now");
        notice.ConversationId.ShouldBe(chatX);
        notice.Text.ShouldNotBeNull().ShouldNotContain(C0374Answer);
        (await RowAsync(xId)).ChannelReplySettledAt.ShouldNotBeNull();
        (await db.AgentIncidents.Where(i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.ChannelReplyLost)
                .Select(i => i.FailureReason).ToListAsync())
            .ShouldHaveSingleItem().ShouldBe(next == "transport" ? "ProviderTransport" : "ProviderCapacity");

        if (next == "transport")
        {
            // A transport death stays on the Transient ladder, so a later resume still answers;
            // the settled row must not get that answer as a second message.
            await C0374FireResumeAsync(h, C0374Answer, null, claude);
        }
        else
        {
            // An auth death ends the ladder, so no rung fires; the resume text typed by hand still links.
            await h.Runtime.PersistTranscriptAsync(h.SessionId,
                await C0374TurnAsync(h, C0374Settings(h).TransientPrompt, C0374Answer, null, claude));
            await C0374DrainAsync(h);
        }

        h.Messaging.SentReplies.ShouldHaveSingleItem("the notice stays the only message the chat gets");

        (await db.AgentIncidents.CountAsync(i =>
            i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.ChannelReplyLost)).ShouldBe(1);
    }
}
