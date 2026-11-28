extern alias MessagingService;

using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Gateway;
using Antiphon.Messaging.Telegram;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Messaging;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using MessagingService::Antiphon.Messaging.Service;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using System.Net;
using System.Text.Json;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public sealed partial class ChannelInputWithheldIncidentTests
{
    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    [Timeout(120_000)]
    public async Task Gateway_acceptance_reaches_group_deadlines_and_commit_failure_replays_idempotently(CancellationToken ct)
    {
        var broker = await SharedRedpandaBroker.C519.GetAsync();
        var bootstrap = broker.GetBootstrapAddress();
        var topic = "provider-deadline-" + Guid.NewGuid().ToString("N");
        var feed = ProviderAnswerReceipt.Topic(topic);
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
        await admin.CreateTopicsAsync([
            new TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 },
            new TopicSpecification { Name = feed, NumPartitions = 1, ReplicationFactor = 1 },
        ]);
        var clientOptions = Options.Create(new AntiphonMessagingOptions
            { BootstrapServers = bootstrap, OutboundTopic = topic, ConsumerGroup = topic });
        var gatewayOptions = Options.Create(new AntiphonGatewayOptions
            { BootstrapServers = bootstrap, OutboundTopic = topic, ConsumerGroup = topic });
        using var producer = new KafkaAntiphonMessagingProducer(clientOptions);
        using var receiptProducer = new ProducerBuilder<string, string>(new ProducerConfig { BootstrapServers = bootstrap }).Build();
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var gatewaySchema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var services = await OpenGatewayStoreAsync(gatewaySchema.ConnectionString, ct);
        var clock = Clock();
        await using var h = await OpenAsync(schema.ConnectionString, clock);
        var legacy = await SeedUnansweredGroupAsync(h, ct);
        await using var db = Db(schema.ConnectionString);
        var chatId = (await db.ChannelInbounds.AsNoTracking().SingleAsync(i => i.Id == legacy.InboundId, ct)).ChatChannelId;
        await db.ChannelInbounds.Where(i => i.Id == legacy.InboundId)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.AcceptedAt, h.Now.AddHours(-1)), ct);
        await db.SessionQueuedMessages.Where(q => q.Id == legacy.QueueId)
            .ExecuteUpdateAsync(s => s.SetProperty(q => q.ChannelReplySettledAt, h.Now.AddMinutes(-30))
                .SetProperty(q => q.DirectReplyPublishedAt, h.Now.AddMinutes(-29))
                .SetProperty(q => q.DirectReplyThroughSequence, 20L), ct);
        h.Provider.GetRequiredService<IOptions<ChannelBridgeSettings>>().Value.ProviderReceiptActivationAtUtc = clock.GetUtcNow();
        clock.Advance(TimeSpan.FromMinutes(1));
        var accepted = await SeedUnansweredGroupAsync(h, ct);
        var rejected = await SeedAsync(h, h.Now, null, 0, legacy.ConversationId);
        await db.ChannelInbounds.Where(i => i.Id == rejected.InboundId)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.ChatChannelId, chatId), ct);
        var uncertain = await SeedUnansweredGroupAsync(h, ct);
        var providerBoundary = new TelegramSendBoundary(rejected.ConversationId, uncertain.ConversationId);
        using var http = new HttpClient(providerBoundary);
        var adapter = new TelegramChannelAdapter(http,
            new TelegramSettings { BotToken = "fixture", RetryUnconfirmedSends = false },
            NullLogger<TelegramChannelAdapter>.Instance);
        using var gateway = new GatewayOutboundService([adapter], gatewayOptions,
            NullLogger<GatewayOutboundService>.Instance, services.GetRequiredService<EfInboxReceiptStore>());
        ChannelReply ReplyFor(SeedRow row) => new()
        {
            Channel = "telegram", ConversationId = row.ConversationId, ReplyHandle = row.ConversationId,
            AnsweredMessageIds = [row.NativeMessageId], Text = "Synthetic answer",
        };
        await producer.SendAsync(ReplyFor(accepted), ct);
        await producer.SendAsync(ReplyFor(rejected), ct);
        await producer.SendAsync(ReplyFor(uncertain), ct);
        await gateway.StartAsync(ct);
        try
        {
            using var scope = services.CreateScope();
            var gatewayDb = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
            await WaitForAsync(async () => await gatewayDb.GatewayOutboundOperations
                .CountAsync(o => o.State == OutboundOperationState.Confirmed || o.State == OutboundOperationState.Rejected
                    || o.State == OutboundOperationState.Uncertain, ct) == 3);
            (await gatewayDb.GatewayOutboundOperations.SingleAsync(o => o.ConversationId == rejected.ConversationId, ct))
                .State.ShouldBe(OutboundOperationState.Rejected);
            var publisher = new ProviderAnswerPublisher(services.GetRequiredService<IServiceScopeFactory>(),
                receiptProducer, gatewayOptions, NullLogger<ProviderAnswerPublisher>.Instance);
            (await publisher.PublishPageAsync(ct)).ShouldBe(2);
            (await publisher.PublishPageAsync(ct)).ShouldBe(0);
        }
        finally { await gateway.StopAsync(CancellationToken.None); }
        providerBoundary.UncertainCalls.ShouldBe(1, "a provider-side 5xx leaves the first invocation uncertain");

        using var bridge = Bridge(h);
        using var observer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = bootstrap, GroupId = topic + "-provider-acceptances", EnableAutoCommit = false,
        }).Build();
        var partition = new TopicPartition(feed, 0);
        var offsets = new List<long>();
        using var consumer = new ProviderAnswerConsumer(h.Provider.GetRequiredService<IServiceScopeFactory>(),
            clientOptions, NullLogger<ProviderAnswerConsumer>.Instance)
        {
            BeforeCommitAsync = (record, _) =>
            {
                offsets.Add(record.Offset.Value);
                if (offsets.Count == 1)
                    throw new KafkaException(new Error(ErrorCode.Local_Fail, "Synthetic consumer commit failure"));
                return Task.CompletedTask;
            },
        };
        await consumer.StartAsync(ct);
        try
        {
            await WaitForAsync(() => Task.FromResult(
                observer.Committed([partition], TimeSpan.FromSeconds(5)).Single().Offset.Value == 2));
        }
        finally { await consumer.StopAsync(CancellationToken.None); }
        offsets.ShouldBe([0L, 0L, 1L]);
        (await db.ChannelProviderAnswers.Select(a => a.NativeMessageId).ToListAsync(ct)).ShouldBe([accepted.NativeMessageId]);
        (await db.AgentIncidents.CountAsync(i => i.FailureReason == "ChannelProviderSendUncertain", ct)).ShouldBe(1);
        clock.Advance(TimeSpan.FromMinutes(10));
        await bridge.ScanChannelReplyAlertsAsync(ct);
        (await db.AgentIncidents.AnyAsync(i => i.Id == legacy.InboundId, ct)).ShouldBeFalse();
        (await db.AgentIncidents.AnyAsync(i => i.Id == accepted.InboundId, ct)).ShouldBeFalse();
        (await db.AgentIncidents.AnyAsync(i => i.Id == rejected.InboundId && i.HumanNotifiedAt != null, ct)).ShouldBeTrue();
        h.Messaging.SentReplies.ShouldBeEmpty();
    }

    [Test]
    [Arguments("missing")]
    [Arguments("future")]
    public async Task The_enabled_deadline_path_refuses_to_start_without_a_current_cutover(string scenario)
    {
        var builder = Host.CreateApplicationBuilder();
        var values = new Dictionary<string, string?> { ["ChannelBridge:Enabled"] = "true" };
        if (scenario == "future")
            values["ChannelBridge:ProviderReceiptActivationAtUtc"] = DateTimeOffset.UtcNow.AddDays(1).ToString("O");
        builder.Configuration.AddInMemoryCollection(values);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IValidateOptions<ChannelBridgeSettings>, ChannelBridgeSettingsValidator>();
        builder.Services.AddOptions<ChannelBridgeSettings>()
            .Bind(builder.Configuration.GetSection(ChannelBridgeSettings.SectionName)).ValidateOnStart();
        using var host = builder.Build();
        var error = await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());
        error.Message.ShouldContain("ChannelBridge:ProviderReceiptActivationAtUtc");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    [Timeout(120_000)]
    public async Task A_direct_reply_claimed_before_cutover_but_rejected_after_publication_raises_attention(CancellationToken ct)
    {
        var broker = await SharedRedpandaBroker.C519.GetAsync();
        var bootstrap = broker.GetBootstrapAddress();
        var topic = "direct-cutover-" + Guid.NewGuid().ToString("N");
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
        await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }]);
        using var producer = new KafkaAntiphonMessagingProducer(Options.Create(new AntiphonMessagingOptions
            { BootstrapServers = bootstrap, OutboundTopic = topic }));
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = Clock();
        var watermark = clock.GetUtcNow().AddMinutes(1);
        await using var h = await OpenAsync(schema.ConnectionString, clock);
        h.Provider.GetRequiredService<IOptions<ChannelBridgeSettings>>().Value.ProviderReceiptActivationAtUtc = watermark;
        var seed = await SeedUnansweredGroupAsync(h, ct);
        await using var db = Db(schema.ConnectionString);
        var files = h.Provider.GetRequiredService<IChannelOutboundFileStore>();
        var ack = new BeforeBrokerAcknowledgement(producer, async () =>
        {
            await using var observer = Db(schema.ConnectionString);
            var claim = await observer.SessionQueuedMessages.Where(q => q.Id == seed.QueueId)
                .Select(q => q.ChannelReplySettledAt).SingleAsync(ct);
            claim.ShouldNotBeNull().ShouldBeLessThan(watermark.UtcDateTime);
            clock.Advance(TimeSpan.FromMinutes(2));
        });
        var direct = new ChannelOutboundService(db, files, ack, Options.Create(new ChannelOutboundSettings()), clock);
        var source = new ChannelOutboundSource(h.SessionId, 10, 11, 12, "main", [seed.QueueId]);
        (await direct.SendAsync(new ChannelReply
        {
            Channel = "telegram", ConversationId = seed.ConversationId, ReplyHandle = seed.ConversationId,
            AnsweredMessageIds = [seed.NativeMessageId], Text = "Synthetic answer",
        }, ChannelOutboundOrigin.AgentReply, source, ct)).ShouldBe(ChannelOutboundSendOutcome.Published);

        await using var gatewaySchema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var services = await OpenGatewayStoreAsync(gatewaySchema.ConnectionString, ct);
        using var http = new HttpClient(new TelegramSendBoundary(seed.ConversationId, ""));
        var adapter = new TelegramChannelAdapter(http, new TelegramSettings
        {
            BotToken = "fixture", RetryUnconfirmedSends = false,
        }, NullLogger<TelegramChannelAdapter>.Instance);
        using var gateway = new GatewayOutboundService([adapter], Options.Create(new AntiphonGatewayOptions
        {
            BootstrapServers = bootstrap, OutboundTopic = topic, ConsumerGroup = topic,
        }), NullLogger<GatewayOutboundService>.Instance, services.GetRequiredService<EfInboxReceiptStore>());
        await gateway.StartAsync(ct);
        try
        {
            using var scope = services.CreateScope();
            var journal = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
            await WaitForAsync(() => journal.GatewayOutboundOperations.AnyAsync(
                o => o.State == OutboundOperationState.Rejected, ct));
        }
        finally { await gateway.StopAsync(CancellationToken.None); }

        clock.Advance(TimeSpan.FromMinutes(10));
        using var bridge = Bridge(h);
        await bridge.ScanChannelReplyAlertsAsync(ct);
        (await db.AgentIncidents.AnyAsync(i => i.Id == seed.InboundId && i.HumanNotifiedAt != null, ct))
            .ShouldBeTrue("the rejected direct reply was published after cutover");
    }

    private sealed class BeforeBrokerAcknowledgement(IAntiphonMessagingProducer inner, Func<Task> beforeAck)
        : IAntiphonMessagingProducer
    {
        public async Task SendAsync(ChannelReply reply, CancellationToken cancellationToken = default)
        {
            await beforeAck();
            await inner.SendAsync(reply, cancellationToken);
        }
    }

    private sealed class TelegramSendBoundary(string rejectedConversation, string uncertainConversation) : HttpMessageHandler
    {
        public int UncertainCalls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var content = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var target = content.RootElement.GetProperty("chat_id").GetString();
            return target switch
            {
                var value when value == rejectedConversation => new HttpResponseMessage(HttpStatusCode.Forbidden)
                    { Content = new StringContent("""{"ok":false,"error_code":403,"description":"Forbidden"}""") },
                var value when value == uncertainConversation && Interlocked.Increment(ref UncertainCalls) == 1 =>
                    new HttpResponseMessage(HttpStatusCode.BadGateway)
                        { Content = new StringContent("""{"ok":false,"error_code":500,"description":"Internal Server Error"}""") },
                _ => new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("""{"ok":true,"result":{"message_id":21}}""") },
            };
        }
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    [Timeout(120_000)]
    public async Task Direct_reply_with_a_lost_broker_acknowledgement_has_one_provider_send(CancellationToken ct)
    {
        var broker = await SharedRedpandaBroker.C519.GetAsync();
        var bootstrap = broker.GetBootstrapAddress();
        var topic = "direct-" + Guid.NewGuid().ToString("N");
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
        await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }]);
        using var producer = new KafkaAntiphonMessagingProducer(Options.Create(new AntiphonMessagingOptions
            { BootstrapServers = bootstrap, OutboundTopic = topic }));
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await OpenAsync(schema.ConnectionString, Clock());
        var seed = await SeedUnansweredGroupAsync(h, ct);
        await using var db = Db(schema.ConnectionString);
        var files = h.Provider.GetRequiredService<IChannelOutboundFileStore>();
        var direct = new ChannelOutboundService(db, files, new DropFirstBrokerAcknowledgement(producer),
            Options.Create(new ChannelOutboundSettings()), h.Clock);
        var source = new ChannelOutboundSource(h.SessionId, 10, 11, 12, "main", [seed.QueueId]);
        var reply = new ChannelReply
        {
            Channel = "telegram", ConversationId = seed.ConversationId,
            AnsweredMessageIds = [seed.NativeMessageId], Text = "Synthetic answer",
        };
        await Should.ThrowAsync<IOException>(() => direct.SendAsync(reply, ChannelOutboundOrigin.AgentReply, source, ct));
        (await direct.SendAsync(reply, ChannelOutboundOrigin.AgentReply, source, ct))
            .ShouldBe(ChannelOutboundSendOutcome.Published);

        var adapter = new ProviderDeliveryProbe();
        await producer.SendAsync(reply with { AnsweredMessageIds = [] }, ct);
        await using var gatewaySchema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var services = await OpenGatewayStoreAsync(gatewaySchema.ConnectionString, ct);
        using var gateway = new GatewayOutboundService([adapter], Options.Create(new AntiphonGatewayOptions
        {
            BootstrapServers = bootstrap, OutboundTopic = topic, ConsumerGroup = topic,
        }), NullLogger<GatewayOutboundService>.Instance, services.GetRequiredService<EfInboxReceiptStore>());
        await gateway.StartAsync(ct);
        try { await adapter.Barrier.Task.WaitAsync(ct); }
        finally { await gateway.StopAsync(CancellationToken.None); }

        using var scope = services.CreateScope();
        var journal = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        adapter.Calls.ShouldBe(1);
        (await journal.GatewayOutboundOperations.CountAsync(o => o.AnsweredMessageIdsJson != "[]", ct)).ShouldBe(1);
    }

    private static async Task<ServiceProvider> OpenGatewayStoreAsync(string connectionString, CancellationToken ct)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<MessagingDbContext>(o => o.UseNpgsql(connectionString,
            pg => pg.MigrationsHistoryTable("__MessagingMigrationsHistory")));
        services.AddSingleton<EfInboxReceiptStore>();
        var provider = services.BuildServiceProvider();
        try
        {
            using var scope = provider.CreateScope();
            await scope.ServiceProvider.GetRequiredService<MessagingDbContext>().Database.MigrateAsync(ct);
            return provider;
        }
        catch
        {
            await provider.DisposeAsync();
            throw;
        }
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    [Timeout(120_000)]
    public async Task Direct_dispatcher_retries_an_accepted_prefix_before_sending_new_transcript_text(CancellationToken ct)
    {
        const string main = "Synthetic initial answer";
        const string prefix = "Synthetic trailing prefix";
        const string suffix = "Synthetic later suffix";
        var broker = await SharedRedpandaBroker.C519.GetAsync();
        var bootstrap = broker.GetBootstrapAddress();
        var topic = "direct-window-" + Guid.NewGuid().ToString("N");
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
        await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }]);
        using var producer = new KafkaAntiphonMessagingProducer(Options.Create(new AntiphonMessagingOptions
            { BootstrapServers = bootstrap, OutboundTopic = topic }));
        var loseTailAcknowledgement = new DropFirstBrokerAcknowledgement(producer, loseAttempt: 2);
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions
        {
            ConnectionString = schema.ConnectionString,
            Outbound = new ChannelOutboundSettings { UnifiedRecoveryEnabled = false },
            ConfigureServices = s => s.AddSingleton<IAntiphonMessagingProducer>(loseTailAcknowledgement),
        });
        var chat = await h.BindChannelAsync();
        const string prompt = "[Telegram Family] Synthetic question";
        await h.SeedChannelCorrelationAsync(prompt, $"telegram:{chat}");
        await h.InsertTurnAsync(prompt, main);
        await h.Dispatcher.OnTurnEndAsync(h.SessionId, ct);
        await h.InsertTranscriptEntryAsync("AssistantText", prefix);
        await h.Dispatcher.OnTurnEndAsync(h.SessionId, ct);
        loseTailAcknowledgement.LostAcknowledgement.ShouldBeTrue();

        await h.InsertTranscriptEntryAsync("AssistantText", suffix);
        var restartedDispatcher = ActivatorUtilities.CreateInstance<ChannelReplyDispatcher>(h.Provider);
        await restartedDispatcher.OnTurnEndAsync(h.SessionId, ct);
        await producer.SendAsync(new ChannelReply { Channel = "telegram", ConversationId = chat }, ct);

        var adapter = new DirectWindowProbe();
        await using var gatewaySchema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var services = await OpenGatewayStoreAsync(gatewaySchema.ConnectionString, ct);
        using var gateway = new GatewayOutboundService([adapter], Options.Create(new AntiphonGatewayOptions
        {
            BootstrapServers = bootstrap, OutboundTopic = topic, ConsumerGroup = topic,
        }), NullLogger<GatewayOutboundService>.Instance, services.GetRequiredService<EfInboxReceiptStore>());
        await gateway.StartAsync(ct);
        try { await adapter.Barrier.Task.WaitAsync(ct); }
        finally { await gateway.StopAsync(CancellationToken.None); }

        adapter.Texts.ShouldBe([main, prefix, suffix], "the provider must receive each transcript interval exactly once");
    }

    private sealed class DirectWindowProbe : IChannelAdapter
    {
        public List<string> Texts { get; } = [];
        public TaskCompletionSource Barrier { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Channel => "telegram";
        public ChannelCapabilities Capabilities => new() { Channel = Channel };
        public IAsyncEnumerable<ChannelMessage> ReceiveAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<SendResult> SendAsync(ChannelReply reply, CancellationToken ct)
        {
            if (reply.Text is { } text)
                Texts.Add(text);
            else
                Barrier.TrySetResult();
            return Task.FromResult(SendResult.Sent("21"));
        }
    }

    private sealed class DropFirstBrokerAcknowledgement(IAntiphonMessagingProducer inner, int loseAttempt = 1) : IAntiphonMessagingProducer
    {
        private int _attempts;
        public bool LostAcknowledgement { get; private set; }

        public async Task SendAsync(ChannelReply reply, CancellationToken cancellationToken = default)
        {
            await inner.SendAsync(reply, cancellationToken);
            if (Interlocked.Increment(ref _attempts) == loseAttempt)
            {
                LostAcknowledgement = true;
                throw new IOException("Synthetic lost acknowledgement after broker acceptance");
            }
        }
    }

    private sealed class ProviderDeliveryProbe : IChannelAdapter
    {
        public int Calls;
        public TaskCompletionSource Barrier { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Channel => "telegram";
        public ChannelCapabilities Capabilities => new() { Channel = Channel };
        public IAsyncEnumerable<ChannelMessage> ReceiveAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<SendResult> SendAsync(ChannelReply reply, CancellationToken ct)
        {
            if (reply.AnsweredMessageIds.Count == 0) Barrier.TrySetResult();
            else Interlocked.Increment(ref Calls);
            return Task.FromResult(SendResult.Sent("21"));
        }
    }
}
