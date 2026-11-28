using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Antiphon.Messaging;
using Antiphon.Messaging.Gateway;
using Antiphon.Messaging.Service;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using Testcontainers.PostgreSql;
using Testcontainers.Redpanda;
using TUnit.Core;

namespace Antiphon.Messaging.Tests.Service;

/// <summary>
/// CARD-0503: <see cref="InboxConsumerService"/> is a <see cref="BackgroundService"/>, so an
/// uncaught persist exception faults ExecuteAsync and the default
/// BackgroundServiceExceptionBehavior.StopHost takes the whole am-service process down — the
/// observed production crash-loop. The ingress-side sink catch (GatewayTests) does not cover
/// this path: it is a different service in a different process role.
/// </summary>
[NotInParallel]
public sealed class InboxConsumerServiceTests
{
    private static RedpandaContainer? _broker;

    [Before(Class)]
    public static async Task StartAsync()
    {
        if (Environment.GetEnvironmentVariable("ANTIPHON_BROKER_TESTS") != "1") return;
        _broker = new RedpandaBuilder("docker.redpanda.com/redpandadata/redpanda:v25.3.4").Build();
        await _broker.StartAsync();
    }

    [After(Class)]
    public static async Task StopAsync()
    {
        if (_broker is not null) await _broker.DisposeAsync();
    }

