using System.Globalization;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Confluent.Kafka;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Review;

internal sealed class ReviewKafkaEventPublisher(
    IServiceScopeFactory scopes,
    IOptions<ReviewKafkaEventSettings> options,
    IConfiguration configuration,
    ILogger<ReviewKafkaEventPublisher> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string Schema = "antiphon.review.v1";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled)
            return;

        using var producer = new ProducerBuilder<string, string>(new ProducerConfig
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
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var processed = await DispatchAsync(producer, settings, stoppingToken);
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

    private async Task<bool> DispatchAsync(
        IProducer<string, string> producer, ReviewKafkaEventSettings settings, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IReviewOutboxDispatcher>();
        return await outbox.DispatchNextAsync((row, token) => PublishAsync(producer, settings, row, token), ct);
    }

    private static async Task PublishAsync(
        IProducer<string, string> producer, ReviewKafkaEventSettings settings, ReviewOutboxMessage row, CancellationToken ct)
    {
        var repo = row.Repo;
        if ((settings.EventTypes.Length == 0 || settings.EventTypes.Contains(row.Type, StringComparer.Ordinal))
            && (settings.Repos.Length == 0 || settings.Repos.Contains(repo, StringComparer.OrdinalIgnoreCase)))
        {
            using var payload = JsonDocument.Parse(row.Data);
            var message = new Message<string, string>
            {
                Key = row.RunId.ToString(),
                Headers = new Headers
                {
                    { "ce_type", Encoding.UTF8.GetBytes(row.Type) },
                    { "ce_id", Encoding.UTF8.GetBytes(row.Id.ToString()) },
                    { "schema_version", Encoding.UTF8.GetBytes("1") },
                    { "repo", Encoding.UTF8.GetBytes(repo ?? "") },
                    { "pr", Encoding.UTF8.GetBytes(row.PrNumber?.ToString(CultureInfo.InvariantCulture) ?? "") },
                },
                Value = JsonSerializer.Serialize(new
                {
                    specversion = "1.0",
                    id = row.Id,
                    source = "/antiphon/review",
                    type = row.Type,
                    time = row.OccurredAt,
                    subject = row.RunId,
                    datacontenttype = "application/json",
                    dataschema = $"urn:{Schema}",
                    data = new { repo, pr = row.PrNumber, url = row.Url, change = payload.RootElement },
                }, Json),
            };
            await producer.ProduceAsync(settings.TopicFor(row.Type), message, ct);
        }
    }
}
