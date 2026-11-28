extern alias MessagingService;

using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Gateway;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using MessagingService::Antiphon.Messaging.Service;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public sealed partial class ChannelInputWithheldIncidentTests
{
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

    private sealed class DropFirstBrokerAcknowledgement(IAntiphonMessagingProducer inner) : IAntiphonMessagingProducer
    {
        private int _attempts;

        public async Task SendAsync(ChannelReply reply, CancellationToken cancellationToken = default)
        {
            await inner.SendAsync(reply, cancellationToken);
            if (Interlocked.Increment(ref _attempts) == 1)
                throw new IOException("Synthetic lost acknowledgement after broker acceptance");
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
