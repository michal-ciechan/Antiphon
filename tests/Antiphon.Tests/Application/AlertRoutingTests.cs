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
            await using var restarted = AlertServices(dbOptions);
            await using var delivery = restarted.CreateAsyncScope();
            var flush = delivery.ServiceProvider.GetRequiredService<AlertDigestFlusher>();
            (await flush.FlushDueAsync(ct)).ShouldBe(1, "the restarted flusher must pick up the persisted alert");
            using (TestTiming.BeginPhase(TestPhaseKind.NetworkLoopback, "disk-alert-recipient"))
                await UnifiedOutboundTransport.WaitForAsync(() => recipient.SentMessages.Count > 0);
            var received = recipient.SentMessages.ShouldHaveSingleItem();
            received.Channel.ShouldBe(destination);
            received.Text!.ShouldContain(detail);
            var routed = await verify.Alerts.AsNoTracking().SingleAsync(ct);
            routed.Id.ShouldBe(id);
            routed.RoutedAt.ShouldNotBeNull();
            clock.Advance(TimeSpan.FromMinutes(6));
            (await flush.FlushDueAsync(ct)).ShouldBe(0);
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await gateway.StopAsync(stop.Token);
        }

        ServiceProvider AlertServices(DbContextOptions<AppDbContext> options) =>
            new ServiceCollection()
                .AddLogging()
                .AddSingleton<TimeProvider>(clock)
                .AddSingleton(Options.Create(new AlertsSettings()))
                .AddSingleton<IEventBus, MockEventBus>()
                .AddSingleton<IAntiphonMessagingProducer>(producer)
                .AddSingleton<AlertThrottle>()
                .AddScoped(_ => new AppDbContext(options))
                .AddScoped<IAlertRouter, ChannelAlertRouter>()
                .AddScoped<IAlertStore, AlertStore>()
                .AddScoped<IUnitOfWork, EfUnitOfWork>()
                .AddScoped<IAlertService, AlertService>()
                .AddScoped<AlertDigestFlusher>()
                .BuildServiceProvider();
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
            .AddScoped<IAlertRouter, ChannelAlertRouter>()
            .AddScoped<IAlertStore, AlertStore>()
            .AddScoped<IUnitOfWork, EfUnitOfWork>()
            .AddScoped<IAlertService, AlertService>()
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
            persisted.Count.ShouldBe(2);
            persisted.Single(alert => alert.Severity == AlertSeverity.Warning).Id.ShouldBe(warning.Id);
            persisted.Single(alert => alert.Severity == AlertSeverity.Critical).RoutedAt.ShouldNotBeNull();
        }
        finally
        {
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

    [Test]
    public async Task Failed_send_leaves_the_configured_sink_digest_pending()
    {
        var (sinkId, marker) = await CreateSinkAsync(AlertSeverity.Warning);
        try
        {
            var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
            var throttle = new AlertThrottle();
            var producer = new FailFirstSend();
            var settings = Options.Create(new AlertsSettings { MinMinutesBetweenSends = 5 });
            await using var db = CreateContext();
            var alert = NewAlert(AlertSeverity.Warning, "workspace-disk", "Runner disk space is low", null, "disk");
            db.Alerts.Add(alert);
            await db.SaveChangesAsync();
            await new ChannelAlertRouter(db, throttle, settings, NullLogger<ChannelAlertRouter>.Instance)
                .RouteAsync(alert.Id, CancellationToken.None);
            var flusher = new AlertDigestFlusher(db, throttle, producer, settings, clock,
                NullLogger<AlertDigestFlusher>.Instance);

            (await flusher.FlushDueAsync(CancellationToken.None)).ShouldBe(0);
            (await db.Alerts.AsNoTracking().SingleAsync(row => row.Id == alert.Id)).RoutedAt.ShouldBeNull();
            (await flusher.FlushDueAsync(CancellationToken.None)).ShouldBe(1);
            producer.Delivered.ShouldHaveSingleItem().ConversationId.ShouldBe(marker);
            (await flusher.FlushDueAsync(CancellationToken.None)).ShouldBe(0);
            (await db.Alerts.AsNoTracking().SingleAsync(row => row.Id == alert.Id)).RoutedAt.ShouldNotBeNull();
        }
        finally
        {
            await CleanupSinkAsync(sinkId);
        }
    }

    private sealed class FailFirstSend : IAntiphonMessagingProducer
    {
        public List<ChannelReply> Delivered { get; } = [];
        private bool _failed;

        public Task SendAsync(ChannelReply reply, CancellationToken cancellationToken = default)
        {
            if (!_failed)
            {
                _failed = true;
                throw new IOException("fixture messaging transport unavailable");
            }
            Delivered.Add(reply);
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task Burst_collapses_to_one_grouped_digest_and_window_blocks_the_next_send()
    {
        var (sinkId, marker) = await CreateSinkAsync(AlertSeverity.Warning);
        try
        {
            var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
            var throttle = new AlertThrottle();
            var producer = new FakeAntiphonMessagingClient();
            var settings = Options.Create(new AlertsSettings { MinMinutesBetweenSends = 5 });

            // A burst: 3x the same crash + 1 launch failure, all routed into the throttle.
            await using (var db = CreateContext())
            {
                var router = new ChannelAlertRouter(
                    db, throttle, settings, NullLogger<ChannelAlertRouter>.Instance);
                foreach (var alert in new[]
                {
                    NewAlert(AlertSeverity.Warning, "supervisor", "Crash: agent supervision", "crash-1", "k1"),
                    NewAlert(AlertSeverity.Warning, "supervisor", "Crash: agent supervision", "crash-2", "k1"),
                    NewAlert(AlertSeverity.Warning, "supervisor", "Crash: agent supervision", "crash-3", "k1"),
                    NewAlert(AlertSeverity.Error, "launch", "Launch failed", "boom", "k2"),
                })
                {
                    db.Alerts.Add(alert);
                    await db.SaveChangesAsync();
                    await router.RouteAsync(alert.Id, CancellationToken.None);
                }
            }

            // First flush sends ONE message containing both groups (worst severity first, ×3 count).
            await using (var db = CreateContext())
            {
                var flusher = new AlertDigestFlusher(
                    db, throttle, producer, settings, clock, NullLogger<AlertDigestFlusher>.Instance);
                (await flusher.FlushDueAsync(CancellationToken.None)).ShouldBe(1);
            }

            producer.SentReplies.Count.ShouldBe(1);
            var text = producer.SentReplies[0].Text!;
            text.ShouldContain("Launch failed");
            text.ShouldContain("Crash: agent supervision ×3");
            text.IndexOf("Launch failed", StringComparison.Ordinal)
                .ShouldBeLessThan(text.IndexOf("Crash", StringComparison.Ordinal), "worst severity first");
            producer.SentReplies[0].ConversationId.ShouldBe(marker);

            // New alert inside the window: accumulates, does NOT send.
            await using (var db = CreateContext())
            {
                var router = new ChannelAlertRouter(
                    db, throttle, settings, NullLogger<ChannelAlertRouter>.Instance);
                var alert = NewAlert(AlertSeverity.Warning, "supervisor", "Crash: agent supervision", "crash-4", "k1");
                db.Alerts.Add(alert);
                await db.SaveChangesAsync();
                await router.RouteAsync(alert.Id, CancellationToken.None);

                var flusher = new AlertDigestFlusher(
                    db, throttle, producer, settings, clock, NullLogger<AlertDigestFlusher>.Instance);
                clock.Advance(TimeSpan.FromMinutes(2));
                (await flusher.FlushDueAsync(CancellationToken.None)).ShouldBe(0);

                // Window elapses -> second digest goes out.
                clock.Advance(TimeSpan.FromMinutes(4));
                (await flusher.FlushDueAsync(CancellationToken.None)).ShouldBe(1);
            }

            producer.SentReplies.Count.ShouldBe(2);
        }
        finally
        {
            await CleanupSinkAsync(sinkId);
        }
    }

    [Test]
    public async Task Severity_threshold_filters_per_sink_and_routed_alerts_are_marked()
    {
        var (sinkId, _) = await CreateSinkAsync(AlertSeverity.Error);
        try
        {
            var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
            var throttle = new AlertThrottle();
            var producer = new FakeAntiphonMessagingClient();
            var settings = Options.Create(new AlertsSettings { MinMinutesBetweenSends = 5 });

            Guid errorAlertId;
            await using (var db = CreateContext())
            {
                var router = new ChannelAlertRouter(
                    db, throttle, settings, NullLogger<ChannelAlertRouter>.Instance);

                var warning = NewAlert(AlertSeverity.Warning, "reconciler", "Below threshold", null, "w");
                var error = NewAlert(AlertSeverity.Error, "launch", "At threshold", null, "e");
                db.Alerts.AddRange(warning, error);
                await db.SaveChangesAsync();
                errorAlertId = error.Id;
                await router.RouteAsync(warning.Id, CancellationToken.None);
                await router.RouteAsync(error.Id, CancellationToken.None);

                var flusher = new AlertDigestFlusher(
                    db, throttle, producer, settings, clock, NullLogger<AlertDigestFlusher>.Instance);
                (await flusher.FlushDueAsync(CancellationToken.None)).ShouldBe(1);
            }

            producer.SentReplies.Count.ShouldBe(1);
            producer.SentReplies[0].Text!.ShouldContain("At threshold");
            producer.SentReplies[0].Text!.ShouldNotContain("Below threshold");

            await using (var verify = CreateContext())
            {
                var routed = await verify.Alerts.SingleAsync(a => a.Id == errorAlertId);
                routed.RoutedAt.ShouldNotBeNull();
                routed.SuppressedCount.ShouldBe(0);
            }
        }
        finally
        {
            await CleanupSinkAsync(sinkId);
        }
    }

    // ---------- helpers ----------

    private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    private static Alert NewAlert(
        AlertSeverity severity, string source, string title, string? detail, string dedupKey) =>
        new()
        {
            Id = Guid.NewGuid(),
            Severity = severity,
            Source = source,
            Title = title,
            Detail = detail,
            DedupKey = dedupKey,
            CreatedAt = DateTime.UtcNow,
        };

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
        await db.Alerts.Where(a => a.Source == "supervisor" && a.Title == "Crash: agent supervision"
            || a.Title == "Launch failed" || a.Title == "Below threshold" || a.Title == "At threshold")
            .ExecuteDeleteAsync();
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
