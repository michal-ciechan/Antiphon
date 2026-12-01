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
    ILogger<ReviewKafkaTriggerConsumer> logger) : BackgroundService
{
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
            .Build();
        consumer.Subscribe(kafka.Topic.Trim());
        health.Started();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var result = consumer.Consume(TimeSpan.FromSeconds(1));
                if (result is null || result.IsPartitionEOF)
                {
                    health.Idle(Lag(consumer));
                    await Task.Yield();
                    continue;
                }

                var headers = result.Message.Headers?.ToDictionary(h => h.Key, h => Encoding.UTF8.GetString(h.GetValueBytes()), StringComparer.OrdinalIgnoreCase)
                    ?? [];
                var (evt, error) = ReviewWebhookEvents.Decode(result.Message.Key, headers, result.Message.Value, kafka.Envelope);
                if (evt is null)
                    health.DecodeFailed(error ?? "unknown");
                else
                    await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, polling.Value.Prefix), ct);

                consumer.Commit(result);
                health.Consumed(result.Message.Timestamp.UtcDateTime, Lag(consumer));
            }
        }
        finally
        {
            consumer.Close();
        }
    }

    /// <summary>Messages waiting across the assigned partitions (high watermark minus position), from cached watermarks.</summary>
    private static long Lag(IConsumer<string, string> consumer)
    {
        long lag = 0;
        foreach (var partition in consumer.Assignment)
        {
            var watermarks = consumer.GetWatermarkOffsets(partition);
            var position = consumer.Position(partition);
            if (watermarks.High.Value >= 0 && position.Value >= 0)
                lag += Math.Max(0, watermarks.High.Value - position.Value);
        }

        return lag;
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