    [Test]
    public async Task Two_chats_with_the_same_message_id_are_stored_after_broker_publication()
    {
        if (_broker is null) Skip.Test("set ANTIPHON_BROKER_TESTS=1 with Docker running");
        var bootstrap = _broker!.GetBootstrapAddress();
        var topic = $"c1248-inbound-{Guid.NewGuid():N}";
        using (var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build())
            await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }]);
        using (var producer = new ProducerBuilder<string, string>(new ProducerConfig { BootstrapServers = bootstrap }).Build())
        {
            foreach (var chat in new[] { "chat-1", "chat-2", "chat-2" })
                await producer.ProduceAsync(topic, new Message<string, string>
                {
                    Key = chat,
                    Value = JsonSerializer.Serialize(EfInboxReceiptStoreTests.Sample("1068", chat), MessagingJson.Options),
                });
        }

        await using var store = await EfInboxReceiptStoreTests.StoreHarness.CreateAsync();
        var sink = new ObservedSink(store.Store);
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddLogging();
        builder.Services.AddSingleton(MessagingJson.Options);
        builder.Services.AddSingleton<IInboundReceiptSink>(sink);
        builder.Services.AddSingleton(Options.Create(new AntiphonGatewayOptions
        {
            BootstrapServers = bootstrap, InboundTopic = topic, ConsumerGroup = $"c1248-{Guid.NewGuid():N}",
        }));
        builder.Services.AddHostedService<InboxConsumerService>();
        using var host = builder.Build();
        await host.StartAsync();
        try
        {
            await sink.Completed.Task.WaitAsync(TimeSpan.FromSeconds(45));
        }
        finally
        {
            await host.StopAsync(TimeSpan.FromSeconds(15));
        }

        var rows = await store.LoadAsync();
        rows.Count.ShouldBe(2);
        rows.Single(x => x.ConversationId == "chat-1").Offset.ShouldBe(0);
        rows.Single(x => x.ConversationId == "chat-2").Offset.ShouldBe(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Outbound_replay_after_provider_acceptance_never_calls_the_provider_twice(bool cutBeforeConfirmation)
    {
        if (_broker is null) Skip.Test("set ANTIPHON_BROKER_TESTS=1 with Docker running");
        var bootstrap = _broker!.GetBootstrapAddress();
        var topic = $"outbound-{Guid.NewGuid():N}";
        var feed = ProviderAnswerReceipt.Topic(topic);
        using (var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build())
            await admin.CreateTopicsAsync([
                new TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 },
                new TopicSpecification { Name = feed, NumPartitions = 1, ReplicationFactor = 1 },
            ]);
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig { BootstrapServers = bootstrap }).Build();
        var reply = new ChannelReply { Channel = "telegram", ConversationId = "11", AnsweredMessageIds = ["12"] };
        await producer.ProduceAsync(topic, new Message<string, string>
        {
            Key = "11", Value = JsonSerializer.Serialize(reply, MessagingJson.Options),
        });
        var beforeConfirmation = new PauseBeforeAcceptanceWrite();
        var afterJournal = new PauseAfterAcceptanceCommit();
        await using var store = await EfInboxReceiptStoreTests.StoreHarness.CreateAsync(
            interceptor: cutBeforeConfirmation ? beforeConfirmation : afterJournal);
        await store.Store.RecordAsync(EfInboxReceiptStoreTests.Sample("12", "11"), "{}", "in", 0, 0, CancellationToken.None);
        afterJournal.Armed = !cutBeforeConfirmation;
        var adapter = new AcceptanceProbe();
        GatewayOutboundService NewConsumer(string group) => new([adapter], Options.Create(new AntiphonGatewayOptions
        {
            BootstrapServers = bootstrap, ConsumerGroup = group, OutboundTopic = topic,
        }), Microsoft.Extensions.Logging.Abstractions.NullLogger<GatewayOutboundService>.Instance, store.Store);
        // A new group reads the exact same record even if the first host committed its offset.
        // The second record is a barrier proving the replay was actually examined.
        var group = Guid.NewGuid().ToString("N");
        using (var first = NewConsumer(group))
        {
            await first.StartAsync(CancellationToken.None);
            try
            {
                await adapter.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(45));
                var boundary = cutBeforeConfirmation ? beforeConfirmation.Writing.Task : afterJournal.Committed.Task;
                await boundary.WaitAsync(TimeSpan.FromSeconds(15));
                using var observer = new ConsumerBuilder<string, string>(new ConsumerConfig
                {
                    BootstrapServers = bootstrap, GroupId = group + "-outbound", EnableAutoCommit = false,
                }).Build();
                var partition = new TopicPartition(topic, new Partition(0));
                observer.Committed([partition], TimeSpan.FromSeconds(5)).Single().Offset.ShouldBe(Offset.Unset);
            }
            finally { await first.StopAsync(CancellationToken.None); }
        }
        await producer.ProduceAsync(topic, new Message<string, string>
        {
            Key = "11", Value = JsonSerializer.Serialize(reply with
                { AnsweredMessageIds = ["13"], Kind = ChannelReplyKind.Progress }, MessagingJson.Options),
        });
        using (var replay = NewConsumer(Guid.NewGuid().ToString("N")))
        {
            await replay.StartAsync(CancellationToken.None);
            try { await AwaitGatewayBarrierAsync(replay, adapter.Barrier.Task); }
            finally { await replay.StopAsync(CancellationToken.None); }
        }
        adapter.Calls.ShouldBe(1, "one broker operation can enter the provider only once");
        (await store.LoadAsync()).Single().Status.ShouldBe(cutBeforeConfirmation ? InboxStatus.Pending : InboxStatus.Answered);
        using (var scope = store.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
            var journal = db.GatewayOutboundOperations.Single(o => o.Id == topic + "/0/0");
            journal.State.ShouldBe(cutBeforeConfirmation ? OutboundOperationState.Uncertain : OutboundOperationState.Confirmed);
            if (cutBeforeConfirmation)
            {
                journal.UncertainAt.ShouldNotBeNull();
                journal.ReplyJson.ShouldNotBeNull();
            }
        }
        if (cutBeforeConfirmation)
        {
            var publisher = new ProviderAnswerPublisher(store.Services.GetRequiredService<IServiceScopeFactory>(), producer,
                Options.Create(new AntiphonGatewayOptions { BootstrapServers = bootstrap, OutboundTopic = topic }),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ProviderAnswerPublisher>.Instance);
            (await publisher.PublishPageAsync(CancellationToken.None)).ShouldBe(1);
            (await publisher.PublishPageAsync(CancellationToken.None)).ShouldBe(0);
            using var noticeReader = new ConsumerBuilder<string, string>(new ConsumerConfig
                { BootstrapServers = bootstrap, GroupId = Guid.NewGuid().ToString("N"), EnableAutoCommit = false }).Build();
            noticeReader.Assign(new TopicPartitionOffset(feed, 0, Offset.Beginning));
            var notice = noticeReader.Consume(TimeSpan.FromSeconds(10));
            notice.ShouldNotBeNull();
            var disposition = JsonSerializer.Deserialize<ProviderAnswerReceipt>(notice.Message.Value, MessagingJson.Options)!;
            disposition.UncertainOperationId.ShouldBe(topic + "/0/0");
            disposition.ChannelMessageId.ShouldBeEmpty();
        }
        // Reconcile the interrupted operation using independently observed native acceptance.
        (await store.Store.ConfirmSendAsync(topic + "/0/0", SendResult.Sent("14"), CancellationToken.None)).ShouldBeTrue();
        (await store.Store.ConfirmSendAsync(topic + "/0/0", SendResult.Sent("15"), CancellationToken.None)).ShouldBeFalse();
        (await store.LoadAsync()).Single().Status.ShouldBe(InboxStatus.Answered);
        adapter.Calls.ShouldBe(1);
    }

    [Test]
    public async Task Outbound_replay_retries_admission_interrupted_before_provider_call()
    {
        if (_broker is null) Skip.Test("set ANTIPHON_BROKER_TESTS=1 with Docker running");
        var bootstrap = _broker!.GetBootstrapAddress();
        var topic = $"outbound-{Guid.NewGuid():N}";
        using (var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build())
            await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }]);
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig { BootstrapServers = bootstrap }).Build();
        var reply = new ChannelReply { Channel = "telegram", ConversationId = "11", AnsweredMessageIds = ["12"] };
        Task PublishAsync(ChannelReply record) => producer.ProduceAsync(topic, new Message<string, string>
        {
            Key = "11", Value = JsonSerializer.Serialize(record, MessagingJson.Options),
        });
        await PublishAsync(reply);

        var interrupt = new PauseAfterOutboundAdmission();
        await using var store = await EfInboxReceiptStoreTests.StoreHarness.CreateAsync(interceptor: interrupt);
        var adapter = new AcceptanceProbe();
        var options = Options.Create(new AntiphonGatewayOptions
        {
            BootstrapServers = bootstrap, ConsumerGroup = Guid.NewGuid().ToString("N"), OutboundTopic = topic,
        });
        GatewayOutboundService NewConsumer() => new([adapter], options,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<GatewayOutboundService>.Instance, store.Store);

        using (var first = NewConsumer())
        {
            await first.StartAsync(CancellationToken.None);
            try
            {
                await interrupt.Admitted.Task.WaitAsync(TimeSpan.FromSeconds(45));
                using var scope = store.Services.CreateScope();
                scope.ServiceProvider.GetRequiredService<MessagingDbContext>().GatewayOutboundOperations.Count().ShouldBe(1);
                adapter.Calls.ShouldBe(0);
            }
            finally { await first.StopAsync(CancellationToken.None); }
        }

        await PublishAsync(reply with { AnsweredMessageIds = ["13"] });
        using var replay = NewConsumer();
        await replay.StartAsync(CancellationToken.None);
        try { await AwaitGatewayBarrierAsync(replay, adapter.Barrier.Task); }
        finally { await replay.StopAsync(CancellationToken.None); }
        adapter.Calls.ShouldBe(1, "the restarted gateway must send the durable admission exactly once");
    }

    [Test]
    public async Task Outbound_replacement_does_not_commit_while_the_send_lock_owner_has_not_admitted()
    {
        if (_broker is null) Skip.Test("set ANTIPHON_BROKER_TESTS=1 with Docker running");
        var bootstrap = _broker!.GetBootstrapAddress();
        var topic = $"outbound-lock-miss-{Guid.NewGuid():N}";
        using (var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build())
            await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }]);
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig { BootstrapServers = bootstrap }).Build();
        var reply = new ChannelReply { Channel = "telegram", ConversationId = "11", AnsweredMessageIds = ["12"] };
        await producer.ProduceAsync(topic, new Message<string, string>
        {
            Key = "11", Value = JsonSerializer.Serialize(reply, MessagingJson.Options),
        });

        var pause = new PauseBeforeOutboundAdmission();
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var store = await OpenPostgresStoreAsync(postgres.GetConnectionString(), pause);
        using var scope = store.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        var adapter = new AcceptanceProbe();
        GatewayOutboundService NewConsumer(string group) => new([adapter], Options.Create(new AntiphonGatewayOptions
        {
            BootstrapServers = bootstrap, ConsumerGroup = group, OutboundTopic = topic,
        }), Microsoft.Extensions.Logging.Abstractions.NullLogger<GatewayOutboundService>.Instance,
            store.GetRequiredService<EfInboxReceiptStore>());

        // A separate group deterministically gives the replacement the same record while
        // the first consumer still holds its PostgreSQL lock, as overlapping assignments do.
        var replacementGroup = topic + "-replacement";
        using var observer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = bootstrap, GroupId = replacementGroup + "-outbound", EnableAutoCommit = false,
        }).Build();
        var partition = new TopicPartition(topic, 0);
        Offset Committed() => observer.Committed([partition], TimeSpan.FromSeconds(5)).Single().Offset;

        using var first = NewConsumer(topic);
        using var replacement = NewConsumer(replacementGroup);
        await first.StartAsync(CancellationToken.None);
        try
        {
            await AwaitGatewayBarrierAsync(first, pause.BeforeInsert.Task);
            await replacement.StartAsync(CancellationToken.None);
            try
            {
                await AwaitGatewayBarrierAsync(replacement, pause.ReplacementTriedLock.Task);
                var observationEnds = DateTime.UtcNow.AddSeconds(2);
                while (Committed() == Offset.Unset && DateTime.UtcNow < observationEnds)
                    await Task.Delay(50);
                Committed().ShouldBe(Offset.Unset, "a lock miss cannot commit a reply that has no durable admission");
                (await db.GatewayOutboundOperations.CountAsync()).ShouldBe(0);

                await first.StopAsync(CancellationToken.None);
                await AwaitGatewayBarrierAsync(replacement, adapter.Accepted.Task);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (Committed() != new Offset(1))
                    await Task.Delay(50, deadline.Token);
                (await db.GatewayOutboundOperations.SingleAsync()).State.ShouldBe(OutboundOperationState.Confirmed);
                adapter.Calls.ShouldBe(1);
            }
            finally { await replacement.StopAsync(CancellationToken.None); }
        }
        finally { await first.StopAsync(CancellationToken.None); }
    }

    private static async Task AwaitGatewayBarrierAsync(GatewayOutboundService gateway, Task barrier)
    {
        var completed = await Task.WhenAny(barrier, gateway.ExecuteTask!).WaitAsync(TimeSpan.FromSeconds(45));
        await completed;
        completed.ShouldBeSameAs(barrier);
    }

    [Test]
    public async Task Verified_no_send_retries_from_the_saved_reply_after_the_broker_offset_commits()
    {
        if (_broker is null) Skip.Test("set ANTIPHON_BROKER_TESTS=1 with Docker running");
        var bootstrap = _broker!.GetBootstrapAddress();
        var topic = "verified-no-send-" + Guid.NewGuid().ToString("N");
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
        await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }]);
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig { BootstrapServers = bootstrap }).Build();
        var reply = new ChannelReply
        {
            Channel = "telegram", ConversationId = "11", AnsweredMessageIds = ["12"], Text = "Synthetic answer",
        };
        await producer.ProduceAsync(topic,
            new Message<string, string> { Key = "11", Value = JsonSerializer.Serialize(reply, MessagingJson.Options) });

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        await using var store = await EfInboxReceiptStoreTests.StoreHarness.CreateAsync();
        var adapter = new AcceptanceProbe { RejectFirst = true };
        var options = Options.Create(new AntiphonGatewayOptions { BootstrapServers = bootstrap, OutboundTopic = topic, ConsumerGroup = topic });
        using var observer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = bootstrap, GroupId = topic + "-outbound", EnableAutoCommit = false,
        }).Build();
        var partition = new TopicPartition(topic, 0);
        GatewayOutboundService NewGateway() => new([adapter], options,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<GatewayOutboundService>.Instance, store.Store);

        using (var first = NewGateway())
        {
            await first.StartAsync(ct);
            try
            {
                while (observer.Committed([partition], TimeSpan.FromSeconds(5)).Single().Offset.Value != 1)
                    await Task.Delay(50, ct);
            }
            finally { await first.StopAsync(CancellationToken.None); }
        }

        using var scope = store.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        Task<GatewayOutboundOperation> LoadAsync() => db.GatewayOutboundOperations.AsNoTracking().SingleAsync(ct);
        var rejected = await LoadAsync();
        rejected.State.ShouldBe(OutboundOperationState.Rejected);
        rejected.ReplyJson.ShouldNotBeNull();
        adapter.Calls.ShouldBe(1);
        (await store.Store.RetryVerifiedNoSendAsync(new(rejected.Id, "telegram", "11", "Provider explicitly rejected",
            rejected.AttemptGeneration),
            "fixture-operator", ct)).ShouldBeTrue();

        using (var restarted = NewGateway())
        {
            await restarted.StartAsync(ct);
            try
            {
                while ((await LoadAsync()).State != OutboundOperationState.Confirmed)
                    await Task.Delay(50, ct);
            }
            finally { await restarted.StopAsync(CancellationToken.None); }
        }
        adapter.Calls.ShouldBe(2);
        var confirmed = await LoadAsync();
        confirmed.Id.ShouldBe(rejected.Id);
        confirmed.ReplyJson.ShouldBeNull();
        confirmed.ProviderMessageId.ShouldBe("14");
        observer.QueryWatermarkOffsets(partition, TimeSpan.FromSeconds(5)).High.Value.ShouldBe(1L);
    }

    [Test]
    public async Task Replaying_an_operator_retry_cannot_send_again_after_the_next_attempt_loses_its_response()
    {
        if (_broker is null) Skip.Test("set ANTIPHON_BROKER_TESTS=1 with Docker running");
        var bootstrap = _broker!.GetBootstrapAddress();
        var topic = $"outbound-retry-proof-{Guid.NewGuid():N}";
        using (var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build())
            await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }]);
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig { BootstrapServers = bootstrap }).Build();
        var reply = new ChannelReply { Channel = "telegram", ConversationId = "11", AnsweredMessageIds = ["12"] };
        Task PublishAsync(ChannelReply record) => producer.ProduceAsync(topic, new Message<string, string>
        {
            Key = "11", Value = JsonSerializer.Serialize(record, MessagingJson.Options),
        });
        var operationId = topic + "/0/0";
        await PublishAsync(reply);
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var store = await OpenPostgresStoreAsync(postgres.GetConnectionString());
        using var scope = store.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        var journal = store.GetRequiredService<EfInboxReceiptStore>();
        var adapter = new AcceptanceProbe { RejectFirst = true, LoseSecondResponse = true };
        GatewayOutboundService NewConsumer() => new([adapter], Options.Create(new AntiphonGatewayOptions
        {
            BootstrapServers = bootstrap, ConsumerGroup = topic, OutboundTopic = topic,
        }), Microsoft.Extensions.Logging.Abstractions.NullLogger<GatewayOutboundService>.Instance, journal);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(70));
        var ct = deadline.Token;
        async Task WaitForStateAsync(OutboundOperationState state, GatewayOutboundService? gateway = null)
        {
            while (!await db.GatewayOutboundOperations.AnyAsync(o => o.Id == operationId && o.State == state, ct))
            {
                if (gateway?.ExecuteTask is { IsCompleted: true } stopped)
                {
                    await stopped;
                    throw new InvalidOperationException($"Gateway stopped before operation {operationId} reached {state}.");
                }
                await Task.Delay(50, ct);
            }
        }

        const string root = "/api/channels/outbound-operations";
        const string actor = "on-call";
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var tokenPath = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tokenPath, token, ct);
            var builder = WebApplication.CreateBuilder();
            KestrelLoopback.ListenEphemeral(builder.WebHost);
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                { [$"OutboundRecovery:Operators:{actor}:TokenPath"] = tokenPath });
            var options = scope.ServiceProvider.GetRequiredService<DbContextOptions<MessagingDbContext>>();
            builder.Services.AddScoped(_ => new MessagingDbContext(options));
            builder.Services.AddSingleton(journal);
            await using var app = builder.Build();
            OutboundOperationEndpoints.Map(app);
            await app.StartAsync(ct);
            using var http = new HttpClient { BaseAddress = new Uri(KestrelLoopback.BoundUrl(app)) };
            http.DefaultRequestHeaders.Add("X-Antiphon-Operator", actor);
            http.DefaultRequestHeaders.Add("X-Antiphon-Operator-Token", token);
            var proof = new { operationId, channel = "telegram", conversationId = "11", attemptGeneration = 1,
                reason = "Provider explicitly rejected the first send" };

            using (var first = NewConsumer())
            {
                await first.StartAsync(ct);
                try { await WaitForStateAsync(OutboundOperationState.Rejected, first); }
                finally { await first.StopAsync(CancellationToken.None); }
            }
            using var applied = await http.PostAsJsonAsync(root + "/retry-verified-no-send", proof, ct);
            applied.StatusCode.ShouldBe(HttpStatusCode.Accepted);
            using (var retry = NewConsumer())
            {
                await retry.StartAsync(ct);
                try { await WaitForStateAsync(OutboundOperationState.Uncertain, retry); }
                finally { await retry.StopAsync(CancellationToken.None); }
            }
            adapter.Calls.ShouldBe(2);

            using var replay = await http.PostAsJsonAsync(root + "/retry-verified-no-send", proof, ct);
            replay.StatusCode.ShouldBe(HttpStatusCode.Accepted);
            await PublishAsync(reply with { AnsweredMessageIds = ["13"] });
            using (var restarted = NewConsumer())
            {
                await restarted.StartAsync(ct);
                try { await AwaitGatewayBarrierAsync(restarted, adapter.Barrier.Task); }
                finally { await restarted.StopAsync(CancellationToken.None); }
            }
            adapter.Calls.ShouldBe(2, "a replay of the first decision must not authorize a third provider invocation");
            await WaitForStateAsync(OutboundOperationState.Uncertain);
            var unconfirmed = await http.GetFromJsonAsync<JsonElement[]>(root + "/unconfirmed", ct);
            unconfirmed!.Single(o => o.GetProperty("id").GetString() == operationId)
                .GetProperty("attemptGeneration").GetInt64().ShouldBe(2L);
            using var stale = await http.PostAsJsonAsync(root + "/retry-verified-no-send",
                new { proof.operationId, proof.channel, proof.conversationId, proof.attemptGeneration, reason = "Different proof" }, ct);
            stale.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            using var missing = await http.PostAsJsonAsync(root + "/retry-verified-no-send",
                new { proof.operationId, proof.channel, proof.conversationId, proof.reason }, ct);
            missing.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await db.Set<GatewayOutboundOperatorDecision>().CountAsync(d => d.OperationId == operationId, ct)).ShouldBe(1);
        }
        finally { File.Delete(tokenPath); }
    }

    private static async Task<ServiceProvider> OpenPostgresStoreAsync(string connectionString,
        Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? interceptor = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<MessagingDbContext>(options =>
        {
            options.UseNpgsql(connectionString);
            if (interceptor is not null)
                options.AddInterceptors(interceptor);
        });
        services.AddSingleton<EfInboxReceiptStore>();
        var provider = services.BuildServiceProvider();
        try
        {
            using var scope = provider.CreateScope();
            await scope.ServiceProvider.GetRequiredService<MessagingDbContext>().Database.MigrateAsync();
            return provider;
        }
        catch
        {
            await provider.DisposeAsync();
            throw;
        }
    }

    private sealed class PauseBeforeOutboundAdmission : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public TaskCompletionSource BeforeInsert { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReplacementTriedLock { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("INSERT INTO \"GatewayOutboundOperations\"", StringComparison.Ordinal)
                && BeforeInsert.TrySetResult())
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return result;
        }

        public override ValueTask<System.Data.Common.DbDataReader> ReaderExecutedAsync(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData,
            System.Data.Common.DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (BeforeInsert.Task.IsCompleted && command.CommandText.Contains("pg_try_advisory_lock", StringComparison.Ordinal))
                ReplacementTriedLock.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class PauseAfterOutboundAdmission : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public TaskCompletionSource Admitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> NonQueryExecutedAsync(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (result == 1 && command.CommandText.StartsWith("INSERT INTO \"GatewayOutboundOperations\"", StringComparison.Ordinal)
                && Admitted.TrySetResult())
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return result;
        }
    }

    private sealed class PauseBeforeAcceptanceWrite : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public TaskCompletionSource Writing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("UPDATE \"GatewayOutboundOperations\"", StringComparison.Ordinal)
                && command.CommandText.Contains("\"AcceptedAt\" =", StringComparison.Ordinal) && Writing.TrySetResult())
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return result;
        }
    }

    private sealed class PauseAfterAcceptanceCommit : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public bool Armed;
        public TaskCompletionSource Committed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction,
            Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (Armed && Committed.TrySetResult()) await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    [Test]
    public async Task Provider_receipt_feed_exports_only_accepted_answers_and_survives_replay()
    {
        if (_broker is null) Skip.Test("set ANTIPHON_BROKER_TESTS=1 with Docker running");
        var bootstrap = _broker!.GetBootstrapAddress();
        var topic = "outbound-" + Guid.NewGuid().ToString("N");
        var options = Options.Create(new AntiphonGatewayOptions { BootstrapServers = bootstrap, OutboundTopic = topic });
        var feed = ProviderAnswerReceipt.Topic(topic);
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
        await admin.CreateTopicsAsync([new TopicSpecification { Name = feed, NumPartitions = 1, ReplicationFactor = 1 }]);
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig { BootstrapServers = bootstrap }).Build();
        await using var store = await EfInboxReceiptStoreTests.StoreHarness.CreateAsync();
        var adapter = new AcceptanceProbe();
        using var gateway = new GatewayOutboundService([adapter], options,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<GatewayOutboundService>.Instance, store.Store);
        var reply = new ChannelReply { Channel = "telegram", ConversationId = "11", AnsweredMessageIds = ["12"] };
        await gateway.DispatchAsync(reply with { AnsweredMessageIds = ["refused"] }, CancellationToken.None);
        await gateway.DispatchAsync(reply, CancellationToken.None);
        var exporter = new ProviderAnswerPublisher(store.Services.GetRequiredService<IServiceScopeFactory>(), producer, options,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ProviderAnswerPublisher>.Instance);
        (await exporter.PublishPageAsync(CancellationToken.None)).ShouldBe(1);
        (await exporter.PublishPageAsync(CancellationToken.None)).ShouldBe(0);
        using var reader = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = bootstrap, GroupId = Guid.NewGuid().ToString("N"), EnableAutoCommit = false,
        }).Build();
        reader.Assign(new TopicPartitionOffset(feed, 0, Offset.Beginning));
        var record = reader.Consume(TimeSpan.FromSeconds(10));
        var acceptance = JsonSerializer.Deserialize<ProviderAnswerReceipt>(record.Message.Value, MessagingJson.Options)!;
        acceptance.ChannelMessageId.ShouldBe("12");
        reader.QueryWatermarkOffsets(new TopicPartition(feed, 0), TimeSpan.FromSeconds(5)).High.Value.ShouldBe(1L);
    }

    [Test]
    public async Task Producer_identity_deduplicates_distinct_offsets_and_holds_ambiguous_legacy_receipts()
    {
        if (_broker is null) Skip.Test("set ANTIPHON_BROKER_TESTS=1 with Docker running");
        var bootstrap = _broker!.GetBootstrapAddress();
        var topic = "identity-" + Guid.NewGuid().ToString("N");
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
        await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }]);
        var reply = new ChannelReply { Channel = "telegram", ConversationId = "11", AnsweredMessageIds = ["12"] };
        await using var store = await EfInboxReceiptStoreTests.StoreHarness.CreateAsync();
        var ct = CancellationToken.None;
        await store.Store.RecordAnswerAsync(reply, SendResult.Sent("21"), ct);
        using var old = new ProducerBuilder<string, string>(new ProducerConfig { BootstrapServers = bootstrap }).Build();
        await old.ProduceAsync(topic, new Message<string, string> { Key = "11", Value = JsonSerializer.Serialize(reply, MessagingJson.Options) });
        using var producer = new Antiphon.Messaging.Client.KafkaAntiphonMessagingProducer(
            Options.Create(new Antiphon.Messaging.Client.AntiphonMessagingOptions { BootstrapServers = bootstrap, OutboundTopic = topic }));
        var next = reply with { OutboundOperationId = Guid.NewGuid() };
        await producer.SendAsync(next, ct);
        await producer.SendAsync(next, ct);
        await producer.SendAsync(reply with { OutboundOperationId = Guid.NewGuid() }, ct);
        await producer.SendAsync(reply with { AnsweredMessageIds = ["13"] }, ct);
        var adapter = new AcceptanceProbe();
        using var gateway = new GatewayOutboundService([adapter], Options.Create(new AntiphonGatewayOptions
        {
            BootstrapServers = bootstrap, ConsumerGroup = Guid.NewGuid().ToString("N"), OutboundTopic = topic,
        }), Microsoft.Extensions.Logging.Abstractions.NullLogger<GatewayOutboundService>.Instance, store.Store);
        await gateway.StartAsync(ct);
        try { await adapter.Barrier.Task.WaitAsync(TimeSpan.FromSeconds(45)); }
        finally { await gateway.StopAsync(ct); }
        adapter.Calls.ShouldBe(2);
        using var scope = store.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        db.GatewayOutboundOperations.Single(o => o.Id == topic + "/0/0").AcceptedAt.ShouldBeNull();
        db.GatewayOutboundOperations.Single(o => o.Id == topic + "/id/" + next.OutboundOperationId!.Value.ToString("N"))
            .ProviderMessageId.ShouldBe("14");
    }

    private sealed class AcceptanceProbe : IChannelAdapter
    {
        public bool RejectFirst { get; init; }
        public bool LoseSecondResponse { get; init; }
        public int Calls;
        public TaskCompletionSource Accepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Barrier { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Channel => "telegram";
        public ChannelCapabilities Capabilities => new() { Channel = Channel };
        public IAsyncEnumerable<ChannelMessage> ReceiveAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SendResult> SendAsync(ChannelReply reply, CancellationToken cancellationToken)
        {
            if (reply.AnsweredMessageIds.Single() == "refused")
                return Task.FromResult(SendResult.Rejected("synthetic refusal"));
            if (reply.AnsweredMessageIds.Single() == "13") Barrier.TrySetResult();
            else
            {
                var attempt = Interlocked.Increment(ref Calls);
                Accepted.TrySetResult();
                if (RejectFirst && attempt == 1)
                    return Task.FromResult(SendResult.Rejected("synthetic refusal"));
                if (LoseSecondResponse && attempt == 2)
                    return Task.FromResult(SendResult.Failed("synthetic lost provider response"));
            }
            return Task.FromResult(SendResult.Sent("14"));
        }
    }

    private sealed class ObservedSink(IInboundReceiptSink inner) : IInboundReceiptSink
    {
        private int _calls;
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task RecordAsync(ChannelMessage message, string envelopeJson, string topic, int partition,
            long offset, CancellationToken cancellationToken)
        {
            await inner.RecordAsync(message, envelopeJson, topic, partition, offset, cancellationToken);
            if (Interlocked.Increment(ref _calls) == 3) Completed.TrySetResult();
        }
    }

    [Test]
    public async Task Duplicate_key_persist_failure_does_not_stop_the_host()
    {
        if (_broker is null) Skip.Test("set ANTIPHON_BROKER_TESTS=1 with Docker running");

        var bootstrap = _broker!.GetBootstrapAddress();
        var topic = $"c0503-inbound-{Guid.NewGuid():N}";
        using (var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build())
        {
            await admin.CreateTopicsAsync(
                [new TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }]);
        }

        using (var producer = new ProducerBuilder<string, string>(
                   new ProducerConfig { BootstrapServers = bootstrap }).Build())
        {
            foreach (var channelMessageId in new[] { "662", "663" })
            {
                await producer.ProduceAsync(topic, new Message<string, string>
                {
                    Key = "chat-1",
                    Value = JsonSerializer.Serialize(
                        EfInboxReceiptStoreTests.Sample(channelMessageId), MessagingJson.Options),
                });
            }
        }

        var sink = new FirstThrowSink(EfInboxReceiptStoreTests.DuplicateInboxException());
        var logs = new List<string>();

        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddLogging();
        builder.Services.AddSingleton<ILogger<InboxConsumerService>>(new ListLogger<InboxConsumerService>(logs));
        builder.Services.AddSingleton(MessagingJson.Options);
        builder.Services.AddSingleton<IInboundReceiptSink>(sink);
        builder.Services.AddSingleton(Options.Create(new AntiphonGatewayOptions
        {
            BootstrapServers = bootstrap,
            InboundTopic = topic,
            ConsumerGroup = $"c0503-{Guid.NewGuid():N}",
        }));
        builder.Services.AddHostedService<InboxConsumerService>();

        using var host = builder.Build();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        await host.StartAsync();

        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (DateTime.UtcNow < deadline
               && !lifetime.ApplicationStopping.IsCancellationRequested
               && sink.Recorded.Count == 0)
        {
            await Task.Delay(100);
        }

        var hostStopped = lifetime.ApplicationStopping.IsCancellationRequested;
        await host.StopAsync(TimeSpan.FromSeconds(15));

        hostStopped.ShouldBeFalse("a persist failure faulted the BackgroundService and stopped the host");
        sink.Calls.ShouldBe(2);
        sink.Recorded.ShouldBe(["663"]);
        logs.ShouldContain(l => l.Contains("[inbox] duplicate receipt") && l.Contains("662"));
    }

    [Test]
    public async Task Non_duplicate_persist_failure_stops_the_host()
    {
        if (_broker is null) Skip.Test("set ANTIPHON_BROKER_TESTS=1 with Docker running");

        var bootstrap = _broker!.GetBootstrapAddress();
        var topic = $"c0503-inbound-{Guid.NewGuid():N}";
        using (var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build())
        {
            await admin.CreateTopicsAsync(
                [new TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }]);
        }

        using (var producer = new ProducerBuilder<string, string>(
                   new ProducerConfig { BootstrapServers = bootstrap }).Build())
        {
            await producer.ProduceAsync(topic, new Message<string, string>
            {
                Key = "chat-1",
                Value = JsonSerializer.Serialize(
                    EfInboxReceiptStoreTests.Sample("662"), MessagingJson.Options),
            });
        }

        var sink = new FirstThrowSink(EfInboxReceiptStoreTests.InboxConstraintFailureWithoutUniqueSqlState());
        var logs = new List<string>();

        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddLogging();
        builder.Services.AddSingleton<ILogger<InboxConsumerService>>(new ListLogger<InboxConsumerService>(logs));
        builder.Services.AddSingleton(MessagingJson.Options);
        builder.Services.AddSingleton<IInboundReceiptSink>(sink);
        builder.Services.AddSingleton(Options.Create(new AntiphonGatewayOptions
        {
            BootstrapServers = bootstrap,
            InboundTopic = topic,
            ConsumerGroup = $"c0503-{Guid.NewGuid():N}",
        }));
        builder.Services.AddHostedService<InboxConsumerService>();

        using var host = builder.Build();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        await host.StartAsync();

        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (DateTime.UtcNow < deadline && !lifetime.ApplicationStopping.IsCancellationRequested)
            await Task.Delay(100);

        var hostStopped = lifetime.ApplicationStopping.IsCancellationRequested;
        await host.StopAsync(TimeSpan.FromSeconds(15));

        hostStopped.ShouldBeTrue(
            "a non-duplicate persist failure must still crash-stop the host so Kafka does not auto-commit a dropped message");
        sink.Calls.ShouldBe(1);
        sink.Recorded.ShouldBeEmpty();
        logs.ShouldNotContain(l => l.Contains("[inbox] persist failed"));
    }

    private sealed class FirstThrowSink(Exception first) : IInboundReceiptSink
    {
        public int Calls;
        public List<string> Recorded { get; } = [];

        public Task RecordAsync(
            ChannelMessage message, string envelopeJson, string topic, int partition, long offset,
            CancellationToken cancellationToken)
        {
            var n = Interlocked.Increment(ref Calls);
            if (n == 1)
                throw first;
            Recorded.Add(message.ChannelMessageId);
            return Task.CompletedTask;
        }
    }

    private sealed class ListLogger<T>(List<string> sink) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (sink) sink.Add(formatter(state, exception));
        }
    }
}
