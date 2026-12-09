using System.Text.Json;
using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Messaging.Gateway;

/// <summary>
/// Consumes the outbound topic and dispatches each reply through the matching channel adapter. Contract v1.1 (GitHub #183 phase 4):
/// with a gateway id and a producer, every ask message it posts or edits is reported back on the inbound topic as a delivery receipt
/// (<see cref="ChannelDeliveryReceipt"/>), signed like any inbound message, so Antiphon learns the message id of each copy.
/// </summary>
public sealed class GatewayOutboundService(
    IEnumerable<IChannelAdapter> adapters,
    IOptions<AntiphonGatewayOptions> options,
    ILogger<GatewayOutboundService> logger) : BackgroundService
{
    private static readonly JsonElement EmptyRaw = JsonDocument.Parse("{}").RootElement.Clone();
    private readonly AntiphonGatewayOptions _options = options.Value;
    private readonly Dictionary<string, IChannelAdapter> _byChannel =
        adapters.ToDictionary(a => a.Channel, StringComparer.OrdinalIgnoreCase);
    private IProducer<string, string>? _receipts;

    /// <summary>The same, reporting delivery receipts through <paramref name="receiptProducer"/> (the gateway's inbound producer).</summary>
    public GatewayOutboundService(
        IEnumerable<IChannelAdapter> adapters,
        IOptions<AntiphonGatewayOptions> options,
        ILogger<GatewayOutboundService> logger,
        IProducer<string, string>? receiptProducer)
        : this(adapters, options, logger)
    {
        _receipts = receiptProducer;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Run(() => ConsumeLoopAsync(stoppingToken), stoppingToken);

    private async Task ConsumeLoopAsync(CancellationToken ct)
    {
        if (!Enum.TryParse<AutoOffsetReset>(_options.AutoOffsetReset, ignoreCase: true, out var offsetReset))
        {
            throw new InvalidOperationException(
                $"AntiphonGateway:AutoOffsetReset '{_options.AutoOffsetReset}' is not a valid {nameof(AutoOffsetReset)} value.");
        }

        var config = new ConsumerConfig
        {
            BootstrapServers = _options.BootstrapServers,
            GroupId = $"{_options.ConsumerGroup}-outbound",
            AutoOffsetReset = offsetReset,
            EnableAutoCommit = true,
            // Attachment-bearing replies can be up to the bus cap (20 MB); the per-partition
            // fetch default (1 MB) would stall on them.
            MaxPartitionFetchBytes = _options.MaxMessageBytes,
            FetchMaxBytes = Math.Max(_options.MaxMessageBytes, 50 * 1024 * 1024),
        };

        using var consumer = new ConsumerBuilder<string, string>(config).Build();
        consumer.Subscribe(_options.ResolveOutboundTopic());
        logger.LogInformation("[outbound] consuming {Topic}", _options.ResolveOutboundTopic());

        try
        {
            while (!ct.IsCancellationRequested)
            {
                ConsumeResult<string, string>? result;
                try
                {
                    result = consumer.Consume(TimeSpan.FromMilliseconds(500));
                }
                catch (ConsumeException ex)
                {
                    logger.LogWarning(ex, "[outbound] consume error");
                    continue;
                }

                if (result?.Message?.Value is null)
                    continue;

                ChannelReply? reply;
                try
                {
                    reply = JsonSerializer.Deserialize<ChannelReply>(result.Message.Value, MessagingJson.Options);
                }
                catch (JsonException ex)
                {
                    logger.LogWarning(ex, "[outbound] could not parse reply, skipping");
                    continue;
                }

                if (reply is null)
                    continue;

                await DispatchAsync(reply, ct);
            }
        }
        finally
        {
            consumer.Close();
        }
    }

    internal async Task DispatchAsync(ChannelReply reply, CancellationToken ct)
    {
        if (!_byChannel.TryGetValue(reply.Channel, out var adapter))
        {
            logger.LogWarning("[outbound] no adapter registered for channel {Channel}", reply.Channel);
            return;
        }

        var send = await adapter.SendAsync(reply, ct);
        if (send.Ok)
            logger.LogInformation("[outbound] sent via {Channel} -> {MessageId}", reply.Channel, send.ChannelMessageId);
        else
            logger.LogError("[outbound] send failed via {Channel}: {Error}", reply.Channel, send.Error);
        if (send.Ok && reply.Ask is { } ask && send.ChannelMessageId is { Length: > 0 } posted)
            await ReportReceiptAsync(reply, ask, posted, ct);
    }

    /// <summary>Contract v1.1: the delivery receipt of an ask's message, on the inbound topic. A failure is logged, never thrown.</summary>
    private async Task ReportReceiptAsync(ChannelReply reply, AskReference ask, string posted, CancellationToken ct)
    {
        if (_receipts is null || string.IsNullOrWhiteSpace(_options.GatewayId))
            return;
        var conversation = reply.ConversationId ?? reply.ReplyHandle ?? "";
        var receipt = ChannelSignature.Stamp(new ChannelMessage
        {
            Id = Guid.NewGuid().ToString("N"),
            Channel = reply.Channel,
            ChannelMessageId = $"receipt:{ask.Id}:{ask.Version}:{posted}",
            Conversation = new Conversation { Id = conversation, Kind = ConversationKind.Direct },
            Author = new Participant { Id = _options.GatewayId, DisplayName = "Antiphon gateway", IsSelf = true },
            Timestamp = DateTimeOffset.UtcNow,
            ReplyHandle = reply.ReplyHandle ?? conversation,
            Raw = EmptyRaw,
            Sender = new VerifiedSender { ProviderUserId = _options.GatewayId, DisplayName = "Antiphon gateway" },
            Receipt = new ChannelDeliveryReceipt { AskId = ask.Id, Version = ask.Version, ChannelMessageId = posted },
        }, _options.GatewayId, _options.SigningSecret);
        try
        {
            await _receipts.ProduceAsync(_options.ResolveInboundTopic(),
                new Message<string, string> { Key = conversation, Value = JsonSerializer.Serialize(receipt, MessagingJson.Options) }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "[outbound] the delivery receipt for ask {AskId} on {Channel} could not be published", ask.Id, reply.Channel);
        }
    }
}
