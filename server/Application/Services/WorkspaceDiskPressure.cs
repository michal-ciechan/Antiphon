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

    /// <summary>CARD-2639: <see cref="IsUnreadable(HostStatsCache, WorkspaceDiskAlarmSettings, string, DateTimeOffset)"/> now.</summary>
    internal bool IsUnreadable(string runnerId) => IsUnreadable(cache, options.Value, runnerId, time.GetUtcNow());

    internal static Reading? Read(HostStatsCache cache, WorkspaceDiskAlarmSettings settings, string runnerId,
        DateTimeOffset now, bool retainStaleHold = false) =>
        ReadVolumes(cache, settings, runnerId, now, retainStaleHold)
            .OrderByDescending(reading => reading.Hold)
            .ThenByDescending(reading => reading.Emergency)
            .ThenByDescending(reading => reading.Warn)
            .ThenBy(reading => reading.Disk.FreeBytes)
            .FirstOrDefault();

    /// <summary>
    /// CARD-2639: after the first poll, warn when a listed drive has no fresh reading. A failed
    /// first poll leaves the hold open just like a snapshot with no path on the drive.
    /// </summary>
    internal static bool IsUnreadable(HostStatsCache cache, WorkspaceDiskAlarmSettings settings, string runnerId,
        DateTimeOffset now) =>
        settings.Enabled && settings.Runners.TryGetValue(runnerId, out var volume) && WorkspaceDiskAlarmSettings.IsDriveRoot(volume)
        && !WorkspaceDiskAlarmSettings.IsNonCanonicalDesktopKey(runnerId) && cache.HasPollResult(runnerId)
        && !ReadVolumes(cache, settings, runnerId, now, retainStaleHold: false).Any();

    private static IEnumerable<Reading> ReadVolumes(HostStatsCache cache, WorkspaceDiskAlarmSettings settings,
        string runnerId, DateTimeOffset now, bool retainStaleHold)
    {
        // CARD-2639 D-1: the canonical `desktop` key is alarmed. Any other desktop alias names no cache entry
        // the poller writes, so it alarms nothing here and the validator refuses it.
        if (!settings.Enabled || !settings.Runners.TryGetValue(runnerId, out var volume)
            || WorkspaceDiskAlarmSettings.IsNonCanonicalDesktopKey(runnerId) || string.IsNullOrWhiteSpace(volume))
            return [];
        // Paths on one drive are alternate readings of the same volume. A missing path in the
        // latest snapshot must not retain an older low reading after another path recovers.
        var driveRoot = WorkspaceDiskAlarmSettings.IsDriveRoot(volume);
        var sample = cache.Latest(runnerId);
        var disks = retainStaleHold && !driveRoot ? cache.LatestDisks(runnerId)
            : sample?.Snapshot.Current?.Disks?.Where(HostStatsCache.IsValidDisk)
                .Select(disk => new HostDiskStatsSample(disk, sample.ObservedAt)).ToArray() ?? [];
        var freshFor = TimeSpan.FromMinutes(settings.SampleFreshMinutes);
        if (driveRoot)
            return ReadDriveRoot(disks, settings, volume, now, freshFor);
        return disks
            .Where(item => item.Disk.Path == volume || settings.IncludeRootAndTemp && item.Disk.Path is "/" or "/tmp")
            .Select(item => new Reading(item.Disk, item.ObservedAt,
                AttentionService.IsWorkspaceDiskLow(item.Disk.FreeBytes, item.Disk.TotalBytes, settings.UsedPercent)
                    || Below(item.Disk, settings.WarnFreeGiB),
                Below(item.Disk, settings.MinFreeGiB), Below(item.Disk, settings.HoldFreeGiB)))
            .Where(reading => now - reading.ObservedAt <= freshFor || retainStaleHold && reading.Hold);
    }

    /// <summary>
    /// CARD-2639 D-2/D-3: every reported path on the drive is the same volume, so they collapse into one
    /// reading at the lowest free bytes, named by the configured root (one attention row, one alert key).
    /// Only fresh paths count, even for the dispatch hold: a drive root fails open, so a stale or missing
    /// sample can never wedge desktop dispatch (unlike a Linux volume, which keeps a stale hold). Absolute
    /// floors only: the desktop volume is shared with personal data, so its used percentage means nothing.
    /// </summary>
    private static IEnumerable<Reading> ReadDriveRoot(IEnumerable<HostDiskStatsSample> disks,
        WorkspaceDiskAlarmSettings settings, string volume, DateTimeOffset now, TimeSpan freshFor)
    {
        if (disks.Where(item => IsOnDrive(item.Disk.Path, volume) && now - item.ObservedAt <= freshFor)
                .MinBy(item => item.Disk.FreeBytes) is not { } lowest)
            return [];
        var disk = lowest.Disk with { Path = volume };
        return [new Reading(disk, lowest.ObservedAt, Below(disk, settings.WarnFreeGiB),
            Below(disk, settings.MinFreeGiB), Below(disk, settings.HoldFreeGiB))];
    }

    /// <summary>
    /// CARD-2639 D-2: same letter (any case) followed by <c>:\</c>. Not <see cref="Path.GetPathRoot(string)"/>,
    /// which answers "" for <c>C:\...</c> on Linux.
    /// </summary>
    private static bool IsOnDrive(string path, string root) =>
        path.Length >= 3 && char.ToUpperInvariant(path[0]) == char.ToUpperInvariant(root[0])
        && path[1] == ':' && path[2] == '\\';

    private static bool Below(RunnerHostDiskDto disk, int gib) =>
        AttentionService.IsWorkspaceDiskUnderFloor(disk.FreeBytes, disk.TotalBytes, gib);
}
