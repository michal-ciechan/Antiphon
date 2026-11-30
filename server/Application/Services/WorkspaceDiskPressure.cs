using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

public sealed class WorkspaceDiskPressure(HostStatsCache cache, IOptions<WorkspaceDiskAlarmSettings> options, TimeProvider time)
{
    internal const string AlertSource = "workspace-disk";
    internal const string AlertKeyPrefix = "workspace-disk-low:";

    internal static bool IsRecoverableCriticalAlert(AlertSeverity severity, string source, string dedupKey) =>
        severity == AlertSeverity.Critical && source == AlertSource && dedupKey.StartsWith(AlertKeyPrefix, StringComparison.Ordinal);

    public sealed record Reading(RunnerHostDiskDto Disk, DateTimeOffset ObservedAt, bool Warn, bool Emergency, bool Hold);

    public Reading? Read(string runnerId, bool retainStaleHold = false) =>
        Read(cache, options.Value, runnerId, time.GetUtcNow(), retainStaleHold);

    internal IEnumerable<Reading> ReadVolumes(string runnerId, bool retainStaleHold) =>
        ReadVolumes(cache, options.Value, runnerId, time.GetUtcNow(), retainStaleHold);

    internal static Reading? Read(HostStatsCache cache, WorkspaceDiskAlarmSettings settings, string runnerId,
        DateTimeOffset now, bool retainStaleHold = false) =>
        ReadVolumes(cache, settings, runnerId, now, retainStaleHold)
            .OrderByDescending(reading => reading.Hold)
            .ThenByDescending(reading => reading.Emergency)
            .ThenByDescending(reading => reading.Warn)
            .ThenBy(reading => reading.Disk.FreeBytes)
            .FirstOrDefault();

    private static IEnumerable<Reading> ReadVolumes(HostStatsCache cache, WorkspaceDiskAlarmSettings settings,
        string runnerId, DateTimeOffset now, bool retainStaleHold)
    {
        if (!settings.Enabled || !settings.Runners.TryGetValue(runnerId, out var volume)
            || RunnerRequestIntent.IsDesktopAlias(runnerId) || string.IsNullOrWhiteSpace(volume))
            return [];
        var sample = cache.Latest(runnerId);
        var disks = retainStaleHold ? cache.LatestDisks(runnerId)
            : sample?.Snapshot.Current?.Disks?.Where(HostStatsCache.IsValidDisk)
                .Select(disk => new HostDiskStatsSample(disk, sample.ObservedAt)).ToArray() ?? [];
        return disks
            .Where(item => item.Disk.Path == volume || settings.IncludeRootAndTemp && item.Disk.Path is "/" or "/tmp")
            .Select(item => new Reading(item.Disk, item.ObservedAt,
                AttentionService.IsWorkspaceDiskLow(item.Disk.FreeBytes, item.Disk.TotalBytes, settings.UsedPercent)
                    || Below(item.Disk, settings.WarnFreeGiB),
                Below(item.Disk, settings.MinFreeGiB), Below(item.Disk, settings.HoldFreeGiB)))
            .Where(reading => now - reading.ObservedAt <= TimeSpan.FromMinutes(settings.SampleFreshMinutes)
                || retainStaleHold && reading.Hold);
    }

    private static bool Below(RunnerHostDiskDto disk, int gib) =>
        AttentionService.IsWorkspaceDiskUnderFloor(disk.FreeBytes, disk.TotalBytes, gib);
}
