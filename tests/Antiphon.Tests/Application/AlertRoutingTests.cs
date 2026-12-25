using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Messaging.Gateway;
using Antiphon.Messaging.Slack;
using Antiphon.Messaging.Tests.FakeSlack;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using System.Data.Common;
using Testcontainers.Redpanda;

namespace Antiphon.Tests.Application;

/// <summary>
/// Alert routing + the Q6 hard send window: at most one channel message per sink per window,
/// everything inside grouped into a deduped digest; severity thresholds respected per sink;
/// delivery uses the standard ChannelReply shape the gateway understands.
/// </summary>
[Category("Integration")]
[NotInParallel("AlertRouting")]
[ParallelLimiter<ProcessSpawnLimit>]
public class AlertRoutingTests
{
    [Test]
    public async Task C2126_Persisted_critical_alert_reaches_the_recipient_after_restart(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var dbOptions = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var verify = new AppDbContext(dbOptions);
        var destination = "C" + Guid.NewGuid().ToString("N");
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var now = clock.GetUtcNow().UtcDateTime;
        verify.ChatChannels.Add(new ChatChannel
        {
            Id = Guid.NewGuid(), Provider = "slack", ExternalId = destination, Enabled = true,
            AlertMinSeverity = AlertSeverity.Critical, CreatedAt = now, UpdatedAt = now,
        });
        await verify.SaveChangesAsync(ct);

        await using var broker = new RedpandaBuilder(SharedRedpandaBroker.Image).Build();
        using (TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "disk-alert-broker"))
        using (var startBudget = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            startBudget.CancelAfter(TimeSpan.FromSeconds(120));
            await broker.StartAsync(startBudget.Token);
        }
        var topic = "disk-alert-" + Guid.NewGuid().ToString("N");
        var bootstrap = broker.GetBootstrapAddress();
        using (var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build())
            await admin.CreateTopicsAsync([new TopicSpecification
            {
                Name = topic, NumPartitions = 1, ReplicationFactor = 1,
            }]).WaitAsync(TimeSpan.FromSeconds(30), ct);
        using var producer = new KafkaAntiphonMessagingProducer(Options.Create(new AntiphonMessagingOptions
        {
            BootstrapServers = bootstrap, OutboundTopic = topic,
        }));
        await using var recipient = new FakeSlackServer();
        await recipient.StartAsync();
        using var http = new HttpClient();
        await using var adapter = new SlackChannelAdapter(http, new SlackSettings
        {
            ApiBaseUrl = recipient.ApiBaseUrl, BotToken = recipient.BotToken, AppToken = recipient.AppToken,
        }, NullLogger<SlackChannelAdapter>.Instance);
        using var gateway = new GatewayOutboundService([adapter], Options.Create(new AntiphonGatewayOptions
        {
            BootstrapServers = bootstrap, OutboundTopic = topic, ConsumerGroup = topic, AutoOffsetReset = "Earliest",
        }), NullLogger<GatewayOutboundService>.Instance);
        await gateway.StartAsync(ct);
        try
        {
            var id = Guid.NewGuid();
            var key = "workspace-disk-low:runner:/tmp:Critical";
            var detail = $"/tmp has 9 GiB free. Dispatch is held. Observation {id:N}";
            var raise = new AlertRaise(AlertSeverity.Critical, "workspace-disk", "Low disk", detail, key);
            var fault = new AlertSinkReadFault { Enabled = true };
            var failingOptions = new DbContextOptionsBuilder<AppDbContext>(dbOptions).AddInterceptors(fault).Options;
            await using (var first = AlertServices(failingOptions))
            await using (var intake = first.CreateAsyncScope())
                (await intake.ServiceProvider.GetRequiredService<IAlertService>().TryRaiseAsync(id, raise, ct)).ShouldBeFalse();

            var saved = await verify.Alerts.AsNoTracking().SingleAsync(ct);
            saved.Id.ShouldBe(id);
            saved.RoutedAt.ShouldBeNull();
            recipient.SentMessages.ShouldBeEmpty();

            // Dispose the process-local throttle and intake before creating a new
            // service provider. The restarted service only has the Postgres row.
            Guid[] crossings;
            await using (var restarted = AlertServices(dbOptions))
            {
                (await FlushAsync(restarted)).ShouldBe(1, "the restarted flusher must pick up the persisted alert");
                (await ReceiveAsync(1)).ShouldContain(detail);
                var routed = await verify.Alerts.AsNoTracking().SingleAsync(ct);
                routed.Id.ShouldBe(id);
                routed.RoutedAt.ShouldNotBeNull();

                // The legacy send occupies the real sink's five-minute window. Lose the
                // entire in-memory throttle with all three ledger severities waiting.
                await verify.ChatChannels.Where(channel => channel.ExternalId == destination).ExecuteUpdateAsync(update => update
                    .SetProperty(channel => channel.AlertMinSeverity, AlertSeverity.Warning), ct);
                await ObserveAsync(restarted, 28);
                await ObserveAsync(restarted, 10);
                (await FlushAsync(restarted)).ShouldBe(0);
                crossings = await verify.Alerts.Where(a => a.Id != id).Select(a => a.Id).ToArrayAsync(ct);
                crossings.Length.ShouldBe(3);
                await AssertPendingAsync(crossings);
            }

            clock.Advance(TimeSpan.FromMinutes(6));
            var rejected = new RejectEnqueue();
            await using (var retry = AlertServices(dbOptions, rejected))
            {
                await ObserveAsync(retry, 150);
                (await FlushAsync(retry)).ShouldBe(0);
                rejected.Attempts.ShouldBe(1);
                await AssertPendingAsync(crossings);
            }

            // Interrupt the database stamp after real broker acceptance. The recipient
            // sees the digest, but the next process still owes the same three IDs.
            var interruption = new StampInterruption();
            var interruptedOptions = new DbContextOptionsBuilder<AppDbContext>(dbOptions)
                .AddInterceptors(interruption).Options;
            await using (var interrupted = AlertServices(interruptedOptions))
            {
                await ObserveAsync(interrupted, 150);
                interruption.Enabled = true;
                await Should.ThrowAsync<IOException>(() => FlushAsync(interrupted));
                await AssertPendingAsync(crossings);
            }
            var digest = await ReceiveAsync(2);
            digest.ShouldContain("28 GiB free");
            digest.ShouldContain("10 GiB free");
            digest.Split("[workspace-disk]").Length.ShouldBe(4);

            await using (var replay = AlertServices(dbOptions))
            {
                await ObserveAsync(replay, 150);
                (await FlushAsync(replay)).ShouldBe(1);
                (await ReceiveAsync(3)).ShouldBe(digest, "the unstamped send is replayed at least once");
                (await verify.Alerts.Where(a => a.Id != id && a.RoutedAt != null)
                    .Select(a => a.Id).ToArrayAsync(ct)).ShouldBe(crossings, ignoreOrder: true);
                (await verify.WorkspaceDiskAlertStates.AnyAsync(s => s.PendingAlertId != null, ct)).ShouldBeFalse();
            }
            clock.Advance(TimeSpan.FromMinutes(6));
            await using var settled = AlertServices(dbOptions);
            await ObserveAsync(settled, 150);
            (await FlushAsync(settled)).ShouldBe(0);
            (await verify.Alerts.CountAsync(ct)).ShouldBe(4);
            recipient.SentMessages.Count.ShouldBe(3);
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await gateway.StopAsync(stop.Token);
        }

