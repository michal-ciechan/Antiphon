using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Confluent.Kafka;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Messaging;

internal sealed class ProviderAnswerConsumer(IServiceScopeFactory scopes, IOptions<AntiphonMessagingOptions> options,
    ILogger<ProviderAnswerConsumer> logger) : BackgroundService
{
    internal Func<ConsumeResult<string, string>, CancellationToken, Task>? BeforeCommitAsync { get; init; }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Run(() => ConsumeAsync(stoppingToken), stoppingToken);

    private async Task ConsumeAsync(CancellationToken ct)
    {
        var settings = options.Value;
        var config = new ConsumerConfig
        {
            BootstrapServers = settings.BootstrapServers, GroupId = settings.ConsumerGroup + "-provider-acceptances",
            EnableAutoCommit = false, EnableAutoOffsetStore = false, AutoOffsetReset = AutoOffsetReset.Earliest,
        };
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var consumer = new ConsumerBuilder<string, string>(config).Build();
                consumer.Subscribe(ProviderAnswerReceipt.Topic(settings.OutboundTopic));
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        var record = consumer.Consume(TimeSpan.FromMilliseconds(500));
                        if (record == null) continue;
                        ProviderAnswerReceipt? receipt = null;
                        try
                        {
                            if (record.Message?.Value is { } json)
                                receipt = JsonSerializer.Deserialize<ProviderAnswerReceipt>(json, Antiphon.Messaging.MessagingJson.Options);
                        }
                        catch (JsonException) { logger.LogWarning("Malformed provider receipt at {Position}", record.TopicPartitionOffset); }
                        if (receipt is { Channel.Length: > 0, ChannelMessageId: "", UncertainOperationId.Length: > 0 })
                        {
                            using var scope = scopes.CreateScope();
                            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                            await RecordUncertaintyAsync(db, receipt, ct);
                            if (scope.ServiceProvider.GetService<IEventBus>() is { } events)
                                await events.PublishToAllAsync("AgentChanged", new { }, ct);
                        }
                        else if (receipt is { Channel.Length: > 0, ConversationId.Length: > 0,
                            ChannelMessageId.Length: > 0, UncertainOperationId: null })
                        {
                            using var scope = scopes.CreateScope();
                            await RecordAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), receipt, ct);
                        }
                        if (BeforeCommitAsync is { } probe) await probe(record, ct);
                        consumer.Commit(record);
                    }
                }
                finally { consumer.Close(); }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Provider receipt consumption interrupted");
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
    }

    internal static Task RecordAsync(AppDbContext db, ProviderAnswerReceipt receipt, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ChannelProviderAnswers" ("Provider", "ConversationId", "NativeMessageId", "AnsweredAt")
            VALUES ({receipt.Channel}, {receipt.ConversationId}, {receipt.ChannelMessageId}, {receipt.AnsweredAt.UtcDateTime})
            ON CONFLICT ("Provider", "ConversationId", "NativeMessageId") DO NOTHING
            """, ct);

    private static Task RecordUncertaintyAsync(AppDbContext db, ProviderAnswerReceipt notice, CancellationToken ct)
    {
        const string reason = "ChannelProviderSendUncertain";
        var at = notice.AnsweredAt.UtcDateTime;
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(
            reason + "/" + notice.UncertainOperationId + "/" + at.ToString("O", CultureInfo.InvariantCulture))).AsSpan(0, 16));
        var message = ColumnText.Clip(
            $"Provider acceptance is uncertain for outbound operation {notice.UncertainOperationId}. "
            + "Inspect the gateway outbound operation journal before retrying.", AgentIncident.MessageMaxLength);
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AgentIncidents" ("Id", "AgentId", "Kind", "Severity", "CreatedAt", "FailureReason", "Message")
            SELECT {id}, c."AgentId", {(int)AgentIncidentKind.ChannelReplyLost}, {(int)AlertSeverity.Critical}, {at},
                   {reason}, {message}
            FROM (SELECT 1) AS notice
            LEFT JOIN "ChatChannels" c ON c."Provider" = {notice.Channel} AND c."ExternalId" = {notice.ConversationId}
            ON CONFLICT ("Id") DO NOTHING
            """, ct);
    }
}
