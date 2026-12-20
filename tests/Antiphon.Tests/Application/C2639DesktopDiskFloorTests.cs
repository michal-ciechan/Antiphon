using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Testcontainers.Redpanda;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2639: the desktop joins the workspace disk alarm on its C:\ drive root with absolute floors
/// only, and a desktop Worktree task waits below <see cref="WorkspaceDiskAlarmSettings.HoldFreeGiB"/>.
/// Nothing here deletes anything. The drive-root logic is pure string matching, so it runs on Linux.
/// </summary>
[Category("Integration")]
[NotInParallel("card-0505-advisory-lock")]
public sealed class C2639DesktopDiskFloorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private const long GiB = 1L << 30;
    private const string Desktop = RunnerPlatformWire.DesktopId;
    private const string RunnerCwd = @"C:\src\Antiphon\src\Antiphon.SessionRunner";
    private const string RunnerLogs = @"C:\logs\antiphon\session-runner";

    // V-1. Both reported C: paths are one volume: one reading at the lowest free bytes, one attention row.
    [Test]
    [Timeout(30_000)]
    public async Task Desktop_drive_root_reads_both_C_paths_as_one_volume()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = new FakeTimeProvider(Now);
        var cache = new HostStatsCache(new HostStatsSettings(), clock);
        var settings = Settings();
        var pressure = new WorkspaceDiskPressure(cache, Options.Create(settings), clock);

        // Before the first poll there is no reading and no row.
        pressure.Read(Desktop, retainStaleHold: true).ShouldBeNull("never-sampled-fails-open");
        (await ReadAttentionAsync(schema, cache, settings, clock)).ShouldBeEmpty("never-sampled-no-row");

        // Sampled but C: unreadable (no C: path reported): no reading, so dispatch stays open, and the alarm says so.
        Record(cache, Desktop, clock.GetUtcNow(), (@"D:\data", 500 * GiB, 1000 * GiB));
        pressure.Read(Desktop, retainStaleHold: true).ShouldBeNull("unreadable-fails-open");
        var unreadable = (await ReadAttentionAsync(schema, cache, settings, clock)).ShouldHaveSingleItem("unreadable-row");
        unreadable.ConditionKey.ShouldBe("workspace-disk-unreadable:desktop");
        unreadable.Severity.ShouldBe(AlertSeverity.Warning);

        Record(cache, Desktop, clock.GetUtcNow(), (RunnerCwd, 12 * GiB, 1862 * GiB), (RunnerLogs, 10 * GiB, 1862 * GiB));

        var reading = pressure.ReadVolumes(Desktop, retainStaleHold: false).ShouldHaveSingleItem("one-reading-per-volume");
        reading.Disk.Path.ShouldBe(@"C:\");
        reading.Disk.FreeBytes.ShouldBe(10 * GiB, "lowest-free-wins");
        reading.Hold.ShouldBeTrue("hold");
        reading.Emergency.ShouldBeTrue("emergency");
        reading.Warn.ShouldBeTrue("warn");

        var rows = await ReadAttentionAsync(schema, cache, settings, clock);
        var row = rows.ShouldHaveSingleItem("one-desktop-row");
        row.ConditionKey.ShouldBe("workspace-disk-low:desktop");
        row.Evidence.ShouldContain(@"path=C:\");
        row.Headline.ShouldContain("manual on the desktop");

        // Availability: once the low C: sample is stale and the runner reports no C: path, the drive root fails
        // open (no retained hold) and the unreadable alarm returns.
        clock.Advance(TimeSpan.FromMinutes(settings.SampleFreshMinutes + 1));
        Record(cache, Desktop, clock.GetUtcNow(), (@"D:\data", 500 * GiB, 1000 * GiB));
        pressure.Read(Desktop, retainStaleHold: true).ShouldBeNull("stale-low-sample-fails-open");
        (await ReadAttentionAsync(schema, cache, settings, clock)).ShouldHaveSingleItem("stale-unreadable-row")
            .ConditionKey.ShouldBe("workspace-disk-unreadable:desktop");
    }

    // V-2. A drive root matches only a path on the same letter followed by ":\".
    [Test]
    [Timeout(10_000)]
    [Arguments(@"c:\x", true)]
    [Arguments(@"C:\", true)]
    [Arguments(@"D:\x", false)]
    [Arguments("C:x", false)]
    [Arguments("/c/x", false)]
    public void Drive_root_match_is_letter_exact(string path, bool matches)
    {
        var clock = new FakeTimeProvider(Now);
        var cache = new HostStatsCache(new HostStatsSettings(), clock);
        Record(cache, Desktop, clock.GetUtcNow(), (path, 10 * GiB, 100 * GiB));
        var pressure = new WorkspaceDiskPressure(cache, Options.Create(Settings()), clock);

        var readings = pressure.ReadVolumes(Desktop, retainStaleHold: false).ToArray();
        if (matches)
            readings.ShouldHaveSingleItem(path).Disk.Path.ShouldBe(@"C:\");
        else
            readings.ShouldBeEmpty(path);
    }

    // V-3. 96% used says nothing on a shared desktop volume; the absolute floors decide. Linux keeps the percent rule.
    [Test]
    [Timeout(10_000)]
    public void Drive_root_uses_absolute_floors_not_percent()
    {
        var clock = new FakeTimeProvider(Now);
        var cache = new HostStatsCache(new HostStatsSettings(), clock);
        var settings = Settings();
        settings.Runners["server2"] = "/work";
        var pressure = new WorkspaceDiskPressure(cache, Options.Create(settings), clock);

        Record(cache, Desktop, clock.GetUtcNow(), (RunnerCwd, 75 * GiB, 1862 * GiB));
        var healthy = pressure.Read(Desktop).ShouldNotBeNull("75-gib-reads");
        (healthy.Warn || healthy.Emergency || healthy.Hold).ShouldBeFalse("96-percent-75-gib-raises-nothing");

        clock.Advance(TimeSpan.FromSeconds(5));
        Record(cache, Desktop, clock.GetUtcNow(), (RunnerCwd, 50 * GiB, 1862 * GiB));
        var warn = pressure.Read(Desktop).ShouldNotBeNull("50-gib-reads");
        warn.Warn.ShouldBeTrue("50-gib-warns");
        warn.Emergency.ShouldBeFalse("50-gib-no-error");
        warn.Hold.ShouldBeFalse("50-gib-no-hold");

        Record(cache, "server2", clock.GetUtcNow(), ("/work", 75 * GiB, 1862 * GiB));
        pressure.Read("server2").ShouldNotBeNull().Warn.ShouldBeTrue("linux-96-percent-still-warns");
    }

    // V-4. A desktop Worktree task waits below the floor and dispatches on the first fresh sample above it.
    [Test]
    [Timeout(120_000)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    [Arguments(true, false)]
    public async Task Desktop_worktree_task_holds_below_floor_and_releases_on_recovery(bool bothPathsLow, bool reportsC)
    {
        await using var world = await OpenAsync();
        var (cache, pressure) = Pressure(world);
        var low = (RunnerCwd, 10 * GiB, 1862 * GiB);
        Record(cache, Desktop, world.Shop.Clock.GetUtcNow(), bothPathsLow ? [low, (RunnerLogs, 10 * GiB, 1862 * GiB)] : [low]);
        var task = await world.InsertAsync(
            AgentTaskRole.Custom, AgentTaskStatus.Queued, world.Shop.ProjectP, WorkspaceMode.Worktree, title: "desktop-worktree");

        await TickAsync(world, pressure);
        (await world.ReloadAsync(task.Id)).Status.ShouldBe(AgentTaskStatus.Queued, "held-below-floor");
        world.Launches.Items.Count.ShouldBe(0, "held-zero-launch");
        (await HeldAsync(world, task.Id)).ShouldHaveSingleItem("one-held-row")
            .Detail.ShouldContain(@"runner_disk_low: desktop C:\");

        world.Shop.Advance(TimeSpan.FromSeconds(5));
        // The missing paths would still be fresh in the per-path cache for another 15 minutes.
        Record(cache, Desktop, world.Shop.Clock.GetUtcNow(), (reportsC ? RunnerCwd : @"D:\data", 30 * GiB, 1862 * GiB));
        await TickAsync(world, pressure);
        (await world.ReloadAsync(task.Id)).Status.ShouldBe(AgentTaskStatus.Dispatched, "released-on-recovery");
        world.Launches.Items.Count.ShouldBe(1, "one-launch-after-recovery");
        pressure.IsUnreadable(Desktop).ShouldBe(!reportsC);
        (pressure.Read(Desktop, retainStaleHold: true)?.Disk.FreeBytes).ShouldBe(reportsC ? 30 * GiB : (long?)null);
    }

    // V-5 (guard). A Shared desktop task is not held, so housekeeping can still run to free space.
    [Test]
    [Timeout(120_000)]
    public async Task Desktop_shared_task_is_not_held()
    {
        await using var world = await OpenAsync();
        var (cache, pressure) = Pressure(world);
        Record(cache, Desktop, world.Shop.Clock.GetUtcNow(), (RunnerCwd, 10 * GiB, 1862 * GiB));
        var task = await world.InsertAsync(
            AgentTaskRole.Custom, AgentTaskStatus.Queued, world.Shop.ProjectP, WorkspaceMode.Shared, title: "desktop-shared");

        await TickAsync(world, pressure);
        (await world.ReloadAsync(task.Id)).Status.ShouldBe(AgentTaskStatus.Dispatched, "shared-not-held");
        (await HeldAsync(world, task.Id)).ShouldNotContain(row => row.Detail != null && row.Detail.Contains("runner_disk_low"));
    }

    // V-6 (guard). A server2-bound task ignores the desktop floor: with the desktop low it reaches the same
    // state as with the desktop healthy, and no held row names the desktop disk. Reach control: the same task
    // is held by a low server2 disk, the runner floor checked immediately before the desktop floor, so the
    // task does reach the desktop check (this harness keeps an unheld remote task Queued: it has no preparer).
    [Test]
    [Timeout(120_000)]
    public async Task Server2_task_ignores_the_desktop_floor()
    {
        var reach = await Server2OutcomeAsync(desktopFreeGiB: 500, server2FreeGiB: 10);
        var low = await Server2OutcomeAsync(desktopFreeGiB: 10, server2FreeGiB: 500);
        var healthy = await Server2OutcomeAsync(desktopFreeGiB: 500, server2FreeGiB: 500);
        var observed = $"reach={reach.Status} [{string.Join(" | ", reach.Held)}]; "
            + $"low={low.Status} [{string.Join(" | ", low.Held)}]; healthy={healthy.Status} [{string.Join(" | ", healthy.Held)}]";

        reach.Held.ShouldContain(detail => detail.Contains("runner_disk_low: server2"), observed);
        low.Held.ShouldNotContain(detail => detail.Contains("runner_disk_low: desktop"), observed);
        low.Status.ShouldBe(healthy.Status, observed);
        low.Held.Length.ShouldBe(healthy.Held.Length, observed);
    }

    private static async Task<(AgentTaskStatus Status, string[] Held)> Server2OutcomeAsync(
        long desktopFreeGiB, long server2FreeGiB)
    {
        await using var world = await OpenAsync();
        var (cache, pressure) = Pressure(world);
        var now = world.Shop.Clock.GetUtcNow();
        Record(cache, Desktop, now, (RunnerCwd, desktopFreeGiB * GiB, 1862 * GiB));
        Record(cache, "server2", now, ("/work", server2FreeGiB * GiB, 1000 * GiB));
        var task = await world.InsertAsync(
            AgentTaskRole.Code, AgentTaskStatus.Queued, world.Shop.ProjectP, WorkspaceMode.Worktree,
            runnerId: "server2", remoteWorktreePath: "/mirror/c2639-server2", title: "server2-worktree");

        await TickAsync(world, pressure);
        var held = (await HeldAsync(world, task.Id)).Select(row => row.Detail ?? "").ToArray();
        return ((await world.ReloadAsync(task.Id)).Status, held);
    }

    [Test]
    [Timeout(60_000)]
    public async Task Failed_first_poll_warns_once_until_the_desktop_drive_is_readable()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var (host, peer, time, cache, bus, _) = await HostStatsPollServiceTests.SetupAsync();
        await using var ownedHost = host;
        await using var ownedPeer = peer;
        var log = new RecordingLogger<HostStatsPollService>();
        var settings = Settings();
        var pressure = new WorkspaceDiskPressure(cache, Options.Create(settings), time);
        using var services = new ServiceCollection().AddSingleton<IAlertService>(new AlertIntake()).BuildServiceProvider();
        using var poll = new HostStatsPollService(host.Directory, cache, new HostStatsPollServiceTests.EmptyCounters(), bus,
            Options.Create(new HostStatsSettings()), time, log,
            diskPressure: pressure, scopes: services.GetRequiredService<IServiceScopeFactory>());

        (await ReadAttentionAsync(schema, cache, settings, time)).ShouldBeEmpty();
        host.Local.HostStatsFault = new HostStatsUnsupportedException();
        await poll.TickOnceAsync();
        cache.Project().Single(row => row.HostId == Desktop).State.ShouldBe("unsupported");
        cache.Latest(Desktop).ShouldBeNull();
        pressure.Read(Desktop, retainStaleHold: true).ShouldBeNull();
        var warning = (await ReadAttentionAsync(schema, cache, settings, time)).ShouldHaveSingleItem("first failed poll");
        warning.ConditionKey.ShouldBe("workspace-disk-unreadable:desktop");
        warning.Severity.ShouldBe(AlertSeverity.Warning);
        warning.Evidence.ShouldContain(@"path=C:\");
        log.Entries.Where(entry => entry.Level == LogLevel.Warning).ShouldHaveSingleItem()
            .Message.ShouldContain("Runner desktop reported no fresh sample");

        time.Advance(TimeSpan.FromSeconds(5));
        await poll.TickOnceAsync();
        (await ReadAttentionAsync(schema, cache, settings, time)).ShouldHaveSingleItem().ConditionKey.ShouldBe(warning.ConditionKey);
        log.Entries.Count(entry => entry.Level == LogLevel.Warning).ShouldBe(1);

        host.Local.HostStatsFault = null;
        time.Advance(TimeSpan.FromSeconds(5));
        host.Local.HostStats = DesktopSample(time, new RunnerHostDiskDto(RunnerCwd, 75 * GiB, 1862 * GiB));
        await poll.TickOnceAsync();
        pressure.Read(Desktop).ShouldNotBeNull().Disk.FreeBytes.ShouldBe(75 * GiB);
        (await ReadAttentionAsync(schema, cache, settings, time)).ShouldBeEmpty();
        time.Advance(TimeSpan.FromSeconds(5));
        await poll.TickOnceAsync();
        log.Entries.Count(entry => entry.Level == LogLevel.Information
            && entry.Message.Contains("Runner desktop drive root is readable again")).ShouldBe(1);
    }

    // V-7. Two C: paths under the floor publish one Critical alert for the one volume.
    [Test]
    [Timeout(60_000)]
    public async Task Desktop_alert_publishes_once_per_volume()
    {
        var (host, peer, time, cache, bus, _) = await HostStatsPollServiceTests.SetupAsync();
        await using (host)
        await using (peer)
        {
            var intake = new AlertIntake();
            using var services = new ServiceCollection().AddSingleton<IAlertService>(intake).BuildServiceProvider();
            var pressure = new WorkspaceDiskPressure(cache, Options.Create(Settings()), time);
            var poll = new HostStatsPollService(host.Directory, cache, new HostStatsPollServiceTests.EmptyCounters(), bus,
                Options.Create(new HostStatsSettings()), time, NullLogger<HostStatsPollService>.Instance,
                diskPressure: pressure, scopes: services.GetRequiredService<IServiceScopeFactory>());
            host.Local.HostStats = DesktopSample(time,
                new(RunnerCwd, 10 * GiB, 1862 * GiB), new(RunnerLogs, 10 * GiB, 1862 * GiB));

            await poll.TickOnceAsync();

            var critical = intake.Raised.Where(raise => raise.Severity == AlertSeverity.Critical)
                .ShouldHaveSingleItem("one-critical-per-volume");
            critical.DedupKey.ShouldBe(@"workspace-disk-low:desktop:C:\:Critical");

            // The remaining healthy path clears the alarm. A second drop must alert again.
            time.Advance(TimeSpan.FromSeconds(5));
            host.Local.HostStats = DesktopSample(time, new RunnerHostDiskDto(RunnerCwd, 75 * GiB, 1862 * GiB));
            await poll.TickOnceAsync();
            intake.Raised.Count.ShouldBe(1);
            time.Advance(TimeSpan.FromSeconds(5));
            host.Local.HostStats = DesktopSample(time, new RunnerHostDiskDto(RunnerCwd, 8 * GiB, 1862 * GiB));
            await poll.TickOnceAsync();
            intake.Raised.Count.ShouldBe(2, "re-arm after partial path recovery");
            intake.Raised.Last().DedupKey.ShouldBe(critical.DedupKey);
            intake.Raised.Last().Detail.ShouldContain("8 GiB free");
        }
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Desktop_critical_alert_reaches_the_recipient_after_routing_recovers(CancellationToken ct)
    {
        await using var broker = new RedpandaBuilder(SharedRedpandaBroker.Image).Build();
        using (TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "disk-alert-broker"))
        using (var start = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            start.CancelAfter(TimeSpan.FromSeconds(120));
            await broker.StartAsync(start.Token);
        }
        var attempts = new List<Guid>();
        try
        {
            await using var transport = await UnifiedOutboundTransport.CreateAsync(broker, configure: services => services
                .AddSingleton(Options.Create(new AlertsSettings()))
                .AddSingleton<AlertThrottle>()
                .AddScoped<IChannelAlertStore, ChannelAlertStore>()
                .AddScoped<ChannelAlertRouter>()
                .AddScoped<IAlertRouter>(sp => new FailFirstRoute(sp.GetRequiredService<ChannelAlertRouter>(), attempts))
                .AddScoped<AlertDigestFlusher>());
            await using var db = transport.Db();
            var channel = await db.ChatChannels.SingleAsync(row => row.Id == transport.ChannelId, ct);
            channel.AlertMinSeverity = AlertSeverity.Critical;
            await db.SaveChangesAsync(ct);

            var (host, peer, time, cache, bus, _) = await HostStatsPollServiceTests.SetupAsync();
            await using var ownedHost = host;
            await using var ownedPeer = peer;
            var pressure = new WorkspaceDiskPressure(cache, Options.Create(Settings()), time);
            using var poll = new HostStatsPollService(host.Directory, cache, new HostStatsPollServiceTests.EmptyCounters(), bus,
                Options.Create(new HostStatsSettings()), time, NullLogger<HostStatsPollService>.Instance,
                diskPressure: pressure, scopes: transport.H.Provider.GetRequiredService<IServiceScopeFactory>());
            host.Local.HostStats = DesktopSample(time,
                new(RunnerCwd, 12 * GiB, 1862 * GiB), new(RunnerLogs, 10 * GiB, 1862 * GiB));
            await poll.TickOnceAsync(ct);
            var saved = await db.Alerts.AsNoTracking().SingleAsync(ct);
            attempts.ShouldHaveSingleItem().ShouldBe(saved.Id);
            saved.Severity.ShouldBe(AlertSeverity.Critical);
            saved.DedupKey.ShouldBe(@"workspace-disk-low:desktop:C:\:Critical");
            saved.RoutedAt.ShouldBeNull();
            transport.Slack.SentMessages.ShouldBeEmpty();

            // The alert must survive recovery of the disk while routing is unavailable.
            time.Advance(TimeSpan.FromSeconds(5));
            host.Local.HostStats = DesktopSample(time, new RunnerHostDiskDto(RunnerCwd, 75 * GiB, 1862 * GiB));
            await poll.TickOnceAsync(ct);
            pressure.Read(Desktop, retainStaleHold: true).ShouldNotBeNull().Hold.ShouldBeFalse();
            attempts.ShouldBe(new[] { saved.Id, saved.Id });
            await using var delivery = transport.H.Provider.CreateAsyncScope();
            var flush = delivery.ServiceProvider.GetRequiredService<AlertDigestFlusher>();
            (await flush.FlushDueAsync(ct)).ShouldBe(1);
            using (TestTiming.BeginPhase(TestPhaseKind.NetworkLoopback, "disk-alert-recipient"))
                await UnifiedOutboundTransport.WaitForAsync(() => transport.Slack.SentMessages.Count > 0);
            var received = transport.Slack.SentMessages.ShouldHaveSingleItem();
            received.Channel.ShouldBe(transport.Conversation);
            received.Text.ShouldBe("Antiphon alerts:\n🔴 [workspace-disk] Runner desktop disk space is low — "
                + @"C:\ has 10 GiB free. New task dispatch is held for Worktree tasks on this runner.");
            var routed = await db.Alerts.AsNoTracking().SingleAsync(ct);
            routed.Id.ShouldBe(saved.Id);
            routed.RoutedAt.ShouldNotBeNull();
            (await flush.FlushDueAsync(ct)).ShouldBe(0);
        }
        finally
        {
            await UnifiedOutboundTransport.DrainDisposalsAsync();
        }
    }

    private sealed class FailFirstRoute(ChannelAlertRouter router, List<Guid> attempts) : IAlertRouter
    {
        public Task RouteAsync(Guid id, CancellationToken ct) => router.RouteAsync(id, ct);

        public Task<bool> TryRouteAsync(Guid id, CancellationToken ct)
        {
            attempts.Add(id);
            return attempts.Count == 1 ? Task.FromResult(false) : router.TryRouteAsync(id, ct);
        }
    }

    private static RunnerHostStatsDto DesktopSample(TimeProvider time, params RunnerHostDiskDto[] disks)
    {
        var sample = HostStatsCacheTests.Sample(at: time.GetUtcNow());
        return sample with { Current = sample.Current! with { Disks = disks } };
    }

    private static WorkspaceDiskAlarmSettings Settings() => new()
    {
        Enabled = true,
        UsedPercent = 85,
        SampleFreshMinutes = 15,
        MinFreeGiB = 40,
        WarnFreeGiB = 60,
        HoldFreeGiB = 20,
        IncludeRootAndTemp = true,
        Runners = new Dictionary<string, string>(StringComparer.Ordinal) { [Desktop] = @"C:\" },
    };

    private static void Record(HostStatsCache cache, string runnerId, DateTimeOffset at,
        params (string Path, long Free, long Total)[] disks) =>
        cache.Record(runnerId, new RunnerHostStatsDto(
            at, 5, 60, 4,
            new RunnerHostCurrentDto(null, null, null, null, null, null, null, null, null,
                disks.Select(disk => new RunnerHostDiskDto(disk.Path, disk.Free, disk.Total)).ToArray(),
                null, []),
            new Dictionary<string, RunnerHostWindowRollups>(), null));

    private static async Task<List<AttentionItemDto>> ReadAttentionAsync(IsolatedTestSchema schema,
        HostStatsCache cache, WorkspaceDiskAlarmSettings settings, TimeProvider clock)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var dto = await new AttentionService(new AttentionStore(db), new AttentionServiceTests.FakeRunnerClient(),
            Options.Create(new SupervisionSettings()), Options.Create(new DelegationSettings()),
            clock, NullLogger<AttentionService>.Instance,
            hostStats: cache, workspaceDiskAlarm: Options.Create(settings),
            configuration: new ConfigurationBuilder().Build()).GetAsync(CancellationToken.None, includeProgressProbe: false);
        return dto.Items.Where(item => item.Kind == AttentionKind.WorkspaceDiskLow).ToList();
    }

    private static (HostStatsCache Cache, WorkspaceDiskPressure Pressure) Pressure(ConcurrencyDispatchWorld world)
    {
        var settings = Settings();
        settings.Runners["server2"] = "/work";
        var cache = new HostStatsCache(new HostStatsSettings(), world.Shop.Clock);
        return (cache, new WorkspaceDiskPressure(cache, Options.Create(settings), world.Shop.Clock));
    }

    private static async Task<ConcurrencyDispatchWorld> OpenAsync()
    {
        var world = await ConcurrencyDispatchWorld.Open();
        await world.InitializeAsync();
        var project = await world.Shop.ReadProjectAsync(world.Shop.ProjectP);
        var global = await world.Shop.ReadGlobalAsync();
        await world.Shop.PutProjectAsync(world.Shop.ProjectP, project.Revision, global.Revision,
            """{"schemaVersion":1,"mode":"SeparateQueues","maxParallel":8}""", "cap");
        return world;
    }

    private static async Task TickAsync(ConcurrencyDispatchWorld world, WorkspaceDiskPressure pressure)
    {
        await using var db = world.Shop.Db();
        var result = await world.DispatcherWith(db, diskPressure: pressure).TickAsync(CancellationToken.None);
        if (result.Failures == 0)
            return;
        await using var read = world.Shop.Db();
        var reasons = await read.AgentTasks.AsNoTracking()
            .Where(t => t.Status == AgentTaskStatus.Failed)
            .Select(t => t.FailureReason)
            .ToListAsync();
        throw new InvalidOperationException($"tick failures={result.Failures}: {string.Join(" | ", reasons)}");
    }

    private static async Task<List<AgentTaskEvent>> HeldAsync(ConcurrencyDispatchWorld world, Guid taskId)
    {
        await using var db = world.Shop.Db();
        return await db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Held)
            .OrderBy(e => e.At)
            .ToListAsync();
    }

    private sealed class AlertIntake : IAlertService
    {
        public List<AlertRaise> Raised { get; } = [];

        public Task RaiseAsync(AlertRaise alert, CancellationToken ct) => throw new InvalidOperationException();

        public Task<bool> TryRaiseAsync(Guid id, AlertRaise alert, CancellationToken ct)
        {
            Raised.Add(alert);
            return Task.FromResult(true);
        }
    }
}
