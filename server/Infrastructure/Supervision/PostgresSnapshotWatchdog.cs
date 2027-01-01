using Antiphon.Server.Application.Core;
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
    internal sealed record Settings(string BackupDirectory)
    {
        public TimeOnly AlertAfterLondonTime { get; init; } = DefaultAlertAfterLondonTime;
    }

    internal const string BackupDirectoryKey = "PostgresSnapshotWatchdog:BackupDirectory";
    internal const string AlertAfterLondonTimeKey = "PostgresSnapshotWatchdog:AlertAfterLondonTime";
    internal static readonly TimeOnly DefaultAlertAfterLondonTime = new(9, 30);
    private const string Source = "postgres-backup";
    private const string DumpPrefix = "antiphon-";
    private const string DumpSuffix = ".dump";
    private static readonly TimeZoneInfo BackupTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
    private static readonly TimeOnly FirstCheck = new(8, 0);
    private static readonly TimeOnly DumpCutoff = new(7, 45);
    private DateOnly? _alertedDay;
    private DateOnly? _completedDay;
    private string? _folderProblem;

    internal static void LogStartup(ILogger logger, Settings? configured)
    {
        if (configured is null)
            logger.LogInformation("PostgreSQL snapshot watchdog off because {Setting} is empty", BackupDirectoryKey);
        else
            logger.LogInformation("PostgreSQL snapshot watchdog on, watching {BackupDirectory}", configured.BackupDirectory);
    }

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
        var localNow = TimeZoneInfo.ConvertTime(now, BackupTimeZone).DateTime;
        var day = DateOnly.FromDateTime(localNow);
        var time = TimeOnly.FromDateTime(localNow);
        if (time < FirstCheck || _completedDay == day)
            return;

        var (latest, problem) = ReadBackupDirectory(now);
        var good = latest is { } stamp && TimeZoneInfo.ConvertTime(stamp, BackupTimeZone).DateTime > day.ToDateTime(DumpCutoff);
        if (!good && (time < settings.AlertAfterLondonTime || _alertedDay == day))
            return;

        await using var scope = scopes.CreateAsyncScope();
        using var passCost = BackgroundCosts.Start(scope.ServiceProvider, nameof(PostgresSnapshotWatchdog));
        var store = scope.ServiceProvider.GetRequiredService<IChannelAlertStore>();
        // Preserve the original missing-alert identity. The recovery uses a different
        // namespace so its single line cannot replace or be grouped with the error.
        var id = DailyAlertId(day, 0x4800);
        var dayText = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var key = $"{Source}:{dayText}";
        var prior = _alertedDay == day ? null : await store.FindAlertAsync(id, cancellationToken);
        if (good)
        {
            if (_alertedDay != day && prior is null)
            {
                _completedDay = day;
                return;
            }

            var recoveryId = DailyAlertId(day, 0x4801);
            var recovery = await store.FindAlertAsync(recoveryId, cancellationToken);
            if (recovery?.RoutedAt is not null ||
                await scope.ServiceProvider.GetRequiredService<IAlertService>().TryRaiseAsync(recoveryId,
                    new AlertRaise(AlertSeverity.Info, Source, "PostgreSQL backup is there",
                        DedupKey: $"{key}:recovered"), cancellationToken))
                _completedDay = day;
            return;
        }

        var title = problem is null ? "Daily PostgreSQL snapshot missing" : $"PostgreSQL snapshot folder {problem}";
        var detail = problem is null
            ? $"No qualifying verified dump for {dayText} (Europe/London). " +
                (latest is { } last ? $"Last verified dump was at {last:u}." : "No verified dump was found.")
            : $"Backup folder is {problem} for {dayText} (Europe/London): {settings.BackupDirectory}";
        if (prior?.RoutedAt is not null ||
            await scope.ServiceProvider.GetRequiredService<IAlertService>().TryRaiseAsync(id,
                new AlertRaise(AlertSeverity.Error, Source, title, detail, DedupKey: key), cancellationToken))
            _alertedDay = day;
    }

    private static Guid DailyAlertId(DateOnly day, short alertKind) =>
        new(day.DayNumber, 0x2876, alertKind, 0x9A, 0xCA, 0x95, 0xC0, 0x63, 0xED, 0x7D, 0x41);

    private (DateTimeOffset? Latest, string? Problem) ReadBackupDirectory(DateTimeOffset now)
    {
        DateTimeOffset? latest = null;
        try
        {
            // PlainPublish renames the partial only after the second verification. The
            // final name survives a failure to write the status JSON or notify Windmill.
            foreach (var file in new DirectoryInfo(settings.BackupDirectory).EnumerateFiles("antiphon-*.dump",
                new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.Hidden | FileAttributes.ReparsePoint }))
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            var problem = ex is DirectoryNotFoundException ? "missing" : "unreadable";
            if (_folderProblem != problem)
                logger.LogWarning(ex, "PostgreSQL snapshot folder {BackupDirectory} is {Problem}", settings.BackupDirectory, problem);
            _folderProblem = problem;
            return (null, problem);
        }

        _folderProblem = null;
        return (latest, null);
    }
}
