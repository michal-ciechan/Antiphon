using System.Globalization;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Confluent.Kafka;
using Microsoft.EntityFrameworkCore;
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
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // A single drainer across server replicas keeps retries ahead of later events.
        if (!await db.Database.SqlQuery<bool>($"""
            SELECT pg_try_advisory_xact_lock(106, 1) AS "Value"
            """).SingleAsync(ct))
            return false;

        var row = await db.ReviewOutboxEvents.Where(row => row.PublishedAt == null)
            .OrderBy(row => row.Sequence).FirstOrDefaultAsync(ct);
        if (row is null)
            return false;

        var subject = await db.ReviewRuns.Where(run => run.Id == row.RunId)
            .Select(run => new { run.Subject.Repo, run.Subject.PrNumber, run.Subject.Url })
            .SingleOrDefaultAsync(ct);
        var repo = subject?.Repo;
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
                    { "pr", Encoding.UTF8.GetBytes(subject?.PrNumber?.ToString(CultureInfo.InvariantCulture) ?? "") },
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
                    data = new { repo, pr = subject?.PrNumber, url = subject?.Url, change = payload.RootElement },
                }, Json),
            };
            await producer.ProduceAsync(settings.Topic, message, ct);
        }

        row.PublishedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }
}
