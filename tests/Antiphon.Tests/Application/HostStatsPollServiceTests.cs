using System.Runtime.ExceptionServices;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Configuration;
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
        var (host, peer, time, cache, bus, _) = await SetupAsync();
        await using (host)
        await using (peer)
        {
            var alerts = new DiskAlertIntake();
            using var services = new ServiceCollection().AddSingleton<IAlertService>(alerts).BuildServiceProvider();
            var pressure = new WorkspaceDiskPressure(cache, Options.Create(new WorkspaceDiskAlarmSettings
            {
                Runners = new() { [host.AllowedRunnerId] = "/work" },
                WarnFreeGiB = 60,
            }), time);
            var poll = new HostStatsPollService(host.Directory, cache, new EmptyCounters(), bus,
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
            time.Advance(TimeSpan.FromSeconds(5));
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
        var (host, peer, time, cache, bus, _) = await SetupAsync();
        await using (host)
        await using (peer)
        {
            var intake = new DiskAlertIntake { AcceptWarning = false };
            using var services = new ServiceCollection().AddSingleton<IAlertService>(intake).BuildServiceProvider();
            var pressure = new WorkspaceDiskPressure(cache, Options.Create(new WorkspaceDiskAlarmSettings
            {
                Runners = new() { [host.AllowedRunnerId] = "/work" },
                WarnFreeGiB = 60,
                IncludeRootAndTemp = true,
            }), time);
            var poll = new HostStatsPollService(host.Directory, cache, new EmptyCounters(), bus,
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
            var tempCritical = intake.Attempts.Where(attempt => attempt.Raise.Severity == AlertSeverity.Critical).ShouldHaveSingleItem();
            tempCritical.Raise.Detail!.ShouldStartWith("/tmp has 10 GiB free");
            intake.Attempts.Count(attempt => attempt == warning).ShouldBe(2);

            workFree = 9;
            time.Advance(TimeSpan.FromSeconds(5));
            await poll.TickOnceAsync();
            var workCritical = intake.Attempts.Where(attempt => attempt.Raise.Severity == AlertSeverity.Critical
                && attempt != tempCritical).ShouldHaveSingleItem();
            workCritical.Raise.Detail!.ShouldStartWith("/work has 9 GiB free");
            workCritical.Id.ShouldNotBe(tempCritical.Id);
            intake.Attempts.Count(attempt => attempt == tempCritical).ShouldBe(1);
            intake.Attempts.Count(attempt => attempt == warning).ShouldBe(3);
        }
    }

    [Test]
    public async Task Disk_alerts_cross_15_and_8_percent_and_rearm_independently()
    {
        var (host, peer, time, cache, bus, _) = await SetupAsync();
        await using (host)
        await using (peer)
        {
            var intake = new DiskAlertIntake();
            using var services = new ServiceCollection().AddSingleton<IAlertService>(intake).BuildServiceProvider();
            var pressure = new WorkspaceDiskPressure(cache, Options.Create(new WorkspaceDiskAlarmSettings
            {
                Runners = new() { [host.AllowedRunnerId] = "/work" }, HoldFreeGiB = 0,
            }), time);
            var poll = new HostStatsPollService(host.Directory, cache, new EmptyCounters(), bus,
                Options.Create(new HostStatsSettings()), time, NullLogger<HostStatsPollService>.Instance,
                diskPressure: pressure, scopes: services.GetRequiredService<IServiceScopeFactory>());

            foreach (var freeGiB in new long[] { 160, 150, 140, 80, 70, 90, 80, 160, 150 })
            {
                time.Advance(TimeSpan.FromSeconds(5));
                var sample = HostStatsCacheTests.Sample(at: time.GetUtcNow());
                peer.Reply = frame => frame.Operation == PhoneHomeOperation.HostStats
                    ? Reply(frame, sample with
                    {
                        Current = sample.Current! with { Disks = [new("/work", freeGiB << 30, 1000L << 30)] },
                    })
                    : null;
                await poll.TickOnceAsync();
            }

            intake.Attempts.Select(attempt => attempt.Raise.Severity).ShouldBe(
                [AlertSeverity.Warning, AlertSeverity.Critical, AlertSeverity.Critical, AlertSeverity.Warning]);
            intake.Attempts.Select(attempt => attempt.Id).Distinct().Count().ShouldBe(4);
            pressure.Read(host.AllowedRunnerId)!.Hold.ShouldBeFalse();
        }
    }

    [Test]
    public async Task Admission_fails_open_on_unsupported_or_stale_disk_telemetry()
    {
        var logger = new PollLogger();
        var (host, peer, time, cache, bus, _) = await SetupAsync();
        await using (host)
        await using (peer)
        {
            var intake = new DiskAlertIntake();
            using var services = new ServiceCollection().AddSingleton<IAlertService>(intake).BuildServiceProvider();
            var pressure = new WorkspaceDiskPressure(cache, Options.Create(new WorkspaceDiskAlarmSettings
            {
                Runners = new() { [host.AllowedRunnerId] = "/work" },
                HoldFreeGiB = 30,
            }), time);
            var poll = new HostStatsPollService(host.Directory, cache, new EmptyCounters(), bus,
                Options.Create(new HostStatsSettings()), time, logger,
                diskPressure: pressure, scopes: services.GetRequiredService<IServiceScopeFactory>());

            await ObserveAsync(25);
            pressure.AdmissionRefusal(host.AllowedRunnerId).ShouldNotBeNull();
            await ObserveAsync(null);
            pressure.AdmissionRefusal(host.AllowedRunnerId).ShouldNotBeNull("a partial sample preserves the recent work volume reading");

            peer.Reply = frame => frame.Operation == PhoneHomeOperation.HostStats
                ? new PhoneHomeFrame(PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
                    ErrorCode: PhoneHomeProblemTypes.UnsupportedOperation, StatusCode: 400) : null;
            await poll.TickOnceAsync();
            pressure.AdmissionRefusal(host.AllowedRunnerId).ShouldBeNull("an unsupported probe must release the disk hold");
            await poll.TickOnceAsync();
            intake.Attempts.Where(attempt => attempt.Raise.Title.Contains("telemetry", StringComparison.Ordinal))
                .ShouldHaveSingleItem().Raise.Severity.ShouldBe(AlertSeverity.Warning);
            logger.Messages.Count(message => message.Contains("disk telemetry", StringComparison.Ordinal)).ShouldBe(1);

            await ObserveAsync(null);
            pressure.AdmissionRefusal(host.AllowedRunnerId).ShouldBeNull("a partial recovery cannot revive the invalidated low reading");
            await ObserveAsync(35);
            pressure.AdmissionRefusal(host.AllowedRunnerId).ShouldBeNull();

            await ObserveAsync(25);
            pressure.AdmissionRefusal(host.AllowedRunnerId).ShouldNotBeNull("fresh low telemetry rearms the floor");
            time.Advance(TimeSpan.FromSeconds(15));
            await ObserveAsync(null);
            pressure.AdmissionRefusal(host.AllowedRunnerId).ShouldBeNull("a fresh partial sample cannot renew the omitted volume");
            intake.Attempts.Count(attempt => attempt.Raise.Title.Contains("telemetry", StringComparison.Ordinal)).ShouldBe(2);
            async Task ObserveAsync(long? freeGiB)
            {
                time.Advance(TimeSpan.FromSeconds(5));
                var sample = HostStatsCacheTests.Sample(at: time.GetUtcNow());
                peer.Reply = frame => frame.Operation == PhoneHomeOperation.HostStats
                    ? Reply(frame, sample with
                    {
                        Current = sample.Current! with
                        {
                            Disks = freeGiB is long free ? [new("/work", free << 30, 200L << 30)] : [],
                        },
                    }) : null;
                await poll.TickOnceAsync();
            }
        }
    }

    [Test]
    public async Task A_first_desktop_probe_failure_raises_one_warning_from_an_empty_cache()
    {
        var (host, peer, time, cache, bus, _) = await SetupAsync();
        await using (host)
        await using (peer)
        {
            var intake = new DiskAlertIntake();
            using var services = new ServiceCollection().AddSingleton<IAlertService>(intake).BuildServiceProvider();
            var pressure = new WorkspaceDiskPressure(cache, Options.Create(new WorkspaceDiskAlarmSettings
                { HoldFreeGiB = 30 }), time);
            var poll = new HostStatsPollService(host.Directory, cache, new EmptyCounters(), bus,
                Options.Create(new HostStatsSettings()), time, NullLogger<HostStatsPollService>.Instance,
                diskPressure: pressure, scopes: services.GetRequiredService<IServiceScopeFactory>());
            host.Local.HostStatsFault = new HttpRequestException("first desktop probe failed");
            await poll.TickOnceAsync();
            time.Advance(TimeSpan.FromMinutes(1));
            await poll.TickOnceAsync();

            cache.Latest("desktop").ShouldBeNull();
            pressure.AdmissionRefusal("desktop").ShouldBeNull();
            var warning = intake.Attempts.Where(attempt =>
                attempt.Raise.DedupKey == "workspace-disk-telemetry:desktop").ShouldHaveSingleItem();
            warning.Raise.Severity.ShouldBe(AlertSeverity.Warning);
            warning.Raise.Detail!.ShouldContain("probe status");
        }
    }

    [Test]
    public async Task Pending_critical_crossings_replay_their_original_ids_after_restart_and_recovery()
    {
        var (host, peer, time, _, bus, _) = await SetupAsync();
        using var scratch = Antiphon.Tests.Scripts.Nightly.NightlyFixture.Create("disk-crossing-replay");
        await using (host)
        await using (peer)
        {
            var intake = new DiskAlertIntake { AcceptCritical = false };
            var runnerLogs = scratch.PathOf("runner-logs");
            var serverState = scratch.PathOf("server-state");
            // A file in place of the runner-log directory makes writes fail even when the test runs as root.
            File.WriteAllText(runnerLogs, "");
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WorkspaceDiskAlarm:AlertStateDirectory"] = serverState,
                [$"WorkspaceDiskAlarm:Runners:{host.AllowedRunnerId}"] = "/work",
            }).Build();
            using var services = new ServiceCollection()
                .AddSingleton<IAlertService>(intake)
                .AddSingleton(Options.Create(new AgentSessionSettings { SessionLogPath = runnerLogs }))
                .Configure<WorkspaceDiskAlarmSettings>(configuration.GetSection(WorkspaceDiskAlarmSettings.SectionName))
                .BuildServiceProvider();
            var settings = services.GetRequiredService<IOptions<WorkspaceDiskAlarmSettings>>();
            var poll = Restart();
            var freeGiB = 80L;
            peer.Reply = frame =>
            {
                if (frame.Operation != PhoneHomeOperation.HostStats)
                    return null;
                var sample = HostStatsCacheTests.Sample(at: time.GetUtcNow());
                return Reply(frame, sample with
                {
                    Current = sample.Current! with { Disks = [new("/work", freeGiB << 30, 1000L << 30)] },
                });
            };

            await poll.TickOnceAsync();
            await poll.TickOnceAsync();
            Critical().Select(attempt => attempt.Id).Distinct().ShouldHaveSingleItem();
            freeGiB = 90;
            await poll.TickOnceAsync();
            freeGiB = 79;
            await poll.TickOnceAsync();
            var original = Critical().Distinct().ToArray();
            original.Length.ShouldBe(2);
            original[0].Id.ShouldNotBe(original[1].Id);

            freeGiB = 500;
            intake.AcceptCritical = true;
            intake.Attempts.Clear();
            poll = Restart();
            await poll.TickOnceAsync();
            await poll.TickOnceAsync();
            await Restart().TickOnceAsync();

            Critical().ShouldBe(original, ignoreOrder: true);
            File.Exists(Path.Combine(serverState, "workspace-disk-alerts.json")).ShouldBeTrue();

            (Guid Id, AlertRaise Raise)[] Critical() =>
                intake.Attempts.Where(attempt => attempt.Raise.Severity == AlertSeverity.Critical).ToArray();

            HostStatsPollService Restart()
            {
                var cache = new HostStatsCache(new HostStatsSettings(), time);
                return ActivatorUtilities.CreateInstance<HostStatsPollService>(services,
                    host.Directory, cache, new EmptyCounters(), bus, Options.Create(new HostStatsSettings()),
                    time, NullLogger<HostStatsPollService>.Instance,
                    new WorkspaceDiskPressure(cache, settings, time), services.GetRequiredService<IServiceScopeFactory>());
            }
        }
    }

    [Test]
    public async Task A_failed_disk_alert_backlog_is_replayed_in_bounded_rotating_batches()
    {
        var (host, peer, time, cache, bus, _) = await SetupAsync();
        await using (host)
        await using (peer)
        {
            var intake = new DiskAlertIntake { AcceptCritical = false, AcceptWarning = false };
            using var services = new ServiceCollection().AddSingleton<IAlertService>(intake).BuildServiceProvider();
            var pressure = new WorkspaceDiskPressure(cache, Options.Create(new WorkspaceDiskAlarmSettings
                { Runners = new() { [host.AllowedRunnerId] = "/work" } }), time);
            var poll = new HostStatsPollService(host.Directory, cache, new EmptyCounters(), bus,
                Options.Create(new HostStatsSettings()), time, NullLogger<HostStatsPollService>.Instance,
                diskPressure: pressure, scopes: services.GetRequiredService<IServiceScopeFactory>());
            var freeGiB = 7L;
            peer.Reply = frame =>
            {
                if (frame.Operation != PhoneHomeOperation.HostStats)
                    return null;
                var sample = HostStatsCacheTests.Sample(at: time.GetUtcNow());
                return Reply(frame, sample with
                {
                    Current = sample.Current! with { Disks = [new("/work", freeGiB << 30, 100L << 30)] },
                });
            };
            for (var crossing = 0; crossing < 17; crossing++)
            {
                freeGiB = 7;
                await poll.TickOnceAsync();
                freeGiB = 70;
                await poll.TickOnceAsync();
            }

            intake.Attempts.Clear();
            await poll.TickOnceAsync();
            var first = intake.Attempts.Select(attempt => attempt.Id).ToArray();
            first.Length.ShouldBe(16, "a poll must budget at most 16 intake attempts");
            intake.Attempts.Clear();
            await poll.TickOnceAsync();
            intake.Attempts.Count.ShouldBe(16);
            intake.Attempts.Select(attempt => attempt.Id).Intersect(first).ShouldBeEmpty(
                "persistent failures must leave room for later pending crossings");
        }
    }

    [Test]
    public async Task A_pending_critical_crossing_does_not_hide_a_second_crossing()
    {
        var (host, peer, time, cache, bus, _) = await SetupAsync();
        await using (host)
        await using (peer)
        {
            var intake = new DiskAlertIntake { AcceptCritical = false };
            using var services = new ServiceCollection().AddSingleton<IAlertService>(intake).BuildServiceProvider();
            var pressure = new WorkspaceDiskPressure(cache, Options.Create(new WorkspaceDiskAlarmSettings
            {
                Runners = new() { [host.AllowedRunnerId] = "/work" }, HoldFreeGiB = 0,
            }), time);
            var poll = new HostStatsPollService(host.Directory, cache, new EmptyCounters(), bus,
                Options.Create(new HostStatsSettings()), time, NullLogger<HostStatsPollService>.Instance,
                diskPressure: pressure, scopes: services.GetRequiredService<IServiceScopeFactory>());

            await ObserveAsync(80);
            var first = Critical().ShouldHaveSingleItem();
            await ObserveAsync(90);
            Critical().ShouldBe([first, first]);
            await ObserveAsync(80);
            var second = Critical().Where(attempt => attempt.Id != first.Id).ShouldHaveSingleItem();
            second.Raise.Detail!.ShouldContain("(8%)");
            Critical().Count(attempt => attempt == first).ShouldBe(3);
            intake.AcceptCritical = true;
            await ObserveAsync(80);
            Critical().Count(attempt => attempt == first).ShouldBe(4);
            Critical().Count(attempt => attempt == second).ShouldBe(2);
            await ObserveAsync(80);
            Critical().Count.ShouldBe(6);

            List<(Guid Id, AlertRaise Raise)> Critical() =>
                intake.Attempts.Where(attempt => attempt.Raise.Severity == AlertSeverity.Critical).ToList();

            async Task ObserveAsync(long freeGiB)
            {
                time.Advance(TimeSpan.FromSeconds(5));
                var sample = HostStatsCacheTests.Sample(at: time.GetUtcNow());
                peer.Reply = frame => frame.Operation == PhoneHomeOperation.HostStats
                    ? Reply(frame, sample with
                    {
                        Current = sample.Current! with { Disks = [new("/work", freeGiB << 30, 1000L << 30)] },
                    }) : null;
                await poll.TickOnceAsync();
            }
        }
    }

    private sealed class DiskAlertIntake : IAlertService
    {
        public bool AcceptError { get; set; }
        public bool AcceptWarning { get; set; } = true;
        public bool AcceptCritical { get; set; } = true;
        public List<(Guid Id, AlertRaise Raise)> Attempts { get; } = [];

        public Task RaiseAsync(AlertRaise alert, CancellationToken ct) => throw new InvalidOperationException();

        public Task<bool> TryRaiseAsync(Guid id, AlertRaise alert, CancellationToken ct)
        {
            Attempts.Add((id, alert));
            return Task.FromResult(alert.Severity switch
            {
                AlertSeverity.Warning => AcceptWarning,
                AlertSeverity.Error => AcceptError,
                AlertSeverity.Critical => AcceptCritical,
                _ => true,
            });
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
