using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

public sealed class WorkspaceDiskPressure(HostStatsCache cache, IOptions<WorkspaceDiskAlarmSettings> options, TimeProvider time)
{
    internal const string AlertSource = "workspace-disk";
    internal const string AlertKeyPrefix = "workspace-disk-low:";
    private const int PercentageThreshold = 1;
    private const int AbsoluteThreshold = 2;
    private const int CriticalUsedPercent = 92;

    internal static bool IsRecoverableCriticalAlert(AlertSeverity severity, string source, string dedupKey) =>
        severity == AlertSeverity.Critical && source == AlertSource && dedupKey.StartsWith(AlertKeyPrefix, StringComparison.Ordinal);

    public sealed record Reading(RunnerHostDiskDto Disk, DateTimeOffset ObservedAt, bool Warn, bool Emergency, bool Hold)
    {
        internal DateTimeOffset CapturedAt { get; init; }
        internal int WarningThresholds { get; init; }
    }

    public Reading? Read(string runnerId, bool retainStaleHold = false) =>
        Read(cache, options.Value, runnerId, time.GetUtcNow(), out _, retainStaleHold);

    internal static Reading? Read(HostStatsCache cache, WorkspaceDiskAlarmSettings settings, string runnerId,
        DateTimeOffset now, out bool unreadable, bool retainStaleHold = false) =>
        ReadVolumes(cache, settings, runnerId, now, retainStaleHold, out unreadable)
            .OrderByDescending(reading => reading.Hold)
            .ThenByDescending(reading => reading.Emergency)
            .ThenByDescending(reading => reading.Warn)
            .ThenBy(reading => reading.Disk.FreeBytes)
            .FirstOrDefault();

    internal int CheckpointHoldGiB(string runnerId, string worktree)
    {
        var settings = options.Value;
        return settings.Enabled && settings.Runners.TryGetValue(runnerId, out var volume)
            && IsWatched(runnerId, volume) && worktree.StartsWith(volume.TrimEnd('/') + "/", StringComparison.Ordinal)
            ? settings.HoldFreeGiB : 0;
    }

    internal IEnumerable<WorkspaceDiskAlertVolume> WatchedVolumes()
    {
        var settings = options.Value;
        if (!settings.Enabled)
            yield break;
        foreach (var (runnerId, path) in settings.Runners)
        {
            if (!IsWatched(runnerId, path))
                continue;
            yield return new(runnerId, path);
            if (WorkspaceDiskAlarmSettings.IsDriveRoot(path))
                continue;
            if (settings.IncludeRootAndTemp && path != "/")
                yield return new(runnerId, "/");
            if (settings.IncludeRootAndTemp && path != "/tmp")
                yield return new(runnerId, "/tmp");
        }
    }

    internal IEnumerable<WorkspaceDiskAlertObservation> ReadAlertObservations(string runnerId, out bool unreadable)
    {
        var now = time.GetUtcNow();
        var readings = ReadVolumes(cache, options.Value, runnerId, now, retainStaleHold: false, out unreadable);
        return BuildAlertObservations(runnerId, now, readings);
    }

