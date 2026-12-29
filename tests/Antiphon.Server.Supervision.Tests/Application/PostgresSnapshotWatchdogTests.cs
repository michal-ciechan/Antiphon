using Antiphon.Postgres;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Composition;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Supervision;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class PostgresSnapshotWatchdogTests
{
    [Test]
    [Arguments(false, "", false)]
    [Arguments(true, "", false)]
    [Arguments(true, "offline-test-backups", true)]
    public void Host_registers_the_watchdog_only_with_an_explicit_backup_directory(bool set, string value, bool expected)
    {
        const string key = "PostgresSnapshotWatchdog:BackupDirectory";
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        if (set)
            builder.Configuration[key] = value;
        else
            builder.Configuration[key].ShouldBeNull();

        builder.AddAntiphonHost(null, new PostgresConnectionSettings());

        builder.Services.Any(registration => registration.ServiceType == typeof(IHostedService) &&
            registration.ImplementationType == typeof(PostgresSnapshotWatchdog))
            .ShouldBe(expected);
        if (expected)
            builder.Services.Single(registration => registration.ServiceType == typeof(PostgresSnapshotWatchdog.Settings))
                .ImplementationInstance.ShouldBeOfType<PostgresSnapshotWatchdog.Settings>().BackupDirectory.ShouldBe(value);
    }

    [Test]
    public async Task A_dump_published_at_0817_is_on_time()
    {
        using var fixture = new Fixture(new DateTimeOffset(2026, 7, 19, 6, 50, 0, TimeSpan.Zero));
        using var watcher = fixture.NewWatcher();
        await watcher.CheckAsync(CancellationToken.None);
        fixture.Clock.Advance(TimeSpan.FromMinutes(10));
        await watcher.CheckAsync(CancellationToken.None);
        fixture.Clock.Advance(TimeSpan.FromMinutes(17));
        fixture.Write("antiphon-20260719T065000Z.dump");
        await watcher.CheckAsync(CancellationToken.None);
        fixture.Clock.Advance(TimeSpan.FromMinutes(73));
        await watcher.CheckAsync(CancellationToken.None);
        fixture.Alerts.Attempts.ShouldBeEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_missed_London_day_alerts_once_even_after_restart_and_a_recovery_quiets_the_check(bool priorDump)
    {
        using var fixture = new Fixture(new DateTimeOffset(2026, 7, 19, 6, 59, 0, TimeSpan.Zero));
        if (priorDump)
        {
            fixture.Write("antiphon-20260718T065000Z.dump");
            fixture.Write("antiphon-20260719T065000Z.dump.partial");
            fixture.Write("antiphon-20260719T101000Z.dump");
            fixture.Write("antiphon-20260719T065000Z.dump", "");
            fixture.Write("snapshot-status.json", """{"utc":"20260719T065000Z","exit":5,"mode":"plain"}""");
        }

        using var watcher = fixture.NewWatcher();
        await watcher.CheckAsync(CancellationToken.None);
        fixture.Alerts.Attempts.ShouldBeEmpty("07:59 Europe/London is before the first check");
        fixture.Clock.Advance(TimeSpan.FromMinutes(91));
        await watcher.CheckAsync(CancellationToken.None);
        await watcher.CheckAsync(CancellationToken.None);
        var (id, raise) = fixture.Alerts.Attempts.ShouldHaveSingleItem();
        raise.Severity.ShouldBe(AlertSeverity.Error);
        raise.DedupKey.ShouldBe("postgres-backup:2026-07-19");
        raise.Detail.ShouldContain(priorDump ? "2026-07-18 06:50:00Z" : "No verified dump was found.");

        fixture.Alerts.Rows[id].RoutedAt = fixture.Clock.GetUtcNow().UtcDateTime;
        using var restarted = fixture.NewWatcher();
        await restarted.CheckAsync(CancellationToken.None);
        fixture.Alerts.Attempts.Count.ShouldBe(1, "an already-routed day survives a new watchdog instance");

        fixture.Clock.Advance(TimeSpan.FromMinutes(25));
        fixture.Write("antiphon-20260719T065000Z.dump");
        await restarted.CheckAsync(CancellationToken.None);
        fixture.Clock.Advance(TimeSpan.FromMinutes(5));
        using var afterRecovery = fixture.NewWatcher();
        await afterRecovery.CheckAsync(CancellationToken.None);
        await afterRecovery.CheckAsync(CancellationToken.None);
        var recovery = fixture.Alerts.Attempts.Skip(1).ShouldHaveSingleItem().Raise;
        recovery.Severity.ShouldBe(AlertSeverity.Info);
        recovery.Title.ShouldBe("PostgreSQL backup is there");
        recovery.Detail.ShouldBeNull();

        fixture.Clock.Advance(TimeSpan.FromHours(23.5));
        fixture.Write("antiphon-20260720T065000Z.dump");
        await afterRecovery.CheckAsync(CancellationToken.None);
        fixture.Alerts.Attempts.Count.ShouldBe(2, "a new verified dump is good even with a stale or absent status file");

        fixture.Clock.Advance(TimeSpan.FromDays(1));
        await afterRecovery.CheckAsync(CancellationToken.None);
        fixture.Alerts.Attempts.Count.ShouldBe(3);
        fixture.Alerts.Attempts[2].Id.ShouldNotBe(id);
        fixture.Alerts.Attempts[2].Raise.DedupKey.ShouldBe("postgres-backup:2026-07-21");
    }

    [Test]
    public async Task A_dump_at_0745_does_not_count_but_an_afternoon_manual_dump_does()
    {
        using var fixture = new Fixture(new DateTimeOffset(2026, 11, 19, 9, 30, 0, TimeSpan.Zero));
        fixture.Write("antiphon-20261119T074500Z.dump");
        using var watcher = fixture.NewWatcher();
        await watcher.CheckAsync(CancellationToken.None);
        fixture.Alerts.Attempts.ShouldHaveSingleItem().Raise.Severity.ShouldBe(AlertSeverity.Error);

        fixture.Clock.Advance(TimeSpan.FromHours(5));
        fixture.Write("antiphon-20261119T143000Z.dump");
        await watcher.CheckAsync(CancellationToken.None);
        fixture.Alerts.Attempts.Skip(1).ShouldHaveSingleItem().Raise.Title.ShouldBe("PostgreSQL backup is there");
    }

    [Test]
    [Arguments(false, "missing")]
    [Arguments(true, "unreadable")]
    public async Task Folder_failure_is_reported_in_log_and_alert(bool unreadable, string reason)
    {
        using var fixture = new Fixture(new DateTimeOffset(2026, 11, 19, 9, 30, 0, TimeSpan.Zero));
        var path = Path.Combine(fixture.BackupDirectory, unreadable ? new string('a', 300) : "absent");
        using var watcher = fixture.NewWatcher(path);
        await watcher.CheckAsync(CancellationToken.None);
        fixture.Logger.Entries.ShouldHaveSingleItem().Message.ShouldContain(reason);
        var alert = fixture.Alerts.Attempts.ShouldHaveSingleItem().Raise;
        alert.Detail.ShouldContain(reason);
        alert.Detail.ShouldContain(path);
    }

    [Test]
    public async Task Watchdog_retries_failed_alert_intake_under_the_same_daily_identity()
    {
        using var fixture = new Fixture(new DateTimeOffset(2026, 11, 19, 9, 30, 0, TimeSpan.Zero));
        fixture.Alerts.Accept = false;
        using var watcher = fixture.NewWatcher();
        await watcher.CheckAsync(CancellationToken.None);
        fixture.Alerts.Attempts.Count.ShouldBe(1);
        fixture.Alerts.Rows.ShouldBeEmpty();

        fixture.Alerts.Accept = true;
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        await watcher.CheckAsync(CancellationToken.None);
        fixture.Alerts.Attempts.Count.ShouldBe(2);
        fixture.Alerts.Attempts[1].Id.ShouldBe(fixture.Alerts.Attempts[0].Id);
        fixture.Alerts.Rows.Count.ShouldBe(1);
    }

    [Test]
    public async Task Watchdog_does_not_use_a_later_filesystem_mtime_as_proof_of_a_new_dump()
    {
        using var fixture = new Fixture(new DateTimeOffset(2026, 11, 19, 9, 30, 0, TimeSpan.Zero));
        var path = fixture.Write("antiphon-20261118T075000Z.dump");
        File.SetLastWriteTimeUtc(path, fixture.Clock.GetUtcNow().UtcDateTime);
        File.GetLastWriteTimeUtc(path).ShouldBe(fixture.Clock.GetUtcNow().UtcDateTime);
        using var watcher = fixture.NewWatcher();
        await watcher.CheckAsync(CancellationToken.None);
        fixture.Alerts.Attempts.ShouldHaveSingleItem().Raise.Detail.ShouldContain("2026-11-18 07:50:00Z");
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("card2876-");
        private readonly ServiceProvider _services;

        public Fixture(DateTimeOffset now)
        {
            Clock = new FakeTimeProvider(now);
            _services = new ServiceCollection().AddSingleton<IAlertService>(Alerts)
                .AddSingleton<IChannelAlertStore>(Alerts).BuildServiceProvider();
        }

        public string BackupDirectory => Path.Combine(_root.FullName, "backup");
        public FakeTimeProvider Clock { get; }
        public RecordingAlerts Alerts { get; } = new();
        public RecordingLogger<PostgresSnapshotWatchdog> Logger { get; } = new();

        public PostgresSnapshotWatchdog NewWatcher(string? path = null) => new(new(path ?? BackupDirectory), Clock,
            _services.GetRequiredService<IServiceScopeFactory>(), Logger);

        public string Write(string name, string content = "verified fixture")
        {
            Directory.CreateDirectory(BackupDirectory);
            var file = Path.Combine(BackupDirectory, name);
            File.WriteAllText(file, content);
            return file;
        }

        public void Dispose()
        {
            _services.Dispose();
            _root.Delete(recursive: true);
        }
    }

    private sealed class RecordingAlerts : IAlertService, IChannelAlertStore
    {
        public List<(Guid Id, AlertRaise Raise)> Attempts { get; } = [];
        public Dictionary<Guid, Alert> Rows { get; } = [];
        public bool Accept { get; set; } = true;

        public Task<bool> TryRaiseAsync(Guid id, AlertRaise alert, CancellationToken ct)
        {
            Attempts.Add((id, alert));
            if (Accept)
                Rows.TryAdd(id, new Alert { Id = id });
            return Task.FromResult(Accept);
        }

        public Task<Alert?> FindAlertAsync(Guid id, CancellationToken ct) => Task.FromResult(Rows.GetValueOrDefault(id));
        public Task RaiseAsync(AlertRaise alert, CancellationToken ct) => throw new NotSupportedException();
        public Task<ChatChannel?> FindSinkAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<Guid[]> ListEligibleSinksAsync(AlertSeverity severity, CancellationToken ct) => throw new NotSupportedException();
        public Task<Alert[]> ListPendingDiskAlertsAsync(DateTime cut, string source, string keyPrefix, CancellationToken ct) => throw new NotSupportedException();
        public Task StampExemplarAsync(Guid id, int suppressedCount, DateTime? routedAt, CancellationToken ct) => throw new NotSupportedException();
        public Task StampRecoveredAsync(Guid[] ids, DateTime routedAt, CancellationToken ct) => throw new NotSupportedException();
    }
}
