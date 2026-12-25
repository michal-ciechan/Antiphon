using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #225: the ask half of <c>channels.inbound</c> for a host that runs no agent channel bridge (review-only mode, or
/// <c>ChannelBridge:Enabled</c> false). Every message goes to <see cref="AskChatService.HandleInboundAsync"/>: <c>/link</c>, a button
/// press or typed command on an ask, a gateway's delivery receipt. The offset is committed after it returns. Anything that is not ask
/// traffic is acknowledged and dropped: no <c>ChatChannel</c> upsert, no <c>ChannelInbound</c> journal row, no agent routing and no
/// wake worker. The trust rules are the asks' own (the <c>Asks:Chat:Gateways</c> allowlist, the HMAC signature, the linked account, the
/// UI-only and spend limits, receipt de-duplication by provider message id).
/// <para>
/// Hosted when <c>Asks:Chat:Inbound:Enabled</c> (default on), <c>Asks:Enabled</c> and <c>Asks:Chat:Enabled</c> are on and the channel
/// bridge, which reads the same topic and passes ask traffic on itself, does not run (in review-only mode it never runs). Messaging off
/// removes it with the other broker services. It reads with its own consumer group (<see cref="ConsumerGroupSuffix"/>), so on a full host
/// with the bridge off it never commits the bridge's offsets: agent messages stay on the topic for a bridge turned on later, and ask
/// traffic read twice is ignored by the receipts' de-duplication.
/// </para>
/// </summary>
public sealed class AskInboundHostedService(
    [FromKeyedServices(AskInboundHostedService.ConsumerKey)] IAntiphonMessagingConsumer consumer,
    IServiceScopeFactory scopes,
    Microsoft.Extensions.Options.IOptions<AskSettings> settings,
    TimeProvider time,
    ILogger<AskInboundHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan ConsumeRetryBackoff = TimeSpan.FromSeconds(15);

    /// <summary>The DI key of this consumer's own <see cref="IAntiphonMessagingConsumer"/>.</summary>
    public const string ConsumerKey = "asks-inbound";

    /// <summary>Appended to <c>AntiphonMessaging:ConsumerGroup</c> for this consumer's group.</summary>
    public const string ConsumerGroupSuffix = "-asks";

    /// <summary>Whether a host with this configuration reads ask traffic itself (the channel bridge does not run, the switches are on).</summary>
    public static bool ShouldHost(IConfiguration configuration, bool bridgeRuns) =>
        !bridgeRuns
        && configuration.GetValue($"{AskSettings.Section}:Enabled", true)
        && configuration.GetValue($"{AskSettings.Section}:Chat:Enabled", true)
        && configuration.GetValue($"{AskSettings.Section}:Chat:Inbound:Enabled", true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var asks = settings.Value;
        if (!asks.Enabled || !asks.Chat.Enabled || !asks.Chat.Inbound.Enabled)
        {
            logger.LogInformation("Ask inbound consumer not started: Asks:Enabled, Asks:Chat:Enabled or Asks:Chat:Inbound:Enabled is off");
            return;
        }

        logger.LogInformation("Ask inbound consumer started: reading ask traffic from the inbound channel topic (no channel bridge)");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await foreach (var delivery in consumer.ConsumeDeliveriesAsync(stoppingToken))
                {
                    if (delivery.Message is not { } message)
                    {
                        logger.LogWarning("Discarding malformed inbound broker record: {Diagnostic}", delivery.Diagnostic);
                        await delivery.AcknowledgeAsync($"malformed:{delivery.Diagnostic}", stoppingToken);
                        continue;
                    }

                    var handled = await HandleAsync(message, stoppingToken);
                    await delivery.AcknowledgeAsync(handled ? "ask" : "ignored", stoppingToken);
                }

                return; // The stream completed (only fakes do this).
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Ask inbound consume loop failed; retrying in {Backoff}s", ConsumeRetryBackoff.TotalSeconds);
                try { await Task.Delay(ConsumeRetryBackoff, time, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            }
        }
    }

    /// <summary>Passes one message to the asks; true when it was ask traffic (handled or dropped by the asks' trust rules).</summary>
    internal async Task<bool> HandleAsync(ChannelMessage message, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var handled = await scope.ServiceProvider.GetRequiredService<AskChatService>().HandleInboundAsync(message, ct);
        if (!handled)
            logger.LogDebug("Dropped {Provider} message {MessageId} in conversation {Conversation}: not ask traffic (no channel bridge on this host)",
                message.Channel, message.ChannelMessageId, message.Conversation.Id);
        return handled;
    }
}
