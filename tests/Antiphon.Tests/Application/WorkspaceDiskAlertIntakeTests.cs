using System.Collections.Concurrent;
using System.Data.Common;
using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Supervision;
using Antiphon.Server.Migrations;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class WorkspaceDiskAlertIntakeTests
{
    [Test]
    public async Task pending_crossing_keeps_its_id_after_restart()
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var (host, peer, time, _, bus, unusedPoller) = await HostStatsPollServiceTests.SetupAsync();
        using (unusedPoller)
        await using (host)
        await using (peer)
        {
            var router = new RecordingRouter();
            await using var services = new ServiceCollection()
                .AddDbContext<AppDbContext>(options => options.UseNpgsql(database.ConnectionString,
                    postgres => postgres.SetPostgresVersion(16, 0)))
                .AddScoped<IAlertStore, AlertStore>()
                .AddScoped<IUnitOfWork, EfUnitOfWork>()
                .AddScoped<IWorkspaceDiskAlertStore, WorkspaceDiskAlertStore>()
                .AddScoped<AlertService>()
                .AddSingleton(Options.Create(new AlertsSettings()))
                .AddSingleton<IAlertRouter>(router)
                .AddSingleton<IEventBus>(bus)
                .AddSingleton<TimeProvider>(time)
                .AddLogging()
                .BuildServiceProvider();
            var diskSettings = Options.Create(new WorkspaceDiskAlarmSettings
            {
                Runners = new() { [host.AllowedRunnerId] = "/work" },
            });

            var sample = HostStatsCacheTests.Sample(at: time.GetUtcNow());
            sample = sample with { Current = sample.Current! with { Disks = [new("/work", 140L << 30, 1000L << 30)] } };
            peer.Reply = frame => frame.Operation == PhoneHomeOperation.HostStats
                ? HostStatsPollServiceTests.Reply(frame, sample) : null;

            using (var poller = Restart())
                await poller.TickOnceAsync(ct);
            var original = router.Attempts.ShouldHaveSingleItem();

            router.Accept = _ => true;
            time.Advance(TimeSpan.FromMinutes(1));
            sample = sample with { At = time.GetUtcNow() };
            using (var poller = Restart())
                await poller.TickOnceAsync(ct);
            router.Attempts.Count.ShouldBe(2);
            router.Attempts.Last().ShouldBe(original, "restart must replay the original pending crossing ID");

            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var alert = await db.Alerts.SingleAsync(ct);
            alert.Id.ShouldBe(original);
            alert.CreatedAt.ShouldBe(time.GetUtcNow().AddMinutes(-1).UtcDateTime);
            var settled = await db.WorkspaceDiskAlertStates.SingleAsync(row => row.Severity == AlertSeverity.Warning, ct);
            settled.PendingAlertId.ShouldBeNull();
            settled.FirstLowAlertId.ShouldBe(original);
            settled.LastSampleAt.ShouldBe(sample.At!.Value.UtcDateTime);

            HostStatsPollService Restart()
            {
                var settings = Options.Create(new HostStatsSettings());
                var cache = new HostStatsCache(settings.Value, time);
                return new HostStatsPollService(host.Directory, cache, new HostStatsPollServiceTests.EmptyCounters(),
                    bus, settings, time, NullLogger<HostStatsPollService>.Instance,
                    diskPressure: new WorkspaceDiskPressure(cache, diskSettings, time),
                    scopes: services.GetRequiredService<IServiceScopeFactory>());
            }
        }
    }

    [Test]
    [Arguments("I-12")]
    [Arguments("I-13")]
    [Arguments("I-14")]
    public async Task crossing_identity_survives_outage_and_rollback(string scenario)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var world = new IntakeWorld(database.ConnectionString, deadline.Token);
        switch (scenario)
        {
            case "I-12": await KeepFirstLowAcrossRestartAsync(world, database.ConnectionString); break;
            case "I-13": await ExpireOldStampAndQuarantineMissingAlertAsync(world, database.ConnectionString); break;
            case "I-14": await BoundOutageWhilePeerAdvancesAsync(world); break;
            default: throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }
    }

    private static async Task KeepFirstLowAcrossRestartAsync(IntakeWorld world, string connectionString)
    {
        await world.StepAsync(300);
        await world.AddCriticalSinkAsync();
        world.Router.Accept = _ => true;
        using var poll = world.CreatePoll();
        world.Fault.LedgerUnavailable = true;
        world.Time.Advance(TimeSpan.FromSeconds(5));
        var firstLow = world.Time.GetUtcNow();
        world.Sample(80);
        await poll.TickOnceAsync(world.Ct);
        (await world.AlertsAsync()).ShouldBeEmpty("a failed ledger write must not insert via a second writer");
        world.Bus.PublishedEvents.ShouldNotContain(e => e.EventName == "AlertRaised");
        world.Router.Attempts.ShouldBeEmpty();
        (await world.FlushAsync()).ShouldBe(0);

        world.Fault.LedgerUnavailable = false;
        world.Time.Advance(TimeSpan.FromSeconds(5));
        world.Sample(78);
        await poll.TickOnceAsync(world.Ct);
        var original = (await world.AlertsAsync()).Single(alert => alert.Severity == AlertSeverity.Critical);
        original.CreatedAt.ShouldBe(firstLow.UtcDateTime);
        (await world.FlushAsync()).ShouldBe(1);
        world.Producer.Sent.ShouldHaveSingleItem().Text.ShouldContain(original.Detail!);
        (await world.AlertsAsync()).Single(alert => alert.Id == original.Id).RoutedAt.ShouldNotBeNull();

        await using var restarted = new IntakeWorld(connectionString, world.Ct);
        restarted.Time.Advance(TimeSpan.FromMinutes(1));
        await restarted.StepAsync(75);
        (await restarted.FlushAsync()).ShouldBe(0, "a later low sample cannot reopen a settled crossing");
        restarted.Producer.Sent.ShouldBeEmpty();
        restarted.Bus.PublishedEvents.ShouldNotContain(e => e.EventName == "AlertRaised");
        (await restarted.AlertsAsync()).Where(alert => alert.Severity == AlertSeverity.Critical)
            .Select(alert => alert.Id).ShouldBe(new[] { original.Id });
        var reconciled = await restarted.StateAsync(AlertSeverity.Critical);
        reconciled.FirstLowAlertId.ShouldBe(original.Id);
        reconciled.PendingAlertId.ShouldBeNull();

        // Recovery to 9% and a new 8% crossing while the ledger is offline must rearm Critical.
        using var second = restarted.CreatePoll();
        restarted.Fault.LedgerUnavailable = true;
        foreach (var free in new[] { 90, 80 })
        {
            restarted.Time.Advance(TimeSpan.FromSeconds(5));
            restarted.Sample(free);
            await second.TickOnceAsync(world.Ct);
        }
        (await restarted.AlertsAsync()).Count(alert => alert.Severity == AlertSeverity.Critical).ShouldBe(1);
        restarted.Fault.LedgerUnavailable = false;
        await second.TickOnceAsync(world.Ct);
        var next = await restarted.StateAsync(AlertSeverity.Critical);
        next.FirstLowAlertId.ShouldNotBe(original.Id);
        next.PendingAlertId.ShouldNotBeNull().ShouldBe(next.FirstLowAlertId!.Value);
        (await restarted.FlushAsync()).ShouldBe(1);
        restarted.Producer.Sent.ShouldHaveSingleItem().Text.ShouldContain("80 GiB");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task I13_legacy_settlement_cannot_swallow_a_new_critical_crossing(bool pruned)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        await using var world = new IntakeWorld(database.ConnectionString, ct);
        await world.StepAsync(80);
        var first = (await world.AlertsAsync()).Single(alert => alert.Severity == AlertSeverity.Critical);
        await world.StepAsync(300);
        var recovered = await world.StateAsync(AlertSeverity.Critical);
        recovered.Thresholds.ShouldBe(0);
        recovered.PendingAlertId.ShouldBe(first.Id);

        await world.AddCriticalSinkAsync();
        (await world.FlushLegacyAsync()).ShouldBe(1);
        world.Producer.Sent.ShouldHaveSingleItem().Text.ShouldContain(first.Detail!);
        var stamp = (await world.AlertsAsync()).Single(alert => alert.Id == first.Id).RoutedAt.ShouldNotBeNull();
        (await world.StateAsync(AlertSeverity.Critical)).PendingAlertId.ShouldBe(first.Id);

        await using var restarted = new IntakeWorld(database.ConnectionString, ct);
        restarted.Time.SetUtcNow(world.Time.GetUtcNow().AddDays(pruned ? 31 : 0));
        if (pruned)
        {
            await using var db = restarted.OpenDb();
            var cutoff = restarted.Time.GetUtcNow().UtcDateTime.AddDays(-30);
            (await db.Alerts.Where(alert => alert.CreatedAt < cutoff).ExecuteDeleteAsync(ct)).ShouldBe(2);
        }

        await restarted.StepAsync(75);
        var pending = await restarted.StateAsync(AlertSeverity.Critical);
        var second = pending.PendingAlertId.ShouldNotBeNull("the fresh crossing needs its own pending alert");
        second.ShouldNotBe(first.Id);
        pending.FirstLowAlertId.ShouldBe(second);
        pending.CoalescedCount.ShouldBe(0);
        (await restarted.FlushAsync()).ShouldBe(1);
        await restarted.StepAsync(74);
        restarted.Time.Advance(TimeSpan.FromMinutes(6));
        (await restarted.FlushAsync()).ShouldBe(0);
        restarted.Producer.Sent.ShouldHaveSingleItem().Text.ShouldContain("75 GiB");
        var critical = (await restarted.AlertsAsync()).Where(alert => alert.Severity == AlertSeverity.Critical).ToArray();
        critical.Single(alert => alert.Id == second).RoutedAt.ShouldNotBeNull();
        critical.Length.ShouldBe(pruned ? 1 : 2);
        if (!pruned)
            critical.Single(alert => alert.Id == first.Id).RoutedAt.ShouldBe(stamp);
        (await restarted.StateAsync(AlertSeverity.Critical)).PendingAlertId.ShouldBeNull();
    }

    private static async Task ExpireOldStampAndQuarantineMissingAlertAsync(IntakeWorld world, string connectionString)
    {
        await world.StepAsync(80);
        var original = (await world.AlertsAsync()).Single(alert => alert.Severity == AlertSeverity.Critical);
        await world.AddCriticalSinkAsync();
        (await world.FlushLegacyAsync()).ShouldBe(1);
        world.Producer.Sent.ShouldHaveSingleItem().Text.ShouldContain(original.Detail!);
        (await world.AlertsAsync()).Single(alert => alert.Id == original.Id).RoutedAt.ShouldNotBeNull();
        (await world.StateAsync(AlertSeverity.Critical)).PendingAlertId.ShouldBe(original.Id);

        await using var restarted = new IntakeWorld(connectionString, world.Ct);
        restarted.Time.Advance(TimeSpan.FromDays(31));
        var now = restarted.Time.GetUtcNow().UtcDateTime;
        var missingId = Guid.NewGuid();
        await using (var db = restarted.OpenDb())
        {
            var cutoff = now.AddDays(-30);
            // Older servers prune Alerts by age without consulting the ledger.
            (await db.Alerts.Where(alert => alert.CreatedAt < cutoff).ExecuteDeleteAsync(world.Ct)).ShouldBe(2);
            db.WorkspaceDiskAlertStates.Add(new WorkspaceDiskAlertState
            {
                RunnerId = world.RunnerId, VolumePath = "/missing", Severity = AlertSeverity.Critical,
                PendingAlertId = missingId, PendingCreatedAt = now, PendingTitle = "Missing alert",
                PendingDedupKey = "workspace-disk-low:missing", NextAttemptAt = now,
            });
            await db.SaveChangesAsync(world.Ct);
        }

        restarted.Sample(300);
        await restarted.TickAsync();
        (await restarted.FlushAsync()).ShouldBe(0, "an absent Alerts row must never be recreated and published");
        restarted.Producer.Sent.ShouldBeEmpty();
        (await restarted.AlertsAsync()).ShouldBeEmpty();
        (await restarted.StateAsync(AlertSeverity.Critical)).PendingAlertId.ShouldBeNull();
        var quarantined = await restarted.StateAsync(AlertSeverity.Critical, "/missing");
        quarantined.PendingAlertId.ShouldBe(missingId);
        quarantined.NextAttemptAt.ShouldBeNull();
        restarted.StoreLogger.Entries.ShouldContain(entry => entry.Message.Contains(original.Id.ToString())
            && entry.Message.Contains("expired"));
        restarted.StoreLogger.Entries.ShouldContain(entry => entry.Message.Contains(missingId.ToString())
            && entry.Message.Contains("quarantined"));
    }

    private static async Task BoundOutageWhilePeerAdvancesAsync(IntakeWorld world)
    {
        const int cap = 16;
        using var blocked = world.CreatePoll();
        using var peer = world.CreatePoll();
        var crossings = new List<DateTime>();
        var peak = 0;
        for (var i = 0; i <= cap; i++)
        {
            world.Fault.LedgerUnavailable = false;
            world.Time.Advance(TimeSpan.FromSeconds(5));
            world.Sample(300);
            await peer.TickOnceAsync(world.Ct);

            world.Fault.LedgerUnavailable = true;
            await blocked.TickOnceAsync(world.Ct);
            world.Time.Advance(TimeSpan.FromSeconds(5));
            crossings.Add(world.Time.GetUtcNow().UtcDateTime);
            world.Sample(80);
            await blocked.TickOnceAsync(world.Ct);
            peak = Math.Max(peak, blocked.BufferedDiskObservationCount(new(world.RunnerId, "/work")));
        }
        peak.ShouldBeLessThanOrEqualTo(cap, "peer progress must not grow the blocked poller's observation buffer");
        world.Logger.Entries.ShouldContain(entry => entry.Message.Contains("disk alert buffer full"));

        (await world.AlertsAsync()).ShouldBeEmpty("buffer overflow must not create orphan alerts");

        world.Time.Advance(TimeSpan.FromSeconds(5));
        world.Sample(79);
        await blocked.TickOnceAsync(world.Ct);
        world.Fault.LedgerUnavailable = false;
        await blocked.TickOnceAsync(world.Ct);
        var pending = await world.StateAsync(AlertSeverity.Critical);
        var original = (await world.AlertsAsync()).Single(alert => alert.Severity == AlertSeverity.Critical);
        original.CreatedAt.ShouldBe(crossings[^1]);
        pending.PendingAlertId.ShouldBe(original.Id);

        // The peer overtakes the first recovery. The later equal recovery is still
        // needed to distinguish a subsequent low sample from the pending crossing.
        world.Fault.LedgerUnavailable = true;
        await ObserveAsync(blocked, 300);
        world.Fault.LedgerUnavailable = false;
        await ObserveAsync(peer, 77);
        world.Fault.LedgerUnavailable = true;
        await ObserveAsync(blocked, 300);
        await ObserveAsync(blocked, 74);
        world.Fault.LedgerUnavailable = false;
        await blocked.TickOnceAsync(world.Ct);
        var recrossed = await world.StateAsync(AlertSeverity.Critical);
        recrossed.PendingAlertId.ShouldBe(pending.PendingAlertId);
        recrossed.CoalescedCount.ShouldBe(pending.CoalescedCount + 1);

        async Task ObserveAsync(HostStatsPollService poller, long freeGiB)
        {
            world.Time.Advance(TimeSpan.FromSeconds(5));
            world.Sample(freeGiB);
            await poller.TickOnceAsync(world.Ct);
        }
    }

    [Test]
    [Arguments("failed-capture-then-healthy-sample")]
    [Arguments("malformed-oldest-row")]
    [Arguments("stamp-rollback-prune-restart")]
    public async Task disk_alert_transition_preserves_crossing_custody(string transition)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var world = new IntakeWorld(database.ConnectionString, deadline.Token);
        switch (transition)
        {
            case "failed-capture-then-healthy-sample":
                await ReplayFailedCaptureAfterRecoveryAsync(world);
                break;
            case "malformed-oldest-row":
                await IsolateMalformedPendingRowAsync(world);
                break;
            case "stamp-rollback-prune-restart":
                await KeepRoutedOutcomeAfterRollbackAsync(world, database.ConnectionString);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(transition), transition, null);
        }
    }

    private static async Task ReplayFailedCaptureAfterRecoveryAsync(IntakeWorld world)
    {
        world.Router.Accept = _ => true;
        var originalTime = world.Time.GetUtcNow().UtcDateTime;
        using var poll = world.CreatePoll();
        world.ConnectionFault.Unavailable = true;
        world.Sample(140);
        await poll.TickOnceAsync(world.Ct);
        (await world.AlertsAsync()).ShouldBeEmpty();

        world.Time.Advance(TimeSpan.FromSeconds(5));
        world.Sample(135);
        await poll.TickOnceAsync(world.Ct);
        (await world.AlertsAsync()).ShouldBeEmpty();

        world.Time.Advance(TimeSpan.FromSeconds(5));
        world.Sample(300);
        world.ConnectionFault.Unavailable = false;
        world.Fault.LedgerUnavailable = true;
        await poll.TickOnceAsync(world.Ct);
        (await world.AlertsAsync()).ShouldBeEmpty();
        world.Router.Attempts.ShouldBeEmpty();
        world.Fault.LedgerUnavailable = false;
        await poll.TickOnceAsync(world.Ct);
        var original = (await world.AlertsAsync()).ShouldHaveSingleItem(
            "ledger recovery must preserve the crossing even when the next sample is healthy");
        original.CreatedAt.ShouldBe(originalTime);
        original.Detail.ShouldBe("/work has 140 GiB free. New task dispatch is open on this runner.");

        await poll.TickOnceAsync(world.Ct);
        (await world.AlertsAsync()).ShouldHaveSingleItem().Id.ShouldBe(original.Id);
        world.Router.Attempts.ShouldHaveSingleItem().ShouldBe(original.Id);
        world.Bus.PublishedEvents.Count(e => e.EventName == "AlertRaised").ShouldBe(1);
        var settled = await world.StateAsync(AlertSeverity.Warning);
        settled.Thresholds.ShouldBe(0);
        settled.PendingAlertId.ShouldBeNull();
    }

    private static async Task IsolateMalformedPendingRowAsync(IntakeWorld world)
    {
        await world.StepAsync(140);
        var malformed = (await world.AlertsAsync()).ShouldHaveSingleItem();
        await using (var db = world.OpenDb())
        {
            await db.WorkspaceDiskAlertStates.Where(state => state.PendingAlertId == malformed.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(state => state.PendingCreatedAt, (DateTime?)null), world.Ct);
            await db.Alerts.Where(alert => alert.Id == malformed.Id).ExecuteDeleteAsync(world.Ct);
        }
        world.Router.Attempts.Clear();
        world.Router.Accept = _ => true;
        world.Settings.Runners[world.RunnerId] = "/other";
        world.Time.Advance(TimeSpan.FromMinutes(1));
        world.Sample(130, path: "/other");
        await world.TickAsync();

        var valid = (await world.AlertsAsync()).ShouldHaveSingleItem();
        valid.Id.ShouldNotBe(malformed.Id);
        world.Router.Attempts.ShouldHaveSingleItem("the later due row must route in the same tick").ShouldBe(valid.Id);
        (await world.StateAsync(AlertSeverity.Warning, "/other")).PendingAlertId.ShouldBeNull();
        var quarantined = await world.StateAsync(AlertSeverity.Warning);
        quarantined.PendingAlertId.ShouldBe(malformed.Id);
        quarantined.NextAttemptAt.ShouldBeNull();
    }

    private static async Task KeepRoutedOutcomeAfterRollbackAsync(IntakeWorld world, string connectionString)
    {
        world.Router.Accept = _ => true;
        await world.StepAsync(80);
        var original = (await world.AlertsAsync()).Single(alert => alert.Severity == AlertSeverity.Critical);
        (await world.StateAsync(AlertSeverity.Critical)).PendingAlertId.ShouldBe(original.Id);
        await world.AddCriticalSinkAsync();
        (await world.FlushAsync()).ShouldBe(1);
        world.Producer.Sent.ShouldHaveSingleItem().Text.ShouldContain(original.Detail!);
        (await world.AlertsAsync()).Single(alert => alert.Id == original.Id).RoutedAt.ShouldNotBeNull();
        (await world.StateAsync(AlertSeverity.Critical)).PendingAlertId.ShouldBeNull();

        await using var restarted = new IntakeWorld(connectionString, world.Ct);
        restarted.Time.Advance(TimeSpan.FromDays(31));
        var cutoff = restarted.Time.GetUtcNow().UtcDateTime.AddDays(-30);
        await using (var db = restarted.OpenDb())
        {
            // The older server prunes by age alone.
            (await db.Alerts.Where(alert => alert.CreatedAt < cutoff).ExecuteDeleteAsync(world.Ct)).ShouldBe(2);
        }
        restarted.Sample(300);
        await restarted.TickAsync();
        (await restarted.FlushAsync()).ShouldBe(0, "an acknowledged Critical UUID must never publish again after rollback pruning");
        restarted.Producer.Sent.ShouldBeEmpty();
        (await restarted.AlertsAsync()).ShouldNotContain(alert => alert.Id == original.Id);
        (await restarted.StateAsync(AlertSeverity.Critical)).PendingAlertId.ShouldBeNull();
    }

    [Test]
    [Arguments("I-2")]
    [Arguments("I-3")]
    [Arguments("I-4")]
    [Arguments("I-5")]
    [Arguments("I-6")]
    [Arguments("I-7")]
    [Arguments("I-8")]
    public async Task ledger_preserves_thresholds_and_replay(string scenario)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var world = new IntakeWorld(database.ConnectionString, deadline.Token);
        switch (scenario)
        {
            case "I-2": await ObserveBesideLegacyFileAsync(world); break;
            case "I-3": await CaptureWithLostAcknowledgmentAsync(world); break;
            case "I-4": await CoalesceWhileRoutingUnavailableAsync(world); break;
            case "I-5": await RotateDueBatchAsync(world); break;
            case "I-6": await IgnoreStaleAndInvalidObservationsAsync(world); break;
            case "I-7": await CrossIndependentThresholdsAsync(world); break;
            case "I-8": await RecoverCriticalAfterOutagesAsync(world); break;
            default: throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }
    }

    private static async Task ObserveBesideLegacyFileAsync(IntakeWorld world)
    {
        using var scratch = NightlyFixture.Create("disk-alert-legacy");
        var legacy = scratch.PathOf("workspace-disk-alerts.json");
        const string corrupt = "{ legacy snapshot interrupted";
        await File.WriteAllTextAsync(legacy, corrupt, world.Ct);
        world.SessionSettings.SessionLogPath = scratch.Root;
        world.Settings.Runners[world.RunnerId] = "/other";
        world.Router.Accept = _ => true;
        world.Sample(140, path: "/other");
        await world.TickAsync();

        var alert = (await world.AlertsAsync()).ShouldHaveSingleItem();
        alert.Detail.ShouldStartWith("/other has 140 GiB free");
        (await world.StateAsync(AlertSeverity.Warning, "/other")).PendingAlertId.ShouldBeNull();
        (await File.ReadAllTextAsync(legacy, world.Ct)).ShouldBe(corrupt);
    }

    private static async Task CaptureWithLostAcknowledgmentAsync(IntakeWorld world)
    {
        world.Fault.LoseNextCommit = true;
        world.Sample(140);
        using var firstPoll = world.CreatePoll();
        var first = firstPoll.TickOnceAsync(world.Ct);
        try
        {
            await world.Fault.Committed.Task.WaitAsync(TimeSpan.FromSeconds(5), world.Ct);
            await world.TickAsync();
            var winner = (await world.AlertsAsync()).ShouldHaveSingleItem();
            var state = await world.StateAsync(AlertSeverity.Warning);
            state.PendingAlertId.ShouldBe(winner.Id);
            state.Version.ShouldBe(1);
            world.Router.Attempts.ShouldHaveSingleItem().ShouldBe(winner.Id);
        }
        finally
        {
            world.Fault.ReturnCommit.TrySetResult();
            await first;
        }
        world.Time.Advance(TimeSpan.FromSeconds(1));
        world.Sample(300);
        await firstPoll.TickOnceAsync(world.Ct);
        (await world.AlertsAsync()).ShouldHaveSingleItem().Id.ShouldBe(world.Router.Attempts.ShouldHaveSingleItem());
        (await world.StateAsync(AlertSeverity.Warning)).Thresholds.ShouldBe(0);
        world.Bus.PublishedEvents.ShouldNotContain(e => e.EventName == "AlertRaised");
    }

    private static async Task CoalesceWhileRoutingUnavailableAsync(IntakeWorld world)
    {
        await world.StepAsync(140);
        var first = (await world.AlertsAsync()).ShouldHaveSingleItem();
        for (var i = 0; i < 3; i++)
        {
            await world.StepAsync(300);
            await world.StepAsync(130);
        }
        var pending = await world.StateAsync(AlertSeverity.Warning);
        pending.PendingAlertId.ShouldBe(first.Id);
        pending.CoalescedCount.ShouldBe(3);
        pending.PendingDetail.ShouldBe(first.Detail);
        pending.PendingCreatedAt.ShouldBe(first.CreatedAt);
        (await world.AlertsAsync()).ShouldHaveSingleItem().Detail.ShouldStartWith("/work has 140 GiB free");

        world.Router.Accept = _ => true;
        world.Time.Advance(TimeSpan.FromMinutes(5));
        await world.TickAsync();
        (await world.StateAsync(AlertSeverity.Warning)).PendingAlertId.ShouldBeNull();
        await world.StepAsync(300);
        await world.StepAsync(125);
        var next = (await world.AlertsAsync()).Single(alert => alert.Id != first.Id);
        next.Detail.ShouldStartWith("/work has 125 GiB free");
    }

    private static async Task RotateDueBatchAsync(IntakeWorld world)
    {
        var now = world.Time.GetUtcNow().UtcDateTime;
        var ids = new List<Guid>();
        for (var i = 0; i < 17; i++)
        {
            await using var scope = world.Services.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IWorkspaceDiskAlertStore>();
            var path = $"/retired-{i}";
            var payload = AlertService.CreateAlert(new AlertRaise(AlertSeverity.Warning, "workspace-disk", path),
                Guid.NewGuid(), now.AddSeconds(i));
            var result = await store.CaptureAsync(new(new(world.RunnerId, path), payload.CreatedAt, [new(payload, 1)]),
                i == 0 ? now.AddSeconds(-1) : now, world.Ct);
            ids.Add(result.ShouldHaveSingleItem().Id);
        }
        world.Router.Accept = id => id != ids[0];
        world.Sample(300);
        await world.TickAsync();
        world.Router.Attempts.Count.ShouldBe(16);
        world.Router.Attempts.First().ShouldBe(ids[0]);
        var failed = await world.StateAsync(AlertSeverity.Warning, "/retired-0");
        failed.Attempts.ShouldBe(1);
        failed.NextAttemptAt.ShouldBe(now.AddSeconds(5));
        failed.PendingAlertId.ShouldBe(ids[0]);

        await world.TickAsync();
        world.Router.Attempts.Count.ShouldBe(17);
        world.Router.Attempts.ShouldBe(ids, ignoreOrder: true);
        await using var db = world.OpenDb();
        (await db.WorkspaceDiskAlertStates.Where(state => state.VolumePath.StartsWith("/retired-"))
            .Select(state => state.PendingAlertId).ToListAsync(world.Ct)).ShouldBe(new Guid?[] { ids[0] });
    }

    private static async Task IgnoreStaleAndInvalidObservationsAsync(IntakeWorld world)
    {
        world.Router.Accept = _ => true;
        var captured = world.Time.GetUtcNow().AddTicks(7);
        world.Sample(140, at: captured);
        await world.TickAsync();
        var first = await world.StateAsync(AlertSeverity.Warning);

        world.Sample(300, at: captured.AddSeconds(-1));
        await world.TickAsync();
        world.Sample(300, at: captured);
        await world.TickAsync();
        world.Sample(null);
        await world.TickAsync();
        world.Sample(1001);
        await world.TickAsync();
        var current = await world.StateAsync(AlertSeverity.Warning);
        current.Version.ShouldBe(first.Version);
        current.Thresholds.ShouldBe(first.Thresholds);
        current.LastSampleAt.ShouldBe(first.LastSampleAt);
        (await world.AlertsAsync()).ShouldHaveSingleItem();

        await world.StepAsync(300);
        (await world.StateAsync(AlertSeverity.Warning)).Thresholds.ShouldBe(0);
        await world.StepAsync(140);
        (await world.AlertsAsync()).Count.ShouldBe(2);
    }

    private static async Task CrossIndependentThresholdsAsync(IntakeWorld world)
    {
        world.Settings.WarnFreeGiB = 151;
        await world.StepAsync(151);
        (await world.AlertsAsync()).ShouldBeEmpty();
        await world.StepAsync(150);
        var warning = (await world.AlertsAsync()).ShouldHaveSingleItem();
        warning.Severity.ShouldBe(AlertSeverity.Warning);
        (await world.StateAsync(AlertSeverity.Warning)).PendingAlertId.ShouldBe(warning.Id);

        await world.StepAsync(80);
        var alerts = await world.AlertsAsync();
        alerts.Count.ShouldBe(2, "the two Warning causes share a cell and Critical crosses independently");
        var critical = alerts.Single(alert => alert.Severity == AlertSeverity.Critical);
        critical.Id.ShouldNotBe(warning.Id);
        critical.Detail.ShouldBe("/work has 80 GiB free. New task dispatch is open on this runner.");

        await world.StepAsync(20);
        (await world.StateAsync(AlertSeverity.Critical)).CoalescedCount.ShouldBe(0);
        await world.StepAsync(19);
        (await world.AlertsAsync()).Single(alert => alert.Id == critical.Id).Detail.ShouldBe(critical.Detail);
        (await world.StateAsync(AlertSeverity.Critical)).CoalescedCount.ShouldBe(1);
        world.RoutingSettings.RoutingEnabled = false;
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.StepAsync(300);
        var settled = await world.StateAsync(AlertSeverity.Critical);
        settled.Thresholds.ShouldBe(0);
        settled.PendingAlertId.ShouldBeNull();
    }

    private static async Task RecoverCriticalAfterOutagesAsync(IntakeWorld world)
    {
        world.Router.Accept = _ => true;
        world.ConnectionFault.Unavailable = true;
        world.Sample(80);
        await world.TickAsync();
        (await world.AlertsAsync()).ShouldBeEmpty();
        world.Bus.PublishedEvents.ShouldContain(e => e.EventName == "HostStatsUpdated");
        world.Logger.Entries.ShouldContain(entry => entry.Message.Contains("Workspace disk alert capture failed"));

        world.ConnectionFault.Unavailable = false;
        await world.TickAsync();
        var first = (await world.AlertsAsync()).Single(alert => alert.Severity == AlertSeverity.Critical);
        world.Time.Advance(TimeSpan.FromSeconds(5));
        var abandoned = (await world.ClaimAsync()).ShouldHaveSingleItem();
        abandoned.AlertId.ShouldBe(first.Id);

        world.Time.Advance(TimeSpan.FromDays(31));
        var cutoff = world.Time.GetUtcNow().UtcDateTime.AddDays(-30);
        await using (var db = world.OpenDb())
        {
            var down = new AddWorkspaceDiskAlertStates().DownOperations;
            down.Count.ShouldBe(2);
            var guard = down[0].ShouldBeOfType<SqlOperation>();
            down[1].ShouldBeOfType<DropTableOperation>().Name.ShouldBe("WorkspaceDiskAlertStates");
            await using (var transaction = await db.Database.BeginTransactionAsync(world.Ct))
            {
                var refused = await Should.ThrowAsync<PostgresException>(
                    () => db.Database.ExecuteSqlRawAsync(guard.Sql, world.Ct));
                refused.SqlState.ShouldBe("55000");
                await transaction.RollbackAsync(world.Ct);
            }
            (await db.WorkspaceDiskAlertStates.SingleAsync(state => state.PendingAlertId == first.Id, world.Ct))
                .PendingAlertId.ShouldBe(first.Id);
            (await AlertDigestFlushHostedService.PruneExpiredAsync(db, cutoff, world.Ct)).ShouldBe(1);
            (await db.Alerts.SingleAsync(world.Ct)).Id.ShouldBe(first.Id);
        }

        var competing = await Task.WhenAll(world.ClaimAsync(), world.ClaimAsync());
        var winner = competing.SelectMany(batch => batch).ShouldHaveSingleItem();
        winner.AlertId.ShouldBe(first.Id);
        winner.ClaimId.ShouldNotBe(abandoned.ClaimId);
        var retained = (await world.AlertsAsync()).ShouldHaveSingleItem();
        retained.Id.ShouldBe(first.Id);
        retained.CreatedAt.ShouldBe(first.CreatedAt);
        retained.Detail.ShouldBe(first.Detail);
        (await world.SettleAsync(abandoned)).ShouldBe(0, "an expired owner cannot settle the replacement claim");

        await world.StepAsync(300);
        await world.StepAsync(75);
        var recrossed = await world.StateAsync(AlertSeverity.Critical);
        recrossed.PendingAlertId.ShouldBe(first.Id);
        recrossed.CoalescedCount.ShouldBe(1);
        (await world.FlushAsync()).ShouldBe(0, "no eligible sink leaves Critical pending");
        (await world.AlertsAsync()).Single(alert => alert.Id == first.Id).RoutedAt.ShouldBeNull();

        await world.AddCriticalSinkAsync();
        world.Producer.Fail = true;
        (await world.FlushAsync()).ShouldBe(0);
        (await world.AlertsAsync()).Single(alert => alert.Id == first.Id).RoutedAt.ShouldBeNull();

        world.Producer.Fail = false;
        (await world.FlushAsync()).ShouldBe(1);
        world.Producer.Sent.ShouldHaveSingleItem().Text.ShouldContain(first.Detail!);
        (await world.AlertsAsync()).Single(alert => alert.Id == first.Id).RoutedAt.ShouldNotBeNull();

        world.Time.Advance(TimeSpan.FromSeconds(30));
        await Task.WhenAll(world.TickAsync(), world.TickAsync());
        var settled = await world.StateAsync(AlertSeverity.Critical);
        settled.PendingAlertId.ShouldBeNull();
        settled.Version.ShouldBe(recrossed.Version);
        settled.Thresholds.ShouldBe(recrossed.Thresholds);
    }

    private sealed class IntakeWorld : IAsyncDisposable
    {
        private readonly PollRunner _runner = new();
        private readonly DbContextOptions<AppDbContext> _dbOptions;
        public CancellationToken Ct { get; }
        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero));
        public ServiceProvider Services { get; }
        public WorkspaceDiskAlarmSettings Settings { get; }
        public AgentSessionSettings SessionSettings { get; } = new();
        public AlertsSettings RoutingSettings { get; } = new();
        public MockEventBus Bus { get; } = new();
        public RecordingLogger<HostStatsPollService> Logger { get; } = new();
        public RecordingLogger<WorkspaceDiskAlertStore> StoreLogger { get; } = new();
        public RecordingRouter Router { get; } = new();
        public BrokerProducer Producer { get; } = new();
        public TransactionFault Fault { get; } = new();
        public ConnectionFault ConnectionFault { get; } = new();
        public string RunnerId => PollRunner.Id;

        public IntakeWorld(string connectionString, CancellationToken ct)
        {
            Ct = ct;
            Settings = new WorkspaceDiskAlarmSettings { Runners = new() { [RunnerId] = "/work" } };
            _dbOptions = TestDbFixture.CreateDbContextOptions(connectionString);
            var faulted = new DbContextOptionsBuilder<AppDbContext>(_dbOptions)
                .AddInterceptors(Fault, ConnectionFault).Options;
            Services = new ServiceCollection()
                .AddScoped(_ => new AppDbContext(faulted))
                .AddScoped<IWorkspaceDiskAlertStore, WorkspaceDiskAlertStore>()
                .AddScoped<IAlertStore, AlertStore>()
                .AddScoped<IUnitOfWork, EfUnitOfWork>()
                .AddScoped<IChannelAlertStore, ChannelAlertStore>()
                .AddScoped<AlertService>()
                .AddScoped<AlertDigestFlusher>()
                .AddSingleton<AlertThrottle>()
                .AddSingleton<IAlertRouter>(Router)
                .AddSingleton<IAntiphonMessagingProducer>(Producer)
                .AddSingleton<IEventBus>(Bus)
                .AddSingleton<TimeProvider>(Time)
                .AddSingleton(Options.Create(SessionSettings))
                .AddSingleton(Options.Create(RoutingSettings))
                .AddLogging()
                .AddSingleton<ILogger<WorkspaceDiskAlertStore>>(StoreLogger)
                .BuildServiceProvider();
        }

        public void Sample(long? freeGiB, DateTimeOffset? at = null, string path = "/work")
        {
            var sample = HostStatsCacheTests.Sample(at: at ?? Time.GetUtcNow());
            _runner.Sample = sample with
            {
                Current = sample.Current! with
                {
                    Disks = freeGiB is { } free ? [new(path, free << 30, 1000L << 30)] : [],
                },
            };
        }

        public async Task StepAsync(long freeGiB)
        {
            Time.Advance(TimeSpan.FromSeconds(5));
            Sample(freeGiB);
            await TickAsync();
        }

        public async Task TickAsync()
        {
            using var poll = CreatePoll();
            await poll.TickOnceAsync(Ct);
        }

        public HostStatsPollService CreatePoll()
        {
            var settings = Options.Create(new HostStatsSettings());
            var cache = new HostStatsCache(settings.Value, Time);
            return new HostStatsPollService(_runner, cache, new HostStatsPollServiceTests.EmptyCounters(),
                Bus, settings, Time, Logger,
                diskPressure: new WorkspaceDiskPressure(cache, Options.Create(Settings), Time),
                scopes: Services.GetRequiredService<IServiceScopeFactory>());
        }

        public async Task AddCriticalSinkAsync()
        {
            await using var db = OpenDb();
            var now = Time.GetUtcNow().UtcDateTime;
            db.ChatChannels.Add(new ChatChannel
            {
                Id = Guid.NewGuid(), Provider = "slack", ExternalId = "disk-alert-sink",
                AlertMinSeverity = AlertSeverity.Critical, CreatedAt = now, UpdatedAt = now,
            });
            await db.SaveChangesAsync(Ct);
        }

        public AppDbContext OpenDb() => new(_dbOptions);

        public async Task<List<Alert>> AlertsAsync()
        {
            await using var db = OpenDb();
            return await db.Alerts.AsNoTracking().ToListAsync(Ct);
        }

        public async Task<WorkspaceDiskAlertState> StateAsync(AlertSeverity severity, string path = "/work")
        {
            await using var db = OpenDb();
            return await db.WorkspaceDiskAlertStates.AsNoTracking().SingleAsync(
                state => state.RunnerId == RunnerId && state.VolumePath == path && state.Severity == severity, Ct);
        }

        public async Task<IReadOnlyList<WorkspaceDiskAlertClaim>> ClaimAsync()
        {
            await using var scope = Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IWorkspaceDiskAlertStore>()
                .ClaimDueAsync(Time.GetUtcNow().UtcDateTime, Ct);
        }

        public async Task<int> SettleAsync(WorkspaceDiskAlertClaim claim)
        {
            await using var scope = Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IWorkspaceDiskAlertStore>()
                .SettleAsync(claim, true, Time.GetUtcNow().UtcDateTime, Ct);
        }

        public async Task<int> FlushAsync()
        {
            await using var scope = Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<AlertDigestFlusher>().FlushDueAsync(Ct);
        }

        public async Task<int> FlushLegacyAsync()
        {
            await using var db = OpenDb();
            var store = new LegacyStampStore(db);
            var flusher = new AlertDigestFlusher(store, new AlertThrottle(), Producer,
                Options.Create(RoutingSettings), Time, NullLogger<AlertDigestFlusher>.Instance);
            return await flusher.FlushDueAsync(Ct);
        }

        public ValueTask DisposeAsync() => Services.DisposeAsync();
    }

    private sealed class LegacyStampStore(AppDbContext db) : IChannelAlertStore
    {
        private readonly ChannelAlertStore _store = new(db);

        public Task<Alert?> FindAlertAsync(Guid id, CancellationToken ct) => _store.FindAlertAsync(id, ct);
        public Task<ChatChannel?> FindSinkAsync(Guid id, CancellationToken ct) => _store.FindSinkAsync(id, ct);
        public Task<Guid[]> ListEligibleSinksAsync(AlertSeverity severity, CancellationToken ct) =>
            _store.ListEligibleSinksAsync(severity, ct);

        public Task<Alert[]> ListPendingDiskAlertsAsync(DateTime cut, string source, string keyPrefix, CancellationToken ct) =>
            db.Alerts.AsNoTracking().Where(alert => alert.RoutedAt == null && alert.CreatedAt >= cut
                && alert.Severity == AlertSeverity.Critical && alert.Source == source && alert.DedupKey.StartsWith(keyPrefix))
                .OrderBy(alert => alert.CreatedAt).ThenBy(alert => alert.Id).Take(128).ToArrayAsync(ct);

        public Task StampExemplarAsync(Guid id, int suppressedCount, DateTime? routedAt, CancellationToken ct) =>
            _store.StampExemplarAsync(id, suppressedCount, routedAt, ct);

        public Task StampRecoveredAsync(Guid[] ids, DateTime routedAt, CancellationToken ct) =>
            db.Alerts.Where(alert => ids.Contains(alert.Id) && alert.RoutedAt == null)
                .ExecuteUpdateAsync(update => update.SetProperty(alert => alert.RoutedAt, routedAt), ct);
    }

    internal sealed class PollRunner : ISessionRunnerDirectory, IRunnerHostPollClient
    {
        public const string Id = "disk-alert-runner";
        public RunnerHostStatsDto? Sample { get; set; }
        public IReadOnlyList<string> KnownRunnerIds => [Id];
        public IRunnerHostPollClient? TryResolveForPolling(string? runnerId) => runnerId == Id ? this : null;
        public Task<RunnerDescriptor?> DescribeForPollingAsync(string? runnerId, CancellationToken ct) =>
            Task.FromResult<RunnerDescriptor?>(new(Id, Id, null, Sample?.At, Available: true,
                DispatchEligible: true, Stale: false, Capacity: 1, Capabilities: null));
        public Task<RunnerHostPollResult<RunnerHostStatsDto>> PollHostStatsAsync(CancellationToken ct) =>
            Task.FromResult(new RunnerHostPollResult<RunnerHostStatsDto>(RunnerHostPollStatus.Received, Sample));

        public ISessionRunnerClient Local => throw new NotSupportedException();
        public ISessionRunnerClient Resolve(string? runnerId) => throw new NotSupportedException();
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public Guid? GetLiveStoreId(string? runnerId) => throw new NotSupportedException();
        public Task<RunnerHostPollResult<HostLoadHistoryPage>> PollHostHistoryAsync(string? after, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class ConnectionFault : DbConnectionInterceptor
    {
        public bool Unavailable { get; set; }

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection,
            ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            Unavailable ? throw new TimeoutException("test database unavailable")
                : base.ConnectionOpeningAsync(connection, eventData, result, cancellationToken);
    }

    private sealed class TransactionFault : DbTransactionInterceptor
    {
        private int _loseNextCommit;
        public bool LoseNextCommit { set => Volatile.Write(ref _loseNextCommit, value ? 1 : 0); }
        public bool LedgerUnavailable { get; set; }
        public TaskCompletionSource Committed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReturnCommit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default) =>
            LedgerUnavailable ? throw new TimeoutException("test ledger transactions unavailable")
                : base.TransactionStartingAsync(connection, eventData, result, cancellationToken);

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _loseNextCommit, 0) == 0)
                return;
            Committed.TrySetResult();
            await ReturnCommit.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            throw new TimeoutException("test commit acknowledgment lost");
        }
    }

    private sealed class RecordingRouter : IAlertRouter
    {
        public Func<Guid, bool> Accept { get; set; } = _ => false;
        public ConcurrentQueue<Guid> Attempts { get; } = new();
        public async Task RouteAsync(Guid alertId, CancellationToken ct) => _ = await TryRouteAsync(alertId, ct);

        public Task<bool> TryRouteAsync(Guid alertId, CancellationToken ct)
        {
            Attempts.Enqueue(alertId);
            return Task.FromResult(Accept(alertId));
        }
    }

    private sealed class BrokerProducer : IAntiphonMessagingProducer
    {
        public bool Fail { get; set; }
        public List<ChannelReply> Sent { get; } = [];

        public Task SendAsync(ChannelReply reply, CancellationToken cancellationToken = default)
        {
            if (Fail)
                throw new IOException("test broker unavailable");
            Sent.Add(reply);
            return Task.CompletedTask;
        }
    }
}
