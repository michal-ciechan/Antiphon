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
    private volatile string? _catchUp;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var kafka = settings.Value.Kafka;
        if (!kafka.Enabled)
            return;
        if (string.IsNullOrWhiteSpace(kafka.BootstrapServers) || string.IsNullOrWhiteSpace(kafka.Topic))
        {
            health.Stopped("Review:Triggers:Kafka needs BootstrapServers and Topic");
            logger.LogWarning("Review Kafka triggers are enabled but BootstrapServers or Topic is missing; polling stays at its interval");
            return;
        }

        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ConsumeAsync(kafka, stoppingToken);
            }
            catch (ReviewPoller.RefreshAdmissionClosedException)
            {
                // The poller has stopped accepting work. Kafka can redeliver the uncommitted message after restart.
                break;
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
                    await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        health.Stopped(null);
    }

    private async Task ConsumeAsync(ReviewKafkaTriggerSettings kafka, CancellationToken ct)
    {
        using var consumer = new ConsumerBuilder<string, string>(Config(kafka))
            .SetErrorHandler((_, e) => health.Error(e.Reason))
            .SetPartitionsAssignedHandler((c, partitions) => _catchUp ??= AgedOut(c, partitions))
            .Build();
        consumer.Subscribe(kafka.Topic.Trim());
        health.Started();
        try
        {
            while (!ct.IsCancellationRequested)
            {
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
                    health.Idle(Lag(consumer));
                    await Task.Yield();
                    continue;
                }

                var timestamp = result.Message.Timestamp.Type == TimestampType.NotAvailable
                    ? (DateTime?)null : result.Message.Timestamp.UtcDateTime;
                health.Consumed(timestamp, Lag(consumer));
                await HandleMessageAsync(result.Message, kafka.Envelope, timestamp, () => consumer.Commit(result), ct);
            }
        }
        finally
        {
            consumer.Close();
        }
    }

    internal async Task HandleMessageAsync(Message<string, string> message, ReviewKafkaEnvelopeSettings envelope,
        DateTime? timestamp, Action commit, CancellationToken ct)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (message.Headers is { } sourceHeaders)
        {
            foreach (var header in sourceHeaders)
            {
                if (header.GetValueBytes() is { } bytes)
                    headers[header.Key] = Encoding.UTF8.GetString(bytes);
            }
        }
        var (evt, error) = ReviewWebhookEvents.Decode(message.Key, headers, message.Value, envelope, out var partial);
        if (evt is null)
        {
            await dispatcher.DecodeFailedAsync(error ?? "decode failed", partial, ct);
        }
        else
        {
            await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, polling.Value.Prefix), ct,
                evt with { ProducedAt = timestamp });
        }

        commit();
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