    private static IEnumerable<WorkspaceDiskAlertObservation> BuildAlertObservations(
        string runnerId, DateTimeOffset now, IEnumerable<Reading> readings)
    {
        foreach (var reading in readings)
        {
            if (reading.CapturedAt == DateTimeOffset.MinValue || reading.CapturedAt > now + TimeSpan.FromMinutes(1))
                continue;
            var disk = reading.Disk;
            // PostgreSQL timestamps have microsecond precision, even if the wire sample has 100 ns ticks.
            var capturedAt = reading.CapturedAt.UtcDateTime;
            capturedAt = capturedAt.AddTicks(-(capturedAt.Ticks % 10));
            var free = FormattableString.Invariant($"{disk.FreeBytes / (double)(1L << 30):0.#} GiB");
            var dispatch = !reading.Hold ? "open" : runnerId == RunnerPlatformWire.DesktopId ? "held for Worktree tasks" : "held";
            var detail = $"{disk.Path} has {free} free. New task dispatch is {dispatch} on this runner.";
            var critical = (!WorkspaceDiskAlarmSettings.IsDriveRoot(disk.Path)
                && AttentionService.IsWorkspaceDiskLow(disk.FreeBytes, disk.TotalBytes, CriticalUsedPercent)
                ? PercentageThreshold : 0) | (reading.Hold ? AbsoluteThreshold : 0);
            yield return new(new(runnerId, disk.Path), capturedAt,
            [
                Level(AlertSeverity.Warning, reading.WarningThresholds),
                Level(AlertSeverity.Error, reading.Emergency ? AbsoluteThreshold : 0),
                Level(AlertSeverity.Critical, critical),
            ]);

            WorkspaceDiskAlertLevel Level(AlertSeverity severity, int thresholds)
            {
                var raise = new AlertRaise(severity, AlertSource, $"Runner {runnerId} disk space is low",
                    detail, $"{AlertKeyPrefix}{runnerId}:{disk.Path}:{severity}");
                return new(AlertService.CreateAlert(raise, Guid.NewGuid(), capturedAt), thresholds);
            }
        }
    }

    private static IEnumerable<Reading> ReadVolumes(HostStatsCache cache, WorkspaceDiskAlarmSettings settings,
        string runnerId, DateTimeOffset now, bool retainStaleHold, out bool unreadable)
    {
        unreadable = false;
        if (!settings.Enabled || !settings.Runners.TryGetValue(runnerId, out var volume) || !IsWatched(runnerId, volume))
            return [];

        var drive = WorkspaceDiskAlarmSettings.IsDriveRoot(volume);
        var sample = cache.Latest(runnerId, out var attempted);
        var freshFor = TimeSpan.FromMinutes(settings.SampleFreshMinutes);
        if (drive)
        {
            // Paths on a drive measure the same volume. A missing path must never prolong a hold.
            var lowest = sample?.Snapshot.Current?.Disks?.Where(HostStatsCache.IsValidDisk)
                .Where(disk => disk.Path.StartsWith(volume, StringComparison.OrdinalIgnoreCase))
                .MinBy(disk => disk.FreeBytes);
            if (sample is null || now - sample.ObservedAt > freshFor || lowest is null)
            {
                unreadable = attempted;
                return [];
            }
            return [ReadingFor(lowest with { Path = volume }, sample.ObservedAt)];
        }

        var disks = retainStaleHold ? cache.LatestDisks(runnerId)
            : sample?.Snapshot.Current?.Disks?.Where(HostStatsCache.IsValidDisk)
                .Select(disk => new HostDiskStatsSample(disk, sample.ObservedAt)).ToArray() ?? [];
        return disks
            .Where(item => item.Disk.Path == volume || settings.IncludeRootAndTemp && item.Disk.Path is "/" or "/tmp")
            .Select(item => ReadingFor(item.Disk, item.ObservedAt))
            .Where(reading => now - reading.ObservedAt <= freshFor || retainStaleHold && reading.Hold);

        Reading ReadingFor(RunnerHostDiskDto disk, DateTimeOffset observedAt)
        {
            var warning = (!drive && AttentionService.IsWorkspaceDiskLow(disk.FreeBytes, disk.TotalBytes, settings.UsedPercent)
                ? PercentageThreshold : 0) | (Below(disk, settings.WarnFreeGiB) ? AbsoluteThreshold : 0);
            return new Reading(disk, observedAt, warning != 0,
                Below(disk, settings.MinFreeGiB), Below(disk, settings.HoldFreeGiB))
            {
                CapturedAt = sample?.Snapshot.At ?? default,
                WarningThresholds = warning,
            };
        }
    }

    private static bool IsWatched(string runnerId, string volume) =>
        !WorkspaceDiskAlarmSettings.IsNonCanonicalDesktopKey(runnerId) && !string.IsNullOrWhiteSpace(volume);

    private static bool Below(RunnerHostDiskDto disk, int gib) =>
        AttentionService.IsWorkspaceDiskUnderFloor(disk.FreeBytes, disk.TotalBytes, gib);
}
