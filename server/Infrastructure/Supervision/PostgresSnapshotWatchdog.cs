using System.Globalization;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Infrastructure.Supervision;

/// <summary>Checks the desktop snapshot publisher's final files independently of the backup job.</summary>
internal sealed class PostgresSnapshotWatchdog(
    PostgresSnapshotWatchdog.Settings settings,
    TimeProvider clock,
    IServiceScopeFactory scopes,
    ILogger<PostgresSnapshotWatchdog> logger) : BackgroundService
{
    internal sealed record Settings(string BackupDirectory);

    internal const string BackupDirectoryKey = "PostgresSnapshotWatchdog:BackupDirectory";
    private const string Source = "postgres-backup";
    private const string DumpPrefix = "antiphon-";
    private const string DumpSuffix = ".dump";
    private static readonly TimeZoneInfo BackupTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
    private DateOnly? _completedDay;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A filesystem or alert-store stall must not block host startup.
        await Task.Yield();
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        try
        {
            do
            {
                try
                {
                    await CheckAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "PostgreSQL snapshot check failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task CheckAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow();
        var localNow = TimeZoneInfo.ConvertTime(now, BackupTimeZone);
        var day = DateOnly.FromDateTime(localNow.DateTime);
        if (localNow.Hour < 8 || _completedDay == day)
            return;

        var latest = LatestVerifiedDump(now);
        if (latest is { } stamp && DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(stamp, BackupTimeZone).DateTime) == day)
        {
            _completedDay = day;
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        // The date occupies the first four bytes; the remaining bytes namespace this alert
        // so today's row and dedup key survive a host restart.
        var id = new Guid(day.DayNumber, 0x2876, 0x4800, 0x9A, 0xCA, 0x95, 0xC0, 0x63, 0xED, 0x7D, 0x41);
        var prior = await scope.ServiceProvider.GetRequiredService<IChannelAlertStore>().FindAlertAsync(id, cancellationToken);
        var dayText = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var detail = $"No verified dump for {dayText} (Europe/London). " +
            (latest is { } last ? $"Last verified dump was at {last:u}." : "No verified dump was found.");
        if (prior?.RoutedAt is not null ||
            await scope.ServiceProvider.GetRequiredService<IAlertService>().TryRaiseAsync(id,
                new AlertRaise(AlertSeverity.Error, Source, "Daily PostgreSQL snapshot missing", detail,
                    DedupKey: $"{Source}:{dayText}"), cancellationToken))
            _completedDay = day;
    }

    private DateTimeOffset? LatestVerifiedDump(DateTimeOffset now)
    {
        DateTimeOffset? latest = null;
        try
        {
            // PlainPublish renames the partial only after the second verification. The
            // final name survives a failure to write the status JSON or notify Windmill.
            foreach (var file in new DirectoryInfo(settings.BackupDirectory).EnumerateFiles("antiphon-*.dump",
                new EnumerationOptions { AttributesToSkip = FileAttributes.Hidden | FileAttributes.ReparsePoint }))
            {
                var name = file.Name;
                if (!name.StartsWith(DumpPrefix, StringComparison.OrdinalIgnoreCase) ||
                    !name.EndsWith(DumpSuffix, StringComparison.OrdinalIgnoreCase) ||
                    !DateTimeOffset.TryParseExact(name.AsSpan(DumpPrefix.Length, name.Length - DumpPrefix.Length - DumpSuffix.Length),
                        "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var stamp) ||
                    stamp > now || latest >= stamp || file.Length == 0)
                    continue;
                latest = stamp;
            }
        }
        catch (DirectoryNotFoundException)
        {
            // The publisher may never have started or created its destination.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            logger.LogWarning(ex, "Could not read the PostgreSQL snapshot directory");
        }
        return latest;
    }
}
