using Antiphon.Server.Application.Settings;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

public sealed class WorkspaceDiskPressure(HostStatsCache cache, IOptions<WorkspaceDiskAlarmSettings> options, TimeProvider time)
{
    public sealed record Reading(RunnerHostDiskDto Disk, DateTimeOffset ObservedAt, bool Warn, bool Emergency, bool Hold);

    public Reading? Read(string runnerId, bool retainStaleHold = false) =>
        Read(cache, options.Value, runnerId, time.GetUtcNow(), retainStaleHold);

    internal static Reading? Read(HostStatsCache cache, WorkspaceDiskAlarmSettings settings, string runnerId,
        DateTimeOffset now, bool retainStaleHold = false)
    {
        if (!settings.Enabled || !settings.Runners.TryGetValue(runnerId, out var volume)
            || RunnerRequestIntent.IsDesktopAlias(runnerId) || string.IsNullOrWhiteSpace(volume)
            || cache.Latest(runnerId) is not { } sample)
            return null;
        var fresh = now - sample.ObservedAt <= TimeSpan.FromMinutes(settings.SampleFreshMinutes);
        if (!fresh && !retainStaleHold)
            return null;
        return sample.Snapshot.Current?.Disks?
            .Where(disk => (disk.Path == volume || settings.IncludeRootAndTemp && disk.Path is "/" or "/tmp")
                && disk.TotalBytes > 0 && disk.FreeBytes >= 0 && disk.FreeBytes <= disk.TotalBytes)
            .Select(disk => new Reading(disk, sample.ObservedAt,
                AttentionService.IsWorkspaceDiskLow(disk.FreeBytes, disk.TotalBytes, settings.UsedPercent)
                    || Below(disk, settings.WarnFreeGiB),
                Below(disk, settings.MinFreeGiB), Below(disk, settings.HoldFreeGiB)))
            .Where(reading => fresh || reading.Hold)
            .OrderByDescending(reading => reading.Hold)
            .ThenByDescending(reading => reading.Emergency)
            .ThenByDescending(reading => reading.Warn)
            .ThenBy(reading => reading.Disk.FreeBytes)
            .FirstOrDefault();
    }

    private static bool Below(RunnerHostDiskDto disk, int gib) =>
        AttentionService.IsWorkspaceDiskUnderFloor(disk.FreeBytes, disk.TotalBytes, gib);
}
