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
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class WorkspaceDiskAlertIntakeTests
{
    [Test]
    [Arguments("I-12")]
    [Arguments("I-13")]
    [Arguments("I-14")]
    public async Task crossing_identity_survives_fallback_and_rollback(string scenario)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var world = new IntakeWorld(database.ConnectionString, deadline.Token);
        await CreateUnpublishedLedgerAsync(world);
        switch (scenario)
        {
            case "I-12": await KeepFallbackIdentityAfterRestartAsync(world, database.ConnectionString); break;
            case "I-13": await ExpireOldStampAndQuarantineMissingAlertAsync(world, database.ConnectionString); break;
            case "I-14": await BoundFallbackWhilePeerAdvancesAsync(world); break;
            default: throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }
    }

    private static async Task KeepFallbackIdentityAfterRestartAsync(IntakeWorld world, string connectionString)
    {
        await world.StepAsync(300);
        var healthy = await world.StateAsync(AlertSeverity.Critical);
        await world.AddCriticalSinkAsync();
        world.Time.Advance(TimeSpan.FromSeconds(5));
        var capturedAt = world.Time.GetUtcNow();
        world.Sample(80);
        world.Fault.LedgerUnavailable = true;
        await world.TickAsync();
        var original = (await world.AlertsAsync()).Single(alert => alert.Severity == AlertSeverity.Critical);
        (await world.StateAsync(AlertSeverity.Critical)).Version.ShouldBe(healthy.Version);

        world.Fault.LedgerUnavailable = false;
        (await world.FlushAsync()).ShouldBe(1);
        world.Producer.Sent.ShouldHaveSingleItem().Text.ShouldContain(original.Detail!);
        (await world.AlertsAsync()).Single(alert => alert.Id == original.Id).RoutedAt.ShouldNotBeNull();

        await using var restarted = new IntakeWorld(connectionString, world.Ct);
        restarted.Time.Advance(capturedAt - restarted.Time.GetUtcNow());
        restarted.Sample(80, at: capturedAt);
        restarted.Fault.LedgerUnavailable = true;
        using var poll = restarted.CreatePoll();
        await poll.TickOnceAsync(world.Ct);
        restarted.Fault.LedgerUnavailable = false;
        await poll.TickOnceAsync(world.Ct);
        (await restarted.FlushAsync()).ShouldBe(0, "the fallback crossing already has a broker publication");
        restarted.Producer.Sent.ShouldBeEmpty();
        restarted.Bus.PublishedEvents.ShouldNotContain(e => e.EventName == "AlertRaised");
        (await restarted.AlertsAsync()).Where(alert => alert.Severity == AlertSeverity.Critical)
            .Select(alert => alert.Id).ShouldBe(new[] { original.Id });
        var reconciled = await restarted.StateAsync(AlertSeverity.Critical);
        reconciled.LastSampleAt.ShouldBe(capturedAt.UtcDateTime);
        reconciled.PendingAlertId.ShouldBeNull();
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

    private static async Task BoundFallbackWhilePeerAdvancesAsync(IntakeWorld world)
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
            world.Time.Advance(TimeSpan.FromSeconds(5));
            crossings.Add(world.Time.GetUtcNow().UtcDateTime);
            world.Sample(80);
            await blocked.TickOnceAsync(world.Ct);
            peak = Math.Max(peak, blocked.BufferedDiskObservationCount(new(world.RunnerId, "/work")));
        }
        peak.ShouldBeLessThanOrEqualTo(cap, "peer progress must not grow the blocked poller's observation buffer");
        world.Logger.Entries.ShouldContain(entry => entry.Message.Contains("disk alert buffer full"));

        // No sink was enabled, so every fallback Critical is still outstanding in Alerts.
        var outstanding = (await world.AlertsAsync()).Where(alert => alert.Severity == AlertSeverity.Critical)
            .OrderBy(alert => alert.CreatedAt).ToArray();
        outstanding.Select(alert => alert.CreatedAt).ShouldBe(crossings);
        outstanding.Select(alert => alert.Id).Distinct().Count().ShouldBe(crossings.Count);
        outstanding.ShouldAllBe(alert => alert.RoutedAt == null);

        world.Time.Advance(TimeSpan.FromSeconds(5));
        world.Sample(79);
        await blocked.TickOnceAsync(world.Ct);
        world.Fault.LedgerUnavailable = false;
        await blocked.TickOnceAsync(world.Ct);
        var pending = await world.StateAsync(AlertSeverity.Critical);
        pending.PendingAlertId.ShouldBe(outstanding[^1].Id);
        (await world.AlertsAsync()).Where(alert => alert.Severity == AlertSeverity.Critical)
            .Select(alert => alert.Id).ShouldBe(outstanding.Select(alert => alert.Id), ignoreOrder: true);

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
        await CreateUnpublishedLedgerAsync(world);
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

    // The migration is scaffolded after these red witnesses. Build just the ledger
    // from the mapped model in each disposable database for the pre-fix run.
    private static async Task CreateUnpublishedLedgerAsync(IntakeWorld world)
    {
        await using var db = world.OpenDb();
        var model = db.GetService<IDesignTimeModel>().Model;
        var operations = db.GetService<IMigrationsModelDiffer>().GetDifferences(null, model.GetRelationalModel())
            .Where(operation => operation is CreateTableOperation { Name: "WorkspaceDiskAlertStates" }
                or CreateIndexOperation { Table: "WorkspaceDiskAlertStates" })
            .ToArray();
        foreach (var command in db.GetService<IMigrationsSqlGenerator>().Generate(operations, model))
            await db.Database.ExecuteSqlRawAsync(command.CommandText, world.Ct);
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
        var original = (await world.AlertsAsync()).ShouldHaveSingleItem(
            "legacy intake must preserve the crossing even when the next sample is healthy");
        original.CreatedAt.ShouldBe(originalTime);
        original.Detail.ShouldBe("/work has 140 GiB free. New task dispatch is open on this runner.");

        world.Fault.LedgerUnavailable = false;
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
    [Arguments("I-1")]
    [Arguments("I-2")]
    [Arguments("I-3")]
    [Arguments("I-4")]
    [Arguments("I-5")]
    [Arguments("I-6")]
    [Arguments("I-7")]
    [Arguments("I-8")]
    public async Task pending_crossing_keeps_its_id_after_restart(string scenario)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var world = new IntakeWorld(database.ConnectionString, deadline.Token);
        switch (scenario)
        {
            case "I-1": await ReplayAfterRestartAsync(world); break;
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

    private static async Task ReplayAfterRestartAsync(IntakeWorld world)
    {
        world.Sample(140);
        await world.TickAsync();
        var original = world.Router.Attempts.ShouldHaveSingleItem();
        var pending = await world.StateAsync(AlertSeverity.Warning);
        pending.PendingAlertId.ShouldBe(original);
        var beforeRestart = (await world.AlertsAsync()).ShouldHaveSingleItem();
        beforeRestart.Id.ShouldBe(original);
        beforeRestart.CreatedAt.ShouldBe(world.Time.GetUtcNow().UtcDateTime);

        world.Router.Accept = _ => true;
        world.Time.Advance(TimeSpan.FromMinutes(1));
        await world.TickAsync();

        world.Router.Attempts.Count.ShouldBe(2);
        world.Router.Attempts.Last().ShouldBe(original, "restart must replay the original pending crossing ID");
        (await world.AlertsAsync()).ShouldHaveSingleItem().Id.ShouldBe(original);
        var settled = await world.StateAsync(AlertSeverity.Warning);
        settled.PendingAlertId.ShouldBeNull();
        settled.Version.ShouldBe(pending.Version, "the repeated runner sample cannot advance the watermark");
        world.Bus.PublishedEvents.Count(e => e.EventName == "AlertRaised").ShouldBe(1);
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

        world.Settings.HoldFreeGiB = 90;
        await world.StepAsync(79);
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
            Settings = new WorkspaceDiskAlarmSettings { Runners = new() { [RunnerId] = "/work" }, HoldFreeGiB = 0 };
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

        public Task<Alert[]> ListPendingCriticalAsync(DateTime cut, string source, string keyPrefix, CancellationToken ct) =>
            db.Alerts.AsNoTracking().Where(alert => alert.RoutedAt == null && alert.CreatedAt >= cut
                && alert.Severity == AlertSeverity.Critical && alert.Source == source && alert.DedupKey.StartsWith(keyPrefix))
                .OrderBy(alert => alert.CreatedAt).ThenBy(alert => alert.Id).Take(128).ToArrayAsync(ct);

        public Task StampExemplarAsync(Guid id, int suppressedCount, DateTime? routedAt, CancellationToken ct) =>
            _store.StampExemplarAsync(id, suppressedCount, routedAt, ct);

        public Task StampRecoveredAsync(Guid[] ids, DateTime routedAt, CancellationToken ct) =>
            db.Alerts.Where(alert => ids.Contains(alert.Id) && alert.RoutedAt == null)
                .ExecuteUpdateAsync(update => update.SetProperty(alert => alert.RoutedAt, routedAt), ct);
    }

    private sealed class PollRunner : ISessionRunnerDirectory, IRunnerHostPollClient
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