        async Task AssertPendingAsync(Guid[] expected)
        {
            var ids = await verify.WorkspaceDiskAlertStates.Where(s => s.PendingAlertId != null)
                .Select(s => s.PendingAlertId!.Value).ToArrayAsync(ct);
            ids.ShouldBe(expected, ignoreOrder: true);
            (await verify.Alerts.CountAsync(a => a.RoutedAt == null, ct)).ShouldBe(expected.Length);
        }

        async Task<string> ReceiveAsync(int count)
        {
            using (TestTiming.BeginPhase(TestPhaseKind.NetworkLoopback, "disk-alert-recipient"))
                await UnifiedOutboundTransport.WaitForAsync(() => recipient.SentMessages.Count >= count);
            var messages = recipient.SentMessages;
            messages.Count.ShouldBe(count);
            messages[^1].Channel.ShouldBe(destination);
            return messages[^1].Text.ShouldNotBeNull();
        }

        async Task ObserveAsync(ServiceProvider services, long freeGiB)
        {
            clock.Advance(TimeSpan.FromSeconds(15));
            var sample = HostStatsCacheTests.Sample(at: clock.GetUtcNow());
            var runner = new WorkspaceDiskAlertIntakeTests.PollRunner
            {
                Sample = sample with { Current = sample.Current! with { Disks = [new("/work", freeGiB << 30, 200L << 30)] } },
            };
            var settings = Options.Create(new HostStatsSettings());
            var cache = new HostStatsCache(settings.Value, clock);
            var pressure = new WorkspaceDiskPressure(cache, Options.Create(new WorkspaceDiskAlarmSettings
            {
                Runners = new() { [WorkspaceDiskAlertIntakeTests.PollRunner.Id] = "/work" },
            }), clock);
            using var poller = new HostStatsPollService(runner, cache, new HostStatsPollServiceTests.EmptyCounters(),
                services.GetRequiredService<IEventBus>(), settings, clock, NullLogger<HostStatsPollService>.Instance,
                diskPressure: pressure, scopes: services.GetRequiredService<IServiceScopeFactory>());
            await poller.TickOnceAsync(ct);
        }

