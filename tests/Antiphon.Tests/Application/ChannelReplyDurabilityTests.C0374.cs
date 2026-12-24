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
}
