using System.Diagnostics;
using Antiphon.Messaging.Telegram;
using Antiphon.Messaging.Tests.FakeTelegram;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Messaging.Tests;

/// <summary>
/// Hardening tests for the long-poll integration, driven via <see cref="FakeTelegramServer"/> fault injection:
/// the adapter must back off (not tight-loop) on getUpdates errors, honor <c>retry_after</c>, recover after
/// transient faults, and retry transient outbound failures while failing fast on permanent (4xx) ones.
/// </summary>
public sealed class TelegramResilienceTests
{
    private static TelegramSettings Settings(FakeTelegramServer fake, int errorBackoffSeconds = 0, int sendRetries = 2) => new()
    {
        ApiBaseUrl = fake.BaseUrl,
        BotToken = fake.BotToken,
        BotUsername = "school_revision_bot",
        LongPollTimeoutSeconds = 0,
        ErrorBackoffSeconds = errorBackoffSeconds,   // 0 → fast recovery in tests; retry_after still honored
        SendRetryAttempts = sendRetries,
    };

    private static TelegramChannelAdapter Adapter(
        FakeTelegramServer fake, TelegramSettings settings, HttpMessageHandler? handler = null) =>
        new(
            handler is not null ? new HttpClient(handler) : new HttpClient(),
            settings,
            NullLogger<TelegramChannelAdapter>.Instance);

    private static async Task<ChannelMessage?> FirstMessageAsync(TelegramChannelAdapter adapter)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await foreach (var msg in adapter.ReceiveAsync(cts.Token))
            return msg;
        return null;
    }

    // ---- receive ----

    [Test]
    public async Task Receive_backs_off_and_recovers_after_409_conflict()
    {
        await using var fake = new FakeTelegramServer();
        await fake.StartAsync();
        fake.EnqueueGetUpdatesConflict();
        fake.EnqueueTextMessage(chatId: 100, fromId: 100, text: "after conflict");

        var msg = await FirstMessageAsync(Adapter(fake, Settings(fake)));

        msg.ShouldNotBeNull();
        msg!.Text.ShouldBe("after conflict");
        fake.GetUpdatesCalls.ShouldBeGreaterThanOrEqualTo(2);   // it retried past the 409 rather than giving up
    }

    [Test]
    public async Task Receive_recovers_after_5xx_non_json_body()
    {
        await using var fake = new FakeTelegramServer();
        await fake.StartAsync();
        fake.EnqueueGetUpdatesServerError();
        fake.EnqueueTextMessage(chatId: 101, fromId: 101, text: "after 5xx");

        var msg = await FirstMessageAsync(Adapter(fake, Settings(fake)));

        msg.ShouldNotBeNull();
        msg!.Text.ShouldBe("after 5xx");
    }

    [Test]
    public async Task Receive_honors_retry_after_on_429()
    {
        await using var fake = new FakeTelegramServer();
        await fake.StartAsync();
        fake.EnqueueGetUpdatesRateLimit(retryAfterSeconds: 1);
        fake.EnqueueTextMessage(chatId: 102, fromId: 102, text: "after 429");

        var sw = Stopwatch.StartNew();
        var msg = await FirstMessageAsync(Adapter(fake, Settings(fake, errorBackoffSeconds: 0)));
        sw.Stop();

        msg.ShouldNotBeNull();
        msg!.Text.ShouldBe("after 429");
        sw.Elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(900));   // waited ~retry_after, not a tight loop
    }

    // The silent-ingress-death incident (2026-07-31, AZ Care): a stalled getUpdates connection
    // trips HttpClient.Timeout, which throws TaskCanceledException — an OperationCanceledException
    // with the ambient token NOT cancelled. Treating that as shutdown ended the receive stream
    // forever with zero log output; the gateway ran on deaf for 19 hours.
    [Test]
    public async Task Receive_survives_an_http_client_timeout_and_keeps_polling()
    {
        await using var fake = new FakeTelegramServer();
        await fake.StartAsync();
        fake.EnqueueGetUpdatesHang(TimeSpan.FromSeconds(5));   // stalls until the client times it out
        fake.EnqueueTextMessage(chatId: 103, fromId: 103, text: "after timeout");
        var clientTimeout = new TimeOutFirstRequestHandler("/getUpdates", () => fake.GetUpdatesCalls >= 1);

        var adapter = Adapter(fake, Settings(fake), clientTimeout);
        var msg = await FirstMessageAsync(adapter);

        clientTimeout.TimedOut.ShouldBeTrue("the first poll must end in a client timeout");
        msg.ShouldNotBeNull();   // the stream must keep polling past the timeout, not silently end
        msg!.Text.ShouldBe("after timeout");
        fake.GetUpdatesCalls.ShouldBeGreaterThanOrEqualTo(2);
    }

    // ---- send ----

    [Test]
    public async Task Send_retries_after_an_http_client_timeout()
    {
        await using var fake = new FakeTelegramServer();
        await fake.StartAsync();
        fake.EnqueueSendHang(TimeSpan.FromSeconds(5));   // first send stalls until the client times it out
        // A busy computer: the retry's answer is slow too (slower than the old 500 ms real client timeout)
        // and must not count as a second timeout.
        fake.EnqueueSendHang(TimeSpan.FromMilliseconds(1500));
        var clientTimeout = new TimeOutFirstRequestHandler("/sendMessage", () => fake.SendCalls >= 1);

        var adapter = Adapter(fake, Settings(fake), clientTimeout);
        var result = await adapter.SendAsync(
            new ChannelReply { Channel = "telegram", ConversationId = "100", Text = "timeout retry" },
            CancellationToken.None);

        clientTimeout.TimedOut.ShouldBeTrue("the first send must end in a client timeout");
        result.Ok.ShouldBeTrue();   // a send timeout is transient — retried, not rethrown as a cancellation
        fake.SendCalls.ShouldBe(2, "exactly one retry after a client timeout");
    }

    [Test]
    public async Task Send_retries_on_429_then_succeeds()
    {
        await using var fake = new FakeTelegramServer();
        await fake.StartAsync();
        fake.EnqueueSendRateLimit(retryAfterSeconds: 0);   // transient; retried immediately

        var result = await Adapter(fake, Settings(fake)).SendAsync(
            new ChannelReply { Channel = "telegram", ConversationId = "100", Text = "retry me" }, CancellationToken.None);

        result.Ok.ShouldBeTrue();
        fake.SendCalls.ShouldBe(2);
        fake.SentMessages.ShouldHaveSingleItem().Text.ShouldBe("retry me");
    }

    [Test]
    public async Task Send_recovers_after_5xx_non_json_body()
    {
        await using var fake = new FakeTelegramServer();
        await fake.StartAsync();
        fake.EnqueueSendServerError();

        var result = await Adapter(fake, Settings(fake)).SendAsync(
            new ChannelReply { Channel = "telegram", ConversationId = "100", Text = "ok eventually" }, CancellationToken.None);

        result.Ok.ShouldBeTrue();
        fake.SendCalls.ShouldBe(2);
    }

    [Test]
    public async Task Send_fails_fast_on_400_bad_request()
    {
        await using var fake = new FakeTelegramServer();
        await fake.StartAsync();
        fake.EnqueueSendBadRequest();

        var result = await Adapter(fake, Settings(fake)).SendAsync(
            new ChannelReply { Channel = "telegram", ConversationId = "100", Text = "nope" }, CancellationToken.None);

        result.Ok.ShouldBeFalse();
        fake.SendCalls.ShouldBe(1);   // 4xx is permanent — no retry
    }
}