        async Task<int> FlushAsync(ServiceProvider services)
        {
            await using var scope = services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<AlertDigestFlusher>().FlushDueAsync(ct);
        }

        ServiceProvider AlertServices(DbContextOptions<AppDbContext> options, IAntiphonMessagingProducer? transport = null) =>
            new ServiceCollection()
                .AddLogging()
                .AddSingleton<TimeProvider>(clock)
                .AddSingleton(Options.Create(new AlertsSettings()))
                .AddSingleton<IEventBus, MockEventBus>()
                .AddSingleton<IAntiphonMessagingProducer>(transport ?? producer)
                .AddSingleton<AlertThrottle>()
                .AddScoped(_ => new AppDbContext(options))
                .AddScoped<IChannelAlertStore, ChannelAlertStore>()
                .AddScoped<IAlertRouter, ChannelAlertRouter>()
                .AddScoped<IAlertStore, AlertStore>()
                .AddScoped<IUnitOfWork, EfUnitOfWork>()
                .AddScoped<IAlertService, AlertService>()
                .AddScoped<AlertService>()
                .AddScoped<IWorkspaceDiskAlertStore, WorkspaceDiskAlertStore>()
                .AddScoped<AlertDigestFlusher>()
                .BuildServiceProvider();
    }

    private sealed class RejectEnqueue : IAntiphonMessagingProducer
    {
        public int Attempts { get; private set; }

        public Task SendAsync(ChannelReply reply, CancellationToken cancellationToken = default)
        {
            Attempts++;
            throw new IOException("fixture broker enqueue failed");
        }
    }

    private sealed class StampInterruption : DbTransactionInterceptor
    {
        public bool Enabled { get; set; }

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default) =>
            Enabled ? throw new IOException("fixture interrupted before routing stamp")
                : base.TransactionStartingAsync(connection, eventData, result, cancellationToken);
    }

    [Test]
    public async Task C2126_Critical_disk_observation_reaches_recipient_after_intake_recovers()
    {
        var (host, peer, time, cache, bus, _) = await HostStatsPollServiceTests.SetupAsync();
        await using var ownedHost = host;
        await using var ownedPeer = peer;
        var (sinkId, destination) = await CreateSinkAsync(AlertSeverity.Critical);
        var volume = "/disk-alert-" + sinkId.ToString("N");
        var readFault = new AlertSinkReadFault { Enabled = true };
        var producer = new FakeAntiphonMessagingClient();
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>(TestDbFixture.CreateDbContextOptions())
            .AddInterceptors(readFault).Options;
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(time)
            .AddSingleton(Options.Create(new AlertsSettings { RoutingEnabled = true }))
            .AddSingleton<IEventBus, MockEventBus>()
            .AddSingleton<IAntiphonMessagingProducer>(producer)
            .AddSingleton<AlertThrottle>()
            .AddScoped(_ => new AppDbContext(dbOptions))
            .AddScoped<IChannelAlertStore, ChannelAlertStore>()
            .AddScoped<IAlertRouter, ChannelAlertRouter>()
            .AddScoped<IAlertStore, AlertStore>()
            .AddScoped<IUnitOfWork, EfUnitOfWork>()
            .AddScoped<IAlertService, AlertService>()
            .AddScoped<AlertService>()
            .AddScoped<IWorkspaceDiskAlertStore, WorkspaceDiskAlertStore>()
            .AddScoped<AlertDigestFlusher>()
            .BuildServiceProvider();
        await using var verify = CreateContext();
        var alerts = verify.Alerts.AsNoTracking().Where(row => row.Source == "workspace-disk"
            && row.Detail != null && row.Detail.StartsWith(volume + " "));
        try
        {
            var pressure = new WorkspaceDiskPressure(cache, Options.Create(new WorkspaceDiskAlarmSettings
            {
                Runners = new() { [host.AllowedRunnerId] = volume },
                WarnFreeGiB = 60,
            }), time);
            var poll = new HostStatsPollService(host.Directory, cache, new HostStatsPollServiceTests.EmptyCounters(),
                bus, Options.Create(new HostStatsSettings()), time, NullLogger<HostStatsPollService>.Instance,
                diskPressure: pressure, scopes: provider.GetRequiredService<IServiceScopeFactory>());
            const long giB = 1L << 30;
            var freeGiB = 50;
            peer.Reply = frame =>
            {
                if (frame.Operation != PhoneHomeOperation.HostStats)
                    return null;
                var sample = HostStatsCacheTests.Sample(at: time.GetUtcNow());
                return HostStatsPollServiceTests.Reply(frame, sample with
                {
                    Current = sample.Current! with { Disks = [new(volume, freeGiB * giB, 200 * giB)] }
                });
            };

            await poll.TickOnceAsync();
            var warning = await alerts.SingleAsync();
            warning.Severity.ShouldBe(AlertSeverity.Warning);

            freeGiB = 10;
            time.Advance(TimeSpan.FromSeconds(5));
            await poll.TickOnceAsync();
            producer.SentReplies.ShouldBeEmpty();

            freeGiB = 150;
            time.Advance(TimeSpan.FromSeconds(5));
            readFault.Enabled = false;
            await poll.TickOnceAsync();
            await using var delivery = provider.CreateAsyncScope();
            var flusher = delivery.ServiceProvider.GetRequiredService<AlertDigestFlusher>();
            (await flusher.FlushDueAsync(default)).ShouldBeGreaterThan(0, "the recipient must get the transient Critical observation");
            var reply = producer.SentReplies.Where(reply => reply.ConversationId == destination).ShouldHaveSingleItem();
            reply.Text!.ShouldContain(volume + " has 10 GiB free");
            reply.Text!.ShouldContain("held");

            var persisted = await alerts.ToListAsync();
            persisted.Count.ShouldBe(3);
            persisted.Single(alert => alert.Severity == AlertSeverity.Error).Detail.ShouldContain("10 GiB free");
            persisted.Single(alert => alert.Severity == AlertSeverity.Warning).Id.ShouldBe(warning.Id);
            persisted.Single(alert => alert.Severity == AlertSeverity.Critical).RoutedAt.ShouldNotBeNull();
        }
        finally
        {
            await verify.WorkspaceDiskAlertStates.Where(row => row.VolumePath == volume).ExecuteDeleteAsync();
            await verify.Alerts.Where(row => row.Source == "workspace-disk" && row.Detail != null
                && row.Detail.StartsWith(volume + " ")).ExecuteDeleteAsync();
            await verify.ChatChannels.Where(channel => channel.Id == sinkId).ExecuteDeleteAsync();
        }
    }

    [Test]
    [Arguments("persistence")]
    [Arguments("routing")]
    public async Task Durable_alert_acceptance_retries_with_one_identity(string failure)
    {
        var (sinkId, marker) = await CreateSinkAsync(AlertSeverity.Warning);
        try
        {
            var id = Guid.NewGuid();
            var writeFault = new AlertWriteFault { Enabled = failure == "persistence" };
            var readFault = new AlertSinkReadFault { Enabled = failure == "routing" };
            var dbOptions = new DbContextOptionsBuilder<AppDbContext>(TestDbFixture.CreateDbContextOptions())
                .AddInterceptors(writeFault, readFault).Options;
            var producer = new FakeAntiphonMessagingClient();
            await using var provider = new ServiceCollection()
                .AddLogging()
                .AddSingleton(TimeProvider.System)
                .AddSingleton(Options.Create(new AlertsSettings { MinMinutesBetweenSends = 5, RoutingEnabled = true }))
                .AddSingleton<IEventBus, MockEventBus>()
                .AddSingleton<IAntiphonMessagingProducer>(producer)
                .AddSingleton<AlertThrottle>()
                .AddScoped(_ => new AppDbContext(dbOptions))
                .AddScoped<IChannelAlertStore, ChannelAlertStore>()
                .AddScoped<IAlertRouter, ChannelAlertRouter>()
                .AddScoped<IAlertStore, AlertStore>()
                .AddScoped<IUnitOfWork, EfUnitOfWork>()
                .AddScoped<IAlertService, AlertService>()
                .AddScoped<AlertDigestFlusher>()
                .BuildServiceProvider();
            var raise = new AlertRaise(AlertSeverity.Warning, "workspace-disk", "Runner disk space is low", DedupKey: id.ToString("N"));
            await using (var first = provider.CreateAsyncScope())
                (await first.ServiceProvider.GetRequiredService<IAlertService>().TryRaiseAsync(id, raise, default))
                    .ShouldBeFalse();

            await using var verify = CreateContext();
            (await verify.Alerts.CountAsync(row => row.Id == id)).ShouldBe(failure == "routing" ? 1 : 0);
            writeFault.Enabled = false;
            readFault.Enabled = false;
            await using var retry = provider.CreateAsyncScope();
            (await retry.ServiceProvider.GetRequiredService<IAlertService>().TryRaiseAsync(id, raise, default)).ShouldBeTrue();
            (await retry.ServiceProvider.GetRequiredService<AlertDigestFlusher>().FlushDueAsync(default)).ShouldBe(1);
            (await verify.Alerts.CountAsync(row => row.DedupKey == raise.DedupKey)).ShouldBe(1);
            producer.SentReplies.ShouldHaveSingleItem().ConversationId.ShouldBe(marker);
        }
        finally
        {
            await CleanupSinkAsync(sinkId);
        }
    }

    private sealed class AlertWriteFault : SaveChangesInterceptor
    {
        public bool Enabled { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Enabled && eventData.Context!.ChangeTracker.Entries<Alert>().Any(entry => entry.State == EntityState.Added))
                throw new IOException("fixture disk write unavailable");
            return ValueTask.FromResult(result);
        }
    }

    private sealed class AlertSinkReadFault : DbCommandInterceptor
    {
        public bool Enabled { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Enabled && command.CommandText.Contains("FROM \"ChatChannels\"", StringComparison.Ordinal))
                throw new IOException("fixture sink lookup unavailable");
            return ValueTask.FromResult(result);
        }
    }

    // ---------- helpers ----------

    private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    private static async Task<(Guid SinkId, string ExternalId)> CreateSinkAsync(AlertSeverity minSeverity)
    {
        var external = $"alert-sink-{Guid.NewGuid():N}";
        await using var db = CreateContext();
        var sink = new ChatChannel
        {
            Id = Guid.NewGuid(),
            Provider = "telegram",
            ExternalId = external,
            Kind = ChatChannelKind.Group,
            Title = "Antiphon Alerts (test)",
            Enabled = true,
            AlertMinSeverity = minSeverity,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.ChatChannels.Add(sink);
        await db.SaveChangesAsync();
        return (sink.Id, external);
    }

    private static async Task CleanupSinkAsync(Guid sinkId)
    {
        await using var db = CreateContext();
        await db.ChatChannels.Where(c => c.Id == sinkId).ExecuteDeleteAsync();
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
