using System.Text;
using Antiphon.Server.Application.Settings;
using Confluent.Kafka;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #100: reads GitHub webhook events from a Kafka topic (<c>Review:Triggers:Kafka</c>) and hands each to the
/// dispatcher. The offset is committed only after the event is handled, so a crash redelivers (at least once); handlers
/// are idempotent. Off unless enabled; credentials come from config keys.
/// </summary>
public sealed class ReviewKafkaTriggerConsumer(
    IOptions<ReviewTriggerSettings> settings,
    IOptions<ReviewPollingSettings> polling,
    IConfiguration configuration,
    ReviewTriggerDispatcher dispatcher,
    ReviewTriggerHealth health,
    ILogger<ReviewKafkaTriggerConsumer> logger,
    IReviewTriggerActions? actions = null) : BackgroundService
{
    private const string MissingBroker = "Review:Triggers:Kafka needs BootstrapServers and Topic";

    /// <summary>CARD-2493: while the consumer is off or has no broker, how often it reads its settings again.</summary>
    internal static readonly TimeSpan SettingsRecheck = TimeSpan.FromSeconds(30);

    private volatile string? _catchUp;

    /// <summary>
    /// CARD-2493: Review:Triggers is live. The settings are read again before every connection and on every consume tick: turning the
    /// consumer on starts it within <see cref="SettingsRecheck"/>, turning it off stops it, and a change to anything the connection is
    /// built from (broker, topic, group, security, the SASL credentials behind their keys) reconnects it. The timing keys are read where
    /// they are used (<see cref="ReviewTriggerHealth"/>, <see cref="ReviewTriggerLedger"/>), so they never reconnect it.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        string? idle = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var kafka = settings.Value.Kafka;
            var reason = !kafka.Enabled ? "off"
                : string.IsNullOrWhiteSpace(kafka.BootstrapServers) || string.IsNullOrWhiteSpace(kafka.Topic) ? MissingBroker : null;
            if (reason is not null)
            {
                if (reason != idle && reason == MissingBroker)
                {
                    health.Stopped(MissingBroker);
                    logger.LogWarning("Review Kafka triggers are enabled but BootstrapServers or Topic is missing; polling stays at its interval");
                }
                idle = reason;
                try
                {
                    await Task.Delay(SettingsRecheck, health.Clock, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                continue;
            }

            idle = null;
            try
            {
                await ConsumeAsync(kafka, stoppingToken);
                // The settings changed under a running consumer: stopped here, reconnected (or idle) on the next turn.
                health.Stopped(null);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                health.Stopped(ex.Message);
                logger.LogWarning(ex, "The review Kafka trigger consumer stopped; it restarts in 30 seconds and polling covers the gap");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), health.Clock, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }

        health.Stopped(null);
    }

    /// <summary>
    /// CARD-2493: what one connection is built from: the client configuration (the SASL user and secret read through their keys)
    /// and the topic. Compared in memory only, never logged.
    /// </summary>
    internal string Connection(ReviewKafkaTriggerSettings kafka) =>
        string.Join('\n', Config(kafka).OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"))
        + "\ntopic=" + kafka.Topic.Trim();

    private async Task ConsumeAsync(ReviewKafkaTriggerSettings kafka, CancellationToken ct)
    {
        var connection = Connection(kafka);
        var topic = kafka.Topic.Trim();
        // GitHub #322: the consumed events whose work is still on the refresh workers; their offsets wait for it.
        var offsets = new ReviewKafkaOffsets();
        using var consumer = new ConsumerBuilder<string, string>(Config(kafka))
            .SetErrorHandler((_, e) => health.Error(e.Reason))
            .SetPartitionsAssignedHandler((c, partitions) => _catchUp ??= AgedOut(c, partitions))
            .SetPartitionsRevokedHandler((c, partitions) =>
            {
                try
                {
                    Commit(c, offsets, topic);
                }
                catch (KafkaException ex)
                {
                    logger.LogWarning("Review Kafka triggers: could not commit before the partitions were revoked ({Reason})", ex.Error.Reason);
                }
                // Whoever holds them now handles their uncommitted events again.
                offsets.Drop(partitions.Select(partition => partition.Partition.Value));
            })
            .Build();
        consumer.Subscribe(kafka.Topic.Trim());
        health.Started();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var current = settings.Value.Kafka;
                if (!current.Enabled || Connection(current) != connection)
                {
                    logger.LogInformation(current.Enabled
                        ? "Review Kafka triggers: the connection settings changed; the consumer reconnects"
                        : "Review Kafka triggers are off (Review:Triggers:Kafka:Enabled); the consumer stops");
                    return;
                }

                if (_catchUp is { } reason && actions is not null)
                {
                    _catchUp = null;
                    logger.LogWarning("Review Kafka triggers: {Reason}; running one full poll pass to catch up", reason);
                    await actions.PollAllAsync(ct);
                    health.CaughtUp(reason);
                }

                var result = consumer.Consume(TimeSpan.FromSeconds(1));
                if (result is null || result.IsPartitionEOF)
                {
                    Commit(consumer, offsets, topic);
                    health.Idle(Lag(consumer));
                    await Task.Yield();
                    continue;
                }

                await HandleRecordAsync(consumer, offsets, result, topic, current.Envelope, ct);
            }
        }
        finally
        {
            // GitHub #322: what finished is committed, so a reconnect replays only the events whose work did not.
            try
            {
                Commit(consumer, offsets, topic);
            }
            catch (KafkaException ex)
            {
                logger.LogWarning("Review Kafka triggers: could not commit finished events on stopping ({Reason})", ex.Error.Reason);
            }
            consumer.Close();
        }
    }

    internal async Task HandleRecordAsync(IConsumer<string, string> consumer, ReviewKafkaOffsets offsets,
        ConsumeResult<string, string> result, string topic, ReviewKafkaEnvelopeSettings envelope, CancellationToken ct)
    {
        // Without a saved offset, Latest could skip this assignment's first unfinished delivery on restart.
        // Save N before admission. Commit(result) would acknowledge it by saving N + 1.
        if (!offsets.HasPartition(result.Partition.Value))
            consumer.Commit([result.TopicPartitionOffset]);

        var timestamp = result.Message.Timestamp.Type == TimestampType.NotAvailable
            ? (DateTime?)null : result.Message.Timestamp.UtcDateTime;
        health.Consumed(timestamp, Lag(consumer));
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (result.Message.Headers is { } sourceHeaders)
        {
            foreach (var header in sourceHeaders)
            {
                if (header.GetValueBytes() is { } bytes)
                    headers[header.Key] = Encoding.UTF8.GetString(bytes);
            }
        }
        var (evt, error) = ReviewWebhookEvents.Decode(result.Message.Key, headers, result.Message.Value, envelope, out var partial);
        var work = Task.CompletedTask;
        if (evt is null)
        {
            await dispatcher.DecodeFailedAsync(error ?? "decode failed", partial, ct);
        }
        else
        {
            // GitHub #322: the event's PR work goes to the refresh workers; its offset is committed once that work is done.
            var receipt = new ReviewTriggerReceipt();
            using (receipt.Enter())
                await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, polling.Value.Prefix), ct,
                    evt with { ProducedAt = timestamp });
            work = receipt.Completion;
        }

        offsets.Add(result.Partition.Value, result.Offset.Value, work);
        Commit(consumer, offsets, topic);
        // Back-pressure: past this many uncommitted events the consumer waits for the oldest one's work.
        if (offsets.Uncommitted >= MaxUncommittedEvents && offsets.Oldest() is { } oldest)
            await oldest.WaitAsync(ct);
    }

    /// <summary>GitHub #322: events consumed whose work is not done yet, at most, before the consumer waits.</summary>
    internal const int MaxUncommittedEvents = 10_000;

    /// <summary>GitHub #322: commits each partition past its consumed events whose work is done.</summary>
    private static void Commit(IConsumer<string, string> consumer, ReviewKafkaOffsets offsets, string topic)
    {
        var ready = offsets.Committable();
        if (ready.Count > 0)
            consumer.Commit(ready.Select(item => new TopicPartitionOffset(topic, new Partition(item.Partition), new Offset(item.Next))));
    }

    /// <summary>Messages waiting across the assigned partitions (high watermark minus position), from cached watermarks.</summary>
    private long Lag(IConsumer<string, string> consumer)
    {
        var perPartition = new Dictionary<int, long>();
        var assignment = consumer.Assignment;
        health.Assignment(assignment.Count);
        foreach (var partition in assignment)
        {
            var watermarks = consumer.GetWatermarkOffsets(partition);
            var position = consumer.Position(partition);
            if (watermarks.High.Value >= 0 && position.Value >= 0)
                perPartition[partition.Partition.Value] = Math.Max(0, watermarks.High.Value - position.Value);
        }

        health.PartitionLag(perPartition);
        return perPartition.Values.Sum();
    }

    /// <summary>
    /// GitHub #100: why a catch-up poll is needed, or null: a partition whose committed offset is older than the topic's
    /// oldest message lost events to retention while Antiphon was away.
    /// </summary>
    private string? AgedOut(IConsumer<string, string> consumer, IReadOnlyList<TopicPartition> partitions)
    {
        try
        {
            return AgedOut(consumer.Committed(partitions, TimeSpan.FromSeconds(10)),
                partition => consumer.QueryWatermarkOffsets(partition, TimeSpan.FromSeconds(10)));
        }
        catch (KafkaException ex)
        {
            return $"the committed offsets could not be read ({ex.Error.Reason})";
        }
    }

    /// <summary>The catch-up decision over committed offsets and each partition's watermarks; a partition never committed is skipped.</summary>
    internal static string? AgedOut(IEnumerable<TopicPartitionOffset> committed, Func<TopicPartition, WatermarkOffsets> watermarksOf)
    {
        foreach (var offset in committed)
        {
            if (offset.Offset == Offset.Unset)
                continue;
            var watermarks = watermarksOf(offset.TopicPartition);
            if (offset.Offset.Value < watermarks.Low.Value)
                return $"the committed offset {offset.Offset.Value} on partition {offset.Partition.Value} aged out (oldest kept is {watermarks.Low.Value})";
        }

        return null;
    }

    private ConsumerConfig Config(ReviewKafkaTriggerSettings kafka)
    {
        var config = new ConsumerConfig
        {
            BootstrapServers = kafka.BootstrapServers,
            GroupId = kafka.GroupId,
            EnableAutoCommit = false,
            AutoOffsetReset = Enum.TryParse<AutoOffsetReset>(kafka.AutoOffsetReset, true, out var reset) ? reset : AutoOffsetReset.Latest,
            SecurityProtocol = Enum.TryParse<SecurityProtocol>(kafka.SecurityProtocol, true, out var protocol) ? protocol : SecurityProtocol.Plaintext,
            FetchMaxBytes = Math.Max(kafka.MaxMessageBytes, 1024 * 1024),
            MaxPartitionFetchBytes = Math.Max(kafka.MaxMessageBytes, 1024 * 1024),
            EnablePartitionEof = true,
        };
        if (kafka.SaslMechanism is { Length: > 0 } mechanism && Enum.TryParse<SaslMechanism>(mechanism, true, out var sasl))
            config.SaslMechanism = sasl;
        if (kafka.SaslUsernameConfigKey is { Length: > 0 } userKey)
            config.SaslUsername = configuration[userKey];
        if (kafka.SaslSecretConfigKey is { Length: > 0 } secretKey)
            config.SaslPassword = configuration[secretKey];
        if (kafka.SslCaLocation is { Length: > 0 } ca)
            config.SslCaLocation = ca;
        return config;
    }
}
