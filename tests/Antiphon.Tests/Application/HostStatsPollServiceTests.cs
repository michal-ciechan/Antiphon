using System.Runtime.ExceptionServices;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class HostStatsPollServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);
    private const int DesktopSeats = 6;
    internal sealed class EmptyCounters : IHostStatsAntiphonCounters
    {
        public Task<IReadOnlyDictionary<string, HostStatsAntiphonDto>> ReadAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, HostStatsAntiphonDto>>(new Dictionary<string, HostStatsAntiphonDto>());
    }

    private static HostStatsPollService Service(PhoneHomeTestHost host, FakeTimeProvider time,
        HostStatsCache cache, RecordingHostStatsEventBus bus, ILogger<HostStatsPollService>? logger = null) =>
        new(host.Directory, cache, new EmptyCounters(), bus, Options.Create(new HostStatsSettings()),
            time, logger ?? NullLogger<HostStatsPollService>.Instance,
            Options.Create(new DelegationSettings { MaxConcurrentTasks = DesktopSeats }));

    internal static PhoneHomeFrame Reply(PhoneHomeFrame request, RunnerHostStatsDto dto) =>
        new(PhoneHomeFrameKind.Result, request.Epoch, request.RequestId, request.Operation,
            JsonSerializer.SerializeToElement(dto, PhoneHomeFraming.Json));

    internal static async Task<(PhoneHomeTestHost Host, PhoneHomeScriptedPeer Peer, FakeTimeProvider Time,
        HostStatsCache Cache, RecordingHostStatsEventBus Bus, HostStatsPollService Poll)> SetupAsync(
        ILogger<HostStatsPollService>? logger = null)
    {
        var time = new FakeTimeProvider(Now);
        var host = await PhoneHomeTestHost.StartAsync(clock: time);
        host.Local.HostStats = HostStatsCacheTests.Sample(cpu: 25);
        var peer = await host.ConnectPeerAsync();
        host.Directory.MarkRecovered(await host.WaitLiveAsync());
        peer.Reply = frame => frame.Operation == PhoneHomeOperation.HostStats
            ? Reply(frame, HostStatsCacheTests.Sample(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), 42))
            : null;
        var cache = new HostStatsCache(new HostStatsSettings(), time);
        var bus = new RecordingHostStatsEventBus();
        return (host, peer, time, cache, bus, Service(host, time, cache, bus, logger));
    }

    [Test]
    public async Task C2126_Pending_disk_escalation_retries_through_partial_recovery()
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        var (host, peer, time, cache, bus, _) = await SetupAsync();
        await using (host)
        await using (peer)
        {
            var options = TestDbFixture.CreateDbContextOptions(database.ConnectionString);
            var alerts = new DiskAlertIntake(options);
            await using var services = DiskAlertServices(options, time, alerts);
            var pressure = new WorkspaceDiskPressure(cache, Options.Create(new WorkspaceDiskAlarmSettings
            {
                Runners = new() { [host.AllowedRunnerId] = "/work" },
                WarnFreeGiB = 60,
            }), time);
            using var poll = new HostStatsPollService(host.Directory, cache, new EmptyCounters(), bus,
                Options.Create(new HostStatsSettings()), time, NullLogger<HostStatsPollService>.Instance,
                diskPressure: pressure, scopes: services.GetRequiredService<IServiceScopeFactory>());
            const long giB = 1L << 30;
            var freeGiB = 50;
            peer.Reply = frame =>
            {
                if (frame.Operation != PhoneHomeOperation.HostStats)
                    return null;
                var sample = HostStatsCacheTests.Sample(at: time.GetUtcNow());
                return Reply(frame, sample with { Current = sample.Current! with { Disks = [new("/work", freeGiB * giB, 200 * giB)] } });
            };
            await poll.TickOnceAsync();
            alerts.Attempts.ShouldHaveSingleItem().Raise.Severity.ShouldBe(AlertSeverity.Warning);

            freeGiB = 35;
            time.Advance(TimeSpan.FromSeconds(5));
            await poll.TickOnceAsync();
            var escalation = alerts.Attempts[1];
            escalation.Raise.Severity.ShouldBe(AlertSeverity.Error);

            freeGiB = 50;
            time.Advance(TimeSpan.FromSeconds(5));
            await poll.TickOnceAsync();
            alerts.Attempts.Count.ShouldBe(3, "an accepted Warning cannot suppress a pending Error");
            alerts.Attempts[2].ShouldBe(escalation);
            alerts.AcceptError = true;
            time.Advance(TimeSpan.FromSeconds(10));
            await poll.TickOnceAsync();
            alerts.Attempts[3].ShouldBe(escalation);

            time.Advance(TimeSpan.FromSeconds(5));
            await poll.TickOnceAsync();
            alerts.Attempts.Count.ShouldBe(4, "the accepted escalation is no longer pending");
            pressure.Read(host.AllowedRunnerId).ShouldSatisfyAllConditions(
                reading => reading!.Warn.ShouldBeTrue(), reading => reading!.Emergency.ShouldBeFalse());
        }
    }

    [Test]
    public async Task C2126_Volume_escalations_survive_another_volumes_pending_warning()
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        var (host, peer, time, cache, bus, _) = await SetupAsync();
        await using (host)
        await using (peer)
        {
            var options = TestDbFixture.CreateDbContextOptions(database.ConnectionString);
            var intake = new DiskAlertIntake(options) { AcceptWarning = false };
            await using var services = DiskAlertServices(options, time, intake);
            await using var verify = new AppDbContext(options);
            var pressure = new WorkspaceDiskPressure(cache, Options.Create(new WorkspaceDiskAlarmSettings
            {
                Runners = new() { [host.AllowedRunnerId] = "/work" },
                WarnFreeGiB = 60,
                IncludeRootAndTemp = true,
            }), time);
            using var poll = new HostStatsPollService(host.Directory, cache, new EmptyCounters(), bus,
                Options.Create(new HostStatsSettings()), time, NullLogger<HostStatsPollService>.Instance,
                diskPressure: pressure, scopes: services.GetRequiredService<IServiceScopeFactory>());
            const long giB = 1L << 30;
            var workFree = 50;
            var tempFree = 150;
            peer.Reply = frame =>
            {
                if (frame.Operation != PhoneHomeOperation.HostStats)
                    return null;
                var sample = HostStatsCacheTests.Sample(at: time.GetUtcNow());
                return Reply(frame, sample with
                {
                    Current = sample.Current! with { Disks = [new("/work", workFree * giB, 200 * giB), new("/tmp", tempFree * giB, 200 * giB)] }
                });
            };

            await poll.TickOnceAsync();
            var warning = intake.Attempts.ShouldHaveSingleItem();
            warning.Raise.Severity.ShouldBe(AlertSeverity.Warning);
            warning.Raise.Detail!.ShouldStartWith("/work has 50 GiB free");

            tempFree = 10;
            time.Advance(TimeSpan.FromSeconds(5));
            await poll.TickOnceAsync();
            var tempCritical = await verify.Alerts.AsNoTracking().SingleAsync(alert => alert.Severity == AlertSeverity.Critical);
            tempCritical.Detail!.ShouldStartWith("/tmp has 10 GiB free");
            intake.Attempts.Count(attempt => attempt == warning).ShouldBe(2);

            workFree = 9;
            time.Advance(TimeSpan.FromSeconds(10));
            await poll.TickOnceAsync();
            var workCritical = await verify.Alerts.AsNoTracking().SingleAsync(alert =>
                alert.Severity == AlertSeverity.Critical && alert.Id != tempCritical.Id);
            workCritical.Detail!.ShouldStartWith("/work has 9 GiB free");
            workCritical.Id.ShouldNotBe(tempCritical.Id);
            (await verify.WorkspaceDiskAlertStates.CountAsync(state =>
                state.Severity == AlertSeverity.Critical && state.PendingAlertId != null)).ShouldBe(2);
            intake.Attempts.Count(attempt => attempt == warning).ShouldBe(3);
        }
    }

    // CARD-2737: the disk alert phase deadline (5 s) runs on the service's clock, so a slow database on a
    // busy host does not end a phase in a test whose clock has not moved. Production keeps 5 s of real time.
    [Test]
    public async Task C2737_Disk_alert_phase_deadline_follows_the_service_clock()
    {
        var (host, peer, time, cache, bus, _) = await SetupAsync();
        await using (host)
        await using (peer)
        {
            var held = new HeldDiskAlertStore();
            await using var services = new ServiceCollection().AddSingleton<IWorkspaceDiskAlertStore>(held).BuildServiceProvider();
            var pressure = new WorkspaceDiskPressure(cache, Options.Create(new WorkspaceDiskAlarmSettings
            {
                Runners = new() { [host.AllowedRunnerId] = "/work" },
                WarnFreeGiB = 60,
            }), time);
            using var poll = new HostStatsPollService(host.Directory, cache, new EmptyCounters(), bus,
                Options.Create(new HostStatsSettings()), time, NullLogger<HostStatsPollService>.Instance,
                diskPressure: pressure, scopes: services.GetRequiredService<IServiceScopeFactory>());
            peer.Reply = frame =>
            {
                if (frame.Operation != PhoneHomeOperation.HostStats)
                    return null;
                var sample = HostStatsCacheTests.Sample(at: time.GetUtcNow());
                return Reply(frame, sample with { Current = sample.Current! with { Disks = [new("/work", 50L << 30, 200L << 30)] } });
            };

            var tick = poll.TickOnceAsync();
            var capture = await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            capture.IsCancellationRequested.ShouldBeFalse();
            time.Advance(TimeSpan.FromSeconds(5));
            capture.IsCancellationRequested.ShouldBeTrue("the capture phase deadline is 5 s on the service clock");
            await tick.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private sealed class HeldDiskAlertStore : IWorkspaceDiskAlertStore
    {
        public TaskCompletionSource<CancellationToken> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<IReadOnlyList<Antiphon.Server.Domain.Entities.Alert>> CaptureAsync(
            WorkspaceDiskAlertObservation observation, DateTime now, CancellationToken ct)
        {
            Entered.TrySetResult(ct);
            await Task.Delay(Timeout.Infinite, ct);
            return [];
        }
        public Task<IReadOnlyList<WorkspaceDiskAlertClaim>> ClaimDueAsync(DateTime now, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WorkspaceDiskAlertClaim>>([]);
        public Task<int> SettleAsync(WorkspaceDiskAlertClaim claim, bool accepted, DateTime now, CancellationToken ct) => Task.FromResult(0);
        public Task<int> PruneRetiredAsync(IReadOnlyList<WorkspaceDiskAlertVolume> watched, CancellationToken ct) => Task.FromResult(0);
    }

    private static ServiceProvider DiskAlertServices(DbContextOptions<AppDbContext> options, TimeProvider time,
        DiskAlertIntake intake) => new ServiceCollection()
        .AddScoped(_ => new AppDbContext(options))
        .AddScoped<IWorkspaceDiskAlertStore, WorkspaceDiskAlertStore>()
        .AddScoped<IAlertStore, AlertStore>()
        .AddScoped<IUnitOfWork, EfUnitOfWork>()
        .AddScoped<AlertService>()
        .AddSingleton<IAlertRouter>(intake)
        .AddSingleton<IEventBus, MockEventBus>()
        .AddSingleton(time)
        .AddSingleton(Options.Create(new AlertsSettings()))
        .AddLogging()
        .BuildServiceProvider();

    private sealed class DiskAlertIntake(DbContextOptions<AppDbContext> options) : IAlertRouter
    {
        public bool AcceptError { get; set; }
        public bool AcceptWarning { get; set; } = true;
        public List<(Guid Id, AlertRaise Raise)> Attempts { get; } = [];

        public async Task RouteAsync(Guid alertId, CancellationToken ct) => _ = await TryRouteAsync(alertId, ct);

        public async Task<bool> TryRouteAsync(Guid id, CancellationToken ct)
        {
            await using var db = new AppDbContext(options);
            var alert = await db.Alerts.AsNoTracking().SingleAsync(row => row.Id == id, ct);
            Attempts.Add((id, new AlertRaise(alert.Severity, alert.Source, alert.Title, alert.Detail, alert.DedupKey)));
            return alert.Severity switch
            {
                AlertSeverity.Warning => AcceptWarning,
                AlertSeverity.Error => AcceptError,
                _ => true,
            };
        }
    }

    [Test]
    public async Task Tick_fills_both_hosts_live_and_publishes_once_to_group_hosts()
    {
        var (host, peer, _, cache, bus, poll) = await SetupAsync();
        await using (host)
        await using (peer)
        {
            await poll.TickOnceAsync();
            var rows = cache.Project();
            rows.Count.ShouldBe(2);
            rows.ShouldAllBe(r => r.State == "live");
            rows.Single(r => r.HostId == host.AllowedRunnerId).Current!.CpuPercent.ShouldBe(42);
            rows.Single(r => r.HostId == host.AllowedRunnerId).Antiphon.SessionsLive.ShouldBe(0);
            rows.Single(r => r.HostId == host.AllowedRunnerId).Antiphon.SeatsDeclared.ShouldBe(1);
            rows.Single(r => r.HostId == "desktop").Antiphon.SeatsDeclared.ShouldBe(DesktopSeats);
            bus.Events.Count.ShouldBe(1);
            bus.Events[0].Group.ShouldBe("hosts");
            bus.Events[0].EventName.ShouldBe("HostStatsUpdated");
            await poll.TickOnceAsync();
            bus.Events.Count.ShouldBe(1);
        }
    }

    [Test]
    public async Task Silent_peer_goes_stale_while_desktop_stays_live()
    {
        var (host, peer, time, cache, _, poll) = await SetupAsync();
        await using (host)
        await using (peer)
        {
            await poll.TickOnceAsync();
            peer.SilentFor(PhoneHomeOperation.HostStats);
            time.Advance(TimeSpan.FromMilliseconds(12000));
            host.Local.HostStats = HostStatsCacheTests.Sample(at: time.GetUtcNow(), cpu: 25);
            var tick = poll.TickOnceAsync();
            while (peer.RequestCount(PhoneHomeOperation.HostStats) < 2)
                await Task.Delay(10);
            time.Advance(TimeSpan.FromMilliseconds(3000));
            await tick.WaitAsync(TimeSpan.FromSeconds(10));
            time.Advance(TimeSpan.FromMilliseconds(1));
            var rows = cache.Project();
            rows.Single(r => r.HostId == host.AllowedRunnerId).State.ShouldBe("stale");
            rows.Single(r => r.HostId == host.AllowedRunnerId).Current!.CpuPercent.ShouldBe(42);
            rows.Single(r => r.HostId == "desktop").State.ShouldBe("live");
        }
    }

    [Test]
    public async Task Unsupported_peer_projects_unsupported()
    {
        var (host, peer, _, cache, _, poll) = await SetupAsync();
        await using (host)
        await using (peer)
        {
            peer.Reply = frame => frame.Operation == PhoneHomeOperation.HostStats
                ? new PhoneHomeFrame(PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
                    ErrorCode: PhoneHomeProblemTypes.UnsupportedOperation, StatusCode: 400) : null;
            await poll.TickOnceAsync();
            var row = cache.Project().Single(r => r.HostId == host.AllowedRunnerId);
            row.State.ShouldBe("unsupported");
            row.Current.ShouldBeNull();
            cache.Project().Single(r => r.HostId == "desktop").State.ShouldBe("live");
        }
    }

    [Test]
    public async Task Local_client_fault_does_not_fault_the_tick()
    {
        var (host, peer, time, cache, _, poll) = await SetupAsync();
        await using (host)
        await using (peer)
        {
            host.Local.HostStatsFault = new HttpRequestException("fault");
            await Should.NotThrowAsync(() => poll.TickOnceAsync());
            cache.Project().Single(r => r.HostId == "desktop").State.ShouldBe("offline");
            cache.Project().Single(r => r.HostId == host.AllowedRunnerId).State.ShouldBe("live");
            host.Local.HostStatsFault = null;
            await poll.TickOnceAsync();
            host.Local.HostStatsFault = new HttpRequestException("fault again");
            await poll.TickOnceAsync();
            time.Advance(TimeSpan.FromMilliseconds(15001));
            var desktop = cache.Project().Single(r => r.HostId == "desktop");
            desktop.State.ShouldBe("stale");
            desktop.Current!.CpuPercent.ShouldBe(25);
        }
    }

    [Test]
    public async Task Disconnected_peer_projects_offline_and_recovers_live_on_reconnect()
    {
        var (host, peer, _, cache, _, poll) = await SetupAsync();
        await using (host)
        {
            await poll.TickOnceAsync();
            await peer.DisposeAsync();
            await poll.TickOnceAsync();
            var offline = cache.Project().Single(r => r.HostId == host.AllowedRunnerId);
            offline.State.ShouldBe("offline");
            offline.Current!.CpuPercent.ShouldBe(42);
            await using var next = await host.ConnectPeerAsync();
            host.Directory.MarkRecovered(await host.WaitLiveAsync());
            next.Reply = frame => frame.Operation == PhoneHomeOperation.HostStats
                ? Reply(frame, HostStatsCacheTests.Sample(cpu: 51)) : null;
            await poll.TickOnceAsync();
            cache.Project().Single(r => r.HostId == host.AllowedRunnerId).State.ShouldBe("live");
        }
    }

    [Test]
    public async Task Recovered_connection_bypasses_the_delay_on_its_predecessor()
    {
        var (host, peer, _, cache, _, poll) = await SetupAsync();
        await using (host)
        await using (peer)
        using (poll)
        {
            peer.Reply = frame => frame.Operation == PhoneHomeOperation.HostStats
                ? new PhoneHomeFrame(PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
                    StatusCode: 503, ErrorCode: PhoneHomeProblemTypes.Unavailable)
                : null;
            await poll.TickOnceAsync();
            cache.Project().Single(row => row.HostId == host.AllowedRunnerId).State.ShouldBe("offline");

            // Replace the connection before the poller can see a tick with no live socket.
            await using var replacement = await host.ConnectPeerAsync();
            host.Directory.MarkRecovered(await host.WaitLiveAsync());
            replacement.Reply = frame => frame.Operation == PhoneHomeOperation.HostStats
                ? Reply(frame, HostStatsCacheTests.Sample(cpu: 51))
                : null;
            await poll.TickOnceAsync();
            replacement.RequestCount(PhoneHomeOperation.HostStats).ShouldBe(1);
            cache.Project().Single(row => row.HostId == host.AllowedRunnerId).State.ShouldBe("live");
        }
    }

    [Test]
    public async Task Disconnected_runner_polls_without_throwing_and_stays_ineligible()
    {
        var time = new FakeTimeProvider(Now);
        await using var host = await PhoneHomeTestHost.StartAsync(clock: time);
        var cache = new HostStatsCache(new HostStatsSettings(), time);
        using var poll = Service(host, time, cache, new RecordingHostStatsEventBus());
        int failures = 0;
        var recording = new AsyncLocal<bool>();
        EventHandler<FirstChanceExceptionEventArgs> observe = (_, args) =>
        {
            if (recording.Value && args.Exception is ServiceUnavailableException)
                Interlocked.Increment(ref failures);
        };
        AppDomain.CurrentDomain.FirstChanceException += observe;
        try
        {
            recording.Value = true;
            for (int i = 0; i < 8; i++)
            {
                await poll.TickOnceAsync();
                time.Advance(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= observe;
        }

        failures.ShouldBe(0, "a disconnected runner is a normal outcome on every background tick");
        cache.Project().Single(row => row.HostId == host.AllowedRunnerId).State.ShouldBe("offline");
        (await host.Directory.DescribeAsync(host.AllowedRunnerId, CancellationToken.None))!.DispatchEligible.ShouldBeFalse();
    }

    [Test]
    public async Task Unavailable_poll_grows_to_the_cap_and_resets_after_recovery()
    {
        var logger = new PollLogger();
        var (host, peer, time, cache, _, poll) = await SetupAsync(logger);
        await using (host)
        await using (peer)
        using (poll)
        {
            var unavailable = true;
            peer.Reply = frame => frame.Operation != PhoneHomeOperation.HostStats ? null
                : unavailable
                    ? new PhoneHomeFrame(PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
                        StatusCode: 503, ErrorCode: PhoneHomeProblemTypes.Unavailable)
                    : Reply(frame, HostStatsCacheTests.Sample(at: time.GetUtcNow()));
            var throws = 0;
            var recording = new AsyncLocal<bool>();
            EventHandler<FirstChanceExceptionEventArgs> observe = (_, args) =>
            {
                if (recording.Value && args.Exception is ServiceUnavailableException)
                    Interlocked.Increment(ref throws);
            };
            AppDomain.CurrentDomain.FirstChanceException += observe;
            try
            {
                recording.Value = true;
                await poll.TickOnceAsync();
                for (var seconds = 5; seconds <= 60; seconds += 5)
                {
                    time.Advance(TimeSpan.FromSeconds(5));
                    unavailable = seconds < 60;
                    await poll.TickOnceAsync();
                    var expected = seconds switch { < 10 => 1, < 30 => 2, < 60 => 3, _ => 4 };
                    peer.RequestCount(PhoneHomeOperation.HostStats).ShouldBe(expected, $"at {seconds}s");
                }
                cache.Project().Single(row => row.HostId == host.AllowedRunnerId).State.ShouldBe("live");
                logger.Messages.Count(message => message.Contains("became unavailable")).ShouldBe(1);
                logger.Messages.Count(message => message.Contains("recovered")).ShouldBe(1);

                unavailable = true;
                for (var seconds = 65; seconds <= 75; seconds += 5)
                {
                    time.Advance(TimeSpan.FromSeconds(5));
                    await poll.TickOnceAsync();
                    peer.RequestCount(PhoneHomeOperation.HostStats).ShouldBe(seconds < 75 ? 5 : 6, $"at {seconds}s");
                }
                logger.Messages.Count(message => message.Contains("became unavailable")).ShouldBe(2);
                throws.ShouldBe(0);
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= observe;
            }
        }
    }

    [Test]
    public async Task Malformed_poll_reply_is_reported_and_the_next_tick_is_not_backed_off()
    {
        var logger = new PollLogger();
        var (host, peer, _, cache, _, poll) = await SetupAsync(logger);
        await using (host)
        await using (peer)
        using (poll)
        {
            peer.Reply = frame => frame.Operation == PhoneHomeOperation.HostStats
                ? new PhoneHomeFrame(PhoneHomeFrameKind.Result, frame.Epoch, frame.RequestId, frame.Operation,
                    JsonSerializer.SerializeToElement("malformed stats"))
                : null;
            await poll.TickOnceAsync();
            logger.Faults.ShouldHaveSingleItem().ShouldBeAssignableTo<JsonException>();
            peer.Reply = frame => frame.Operation == PhoneHomeOperation.HostStats
                ? Reply(frame, HostStatsCacheTests.Sample())
                : null;
            await poll.TickOnceAsync();
            peer.RequestCount(PhoneHomeOperation.HostStats).ShouldBe(2);
            cache.Project().Single(row => row.HostId == host.AllowedRunnerId).State.ShouldBe("live");
        }
    }

    private sealed class PollLogger : ILogger<HostStatsPollService>
    {
        public List<string> Messages { get; } = [];
        public List<Exception> Faults { get; } = [];
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
            if (logLevel >= LogLevel.Warning && exception is not null)
                Faults.Add(exception);
        }
    }

    // CARD-1663 D-1: the Hosts card reads the directory state, so a retired or draining runner
    // that is offline says so instead of stale; an offline runner with no state is unchanged.
    private static async Task<HostStatsDto> OfflineRowAsync(RunnerState? state)
    {
        var (host, peer, _, cache, _, poll) = await SetupAsync();
        await using (host)
        {
            await poll.TickOnceAsync();
            await peer.DisposeAsync();
            if (state is not null)
                host.Directory.ApplyState(host.AllowedRunnerId, state);
            await poll.TickOnceAsync();
            return cache.Project().Single(r => r.HostId == host.AllowedRunnerId);
        }
    }

    [Test]
    public async Task C1663_a_retired_offline_runner_reads_retired_not_stale()
    {
        var row = await OfflineRowAsync(new RunnerState(true, Now, "rolling", null, true, Now, Now, "idle"));
        row.State.ShouldBe("offline");
        row.Reason.ShouldBe("retired");
    }

    [Test]
    public async Task C1663_a_draining_offline_runner_reads_draining_not_stale()
    {
        var row = await OfflineRowAsync(new RunnerState(true, Now, "rolling", null, false, null, null, null));
        row.State.ShouldBe("offline");
        row.Reason.ShouldBe("draining");
    }

    [Test]
    public async Task C1663_an_offline_runner_without_state_keeps_its_reason()
    {
        var row = await OfflineRowAsync(null);
        row.State.ShouldBe("offline");
        row.Reason.ShouldBe("stale");
    }

    // CARD-1672 (M1663-6): only an ineligible runner reads the directory state. An eligible runner
    // that is draining and whose stats read fails keeps the reason it had before CARD-1663.
    [Test]
    public async Task C1672_an_eligible_draining_runner_whose_stats_fail_keeps_its_old_reason()
    {
        var (host, peer, _, cache, _, poll) = await SetupAsync();
        await using (host)
        await using (peer)
        {
            host.Directory.ApplyState(host.AllowedRunnerId,
                new RunnerState(true, Now, "rolling", null, false, null, null, null));
            peer.Reply = frame => frame.Operation == PhoneHomeOperation.HostStats
                ? Reply(frame, HostStatsCacheTests.Sample() with { At = null }) : null;
            (await host.Directory.DescribeAsync(host.AllowedRunnerId, CancellationToken.None))!
                .DispatchEligible.ShouldBeTrue();
            await poll.TickOnceAsync();
            var row = cache.Project().Single(r => r.HostId == host.AllowedRunnerId);
            row.State.ShouldBe("offline");
            row.Reason.ShouldBe("unavailable");
        }
    }

    [Test]
    public async Task Publish_failure_does_not_fault_the_tick_and_the_next_tick_republishes()
    {
        var (host, peer, _, _, bus, poll) = await SetupAsync();
        await using (host)
        await using (peer)
        {
            bus.ThrowOnce = true;
            await Should.NotThrowAsync(() => poll.TickOnceAsync());
            bus.Events.Count.ShouldBe(0);
            await poll.TickOnceAsync();
            bus.Events.Count.ShouldBe(1);
        }
    }
}
