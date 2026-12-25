using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Confluent.Kafka;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Review;

internal sealed class ReviewKafkaEventPublisher(
    IServiceScopeFactory scopes,
    IOptions<ReviewKafkaEventSettings> options,
    IConfiguration configuration,
    ILogger<ReviewKafkaEventPublisher> logger,
    IReviewEventMessagePack? messagePack = null,
    IOptions<AskSettings>? askSettings = null) : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const string MeterName = "Antiphon.Review.Outbox";
    private ReviewOutboxStats _stats = new(0, 0, null);
    private const string Schema = "antiphon.review.v1";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled)
            return;

        using var meter = new Meter(MeterName);
        var publishFailures = meter.CreateCounter<long>("review.outbox.publish_failures");
        meter.CreateObservableGauge("review.outbox.pending", () => Volatile.Read(ref _stats).Pending);
        meter.CreateObservableGauge("review.outbox.dead_letters", () => Volatile.Read(ref _stats).DeadLetters);
        meter.CreateObservableGauge("review.outbox.oldest_unpublished_age",
            () => Volatile.Read(ref _stats).OldestUnpublished is { } oldest
                ? Math.Max(0, (DateTime.UtcNow - oldest).TotalSeconds) : 0d, "s");

        using var producer = new ProducerBuilder<string, byte[]>(new ProducerConfig
        {
            BootstrapServers = settings.BootstrapServers,
            ClientId = settings.ClientId,
            SecurityProtocol = settings.SecurityProtocol,
            SaslMechanism = settings.SaslMechanism,
            SaslUsername = ReadSetting(settings.SaslUsernameConfigKey),
            SaslPassword = ReadSetting(settings.SaslSecretConfigKey),
            SslCaLocation = settings.SslCaLocation,
            EnableIdempotence = true,
            MessageTimeoutMs = 10000,
        }).Build();

        var failures = 0;
        var nextMaintenance = DateTime.MinValue;
        var nextMetrics = DateTime.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var outbox = scope.ServiceProvider.GetRequiredService<IReviewOutboxDispatcher>();
                var now = DateTime.UtcNow;
                if (now >= nextMaintenance)
                {
                    var pruned = await outbox.PruneAsync(now.AddDays(-settings.RetentionDays), stoppingToken);
                    nextMaintenance = pruned == 0 ? now.AddMinutes(10) : now.AddSeconds(2);
                }
                if (now >= nextMetrics)
                {
                    Volatile.Write(ref _stats, await outbox.GetStatsAsync(stoppingToken));
                    nextMetrics = now.AddSeconds(10);
                }

                var processed = await outbox.DispatchNextAsync((row, token) => PublishAsync(producer, settings, messagePack, row, token, askSettings?.Value.Topic),
                    settings.MaxPublishAttempts, () => publishFailures.Add(1), stoppingToken);
                failures = 0;
                if (!processed)
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                failures = Math.Min(failures + 1, 6);
                // Provider exceptions may contain configuration or connection details.
                logger.LogWarning("Review event dispatch failed ({ErrorType}); the pending event will be retried", ex.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(1 << failures), stoppingToken);
            }
        }
    }

    private string? ReadSetting(string? key) => string.IsNullOrWhiteSpace(key) ? null : configuration[key];

    internal static async Task PublishAsync(
        IProducer<string, byte[]> producer, ReviewKafkaEventSettings settings, IReviewEventMessagePack? messagePack, ReviewOutboxMessage row, CancellationToken ct,
        AskTopicSettings? asks = null)
    {
        // GitHub #183 phase 4: an ask's events also go to the integrator topic, whatever the review topic's filters.
        if (asks is { Enabled: true } && !string.IsNullOrWhiteSpace(asks.Name) && AskTopicMessage.IsAskEvent(row.Type))
        {
            try
            {
                await producer.ProduceAsync(asks.Name, AskTopicMessage.Build(row), ct);
            }
            catch (ProduceException<string, byte[]> ex)
            {
                throw new ReviewOutboxPublishException(ex.Error.Code.ToString());
            }
        }

        var repo = row.Repo;
        if ((settings.EventTypes.Length == 0 || settings.EventTypes.Contains(row.Type, StringComparer.Ordinal))
            && (settings.Repos.Length == 0 || settings.Repos.Contains(repo, StringComparer.OrdinalIgnoreCase)))
        {
            using var payload = JsonDocument.Parse(row.Data);
            var topic = settings.TopicFor(row.Type);
            var codec = settings.UsesMessagePackFor(topic)
                ? messagePack ?? throw new ReviewOutboxPublishException("missing_messagepack_codec")
                : null;
            var contentType = codec is null ? ReviewEventWire.JsonContentType : ReviewEventWire.MessagePackContentType;
            var message = new Message<string, byte[]>
            {
                Key = row.PartitionKey ?? row.RunId.ToString(),
                Headers = new Headers
                {
                    { "content-type", Encoding.UTF8.GetBytes(contentType) },
                    { "ce_type", Encoding.UTF8.GetBytes(row.Type) },
                    { "ce_id", Encoding.UTF8.GetBytes(row.Id.ToString()) },
                    { "schema_version", Encoding.UTF8.GetBytes("1") },
                    { "repo", Encoding.UTF8.GetBytes(repo ?? "") },
                    { "pr", Encoding.UTF8.GetBytes(row.PrNumber?.ToString(CultureInfo.InvariantCulture) ?? "") },
                },
                Value = ReviewEventWire.Encode(JsonSerializer.Serialize(new
                {
                    specversion = "1.0",
                    id = row.Id,
                    source = "/antiphon/review",
                    type = row.Type,
                    time = row.OccurredAt,
                    subject = row.PartitionKey ?? row.RunId.ToString(),
                    datacontenttype = contentType,
                    dataschema = $"urn:{Schema}",
                    data = new { repo, pr = row.PrNumber, url = row.Url, change = payload.RootElement },
                }, Json), codec),
            };
            try
            {
                await producer.ProduceAsync(topic, message, ct);
            }
            catch (ProduceException<string, byte[]> ex)
            {
                throw new ReviewOutboxPublishException(ex.Error.Code.ToString());
            }
        }
    }
}
