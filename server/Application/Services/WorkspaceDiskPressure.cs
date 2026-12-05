using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

public sealed class WorkspaceDiskPressure(HostStatsCache cache, IOptions<WorkspaceDiskAlarmSettings> options, TimeProvider time)
{
    internal const string AlertSource = "workspace-disk";
    internal const string AlertKeyPrefix = "workspace-disk-low:";
    private const int CriticalUsedPercent = 92;

    internal static bool IsRecoverableCriticalAlert(AlertSeverity severity, string source, string dedupKey) =>
        severity == AlertSeverity.Critical && source == AlertSource && dedupKey.StartsWith(AlertKeyPrefix, StringComparison.Ordinal);

    public sealed record Reading(RunnerHostDiskDto Disk, DateTimeOffset ObservedAt, bool Warn, bool Emergency, bool Hold)
    {
        internal bool WarningPercent { get; init; }
        internal bool CriticalPercent { get; init; }
    }

    public Reading? Read(string runnerId, bool retainStaleHold = false) =>
        Read(cache, options.Value, runnerId, time.GetUtcNow(), retainStaleHold);

    public RunnerDiskFloor? AdmissionRefusal(string? runnerId)
    {
        var settings = options.Value;
        if (!settings.Enabled || settings.HoldFreeGiB == 0)
            return null;

        var id = RunnerRequestIntent.DisplayRunnerId(RunnerRequestIntent.CanonicalRunnerId(runnerId));
        var (snapshot, _, disks, _) = cache.ReadAdmissionDisks(id, time.GetUtcNow());
        var published = snapshot?.AdmissionVolumes;
        var lowest = disks
            .Where(sample => (published?.Contains(sample.Disk.Path, StringComparer.Ordinal)
                    ?? LegacyVolume(settings, id, sample.Disk.Path))
                && RunnerDiskFloor.IsBelow(sample.Disk.FreeBytes, sample.Disk.TotalBytes, settings.HoldFreeGiB))
            .MinBy(sample => sample.Disk.FreeBytes);
        return lowest is null ? null : new RunnerDiskFloor(id, lowest.Disk.FreeBytes, settings.HoldFreeGiB);
    }

    internal string? AdmissionTelemetryWarning(string runnerId)
    {
        var settings = options.Value;
        if (!settings.Enabled || settings.HoldFreeGiB == 0)
            return null;

        var (snapshot, failure, disks, knownPaths) = cache.ReadAdmissionDisks(runnerId, time.GetUtcNow());
        var paths = snapshot?.AdmissionVolumes;
        if (paths is null && !RunnerRequestIntent.IsDesktopAlias(runnerId)
            && settings.Runners.TryGetValue(runnerId, out var root) && !string.IsNullOrWhiteSpace(root))
            paths = [root, .. knownPaths.Where(path => path != root && LegacyVolume(settings, runnerId, path))];
        if (failure is not null && (RunnerRequestIntent.IsDesktopAlias(runnerId) || paths is { Count: > 0 }))
            return $"probe status: {failure}";
        if (paths is not { Count: > 0 })
            return null;

        var missing = paths.Where(path => !disks.Any(sample => string.Equals(sample.Disk.Path, path, StringComparison.Ordinal))).ToArray();
        return missing.Length == 0 ? null : $"missing or stale readings for {string.Join(", ", missing)}";
    }

    internal IEnumerable<Reading> ReadAlertVolumes(string id)
    {
        var settings = options.Value;
        if (!settings.Enabled || cache.Latest(id) is not { } sample
            || time.GetUtcNow() - sample.ObservedAt > TimeSpan.FromMinutes(settings.SampleFreshMinutes)
            || sample.Snapshot.Current?.Disks is not { } disks)
            return [];

        var published = sample.Snapshot.AdmissionVolumes;
        return disks.Where(disk => HostStatsCache.IsValidDisk(disk)
                && (LegacyVolume(settings, id, disk.Path) || published?.Contains(disk.Path, StringComparer.Ordinal) == true))
            .Select(disk => Classify(settings, disk, sample.ObservedAt));
    }

    internal static Reading? Read(HostStatsCache cache, WorkspaceDiskAlarmSettings settings, string runnerId,
        DateTimeOffset now, bool retainStaleHold = false) =>
        ReadVolumes(cache, settings, runnerId, now, retainStaleHold)
            .OrderByDescending(reading => retainStaleHold && reading.Hold)
            .ThenByDescending(reading => reading.Emergency)
            .ThenByDescending(reading => reading.Warn)
            .ThenBy(reading => reading.Disk.FreeBytes)
            .FirstOrDefault();

    private static IEnumerable<Reading> ReadVolumes(HostStatsCache cache, WorkspaceDiskAlarmSettings settings,
        string runnerId, DateTimeOffset now, bool retainStaleHold)
    {
        if (!settings.Enabled || RunnerRequestIntent.IsDesktopAlias(runnerId) || !settings.Runners.ContainsKey(runnerId))
            return [];
        var sample = cache.Latest(runnerId);
        var disks = retainStaleHold ? cache.LatestDisks(runnerId)
            : sample?.Snapshot.Current?.Disks?.Where(HostStatsCache.IsValidDisk)
                .Select(disk => new HostDiskStatsSample(disk, sample.ObservedAt)).ToArray() ?? [];
        return disks
            .Where(item => LegacyVolume(settings, runnerId, item.Disk.Path))
            .Select(item => Classify(settings, item.Disk, item.ObservedAt))
            .Where(reading => now - reading.ObservedAt <= TimeSpan.FromMinutes(settings.SampleFreshMinutes)
                || retainStaleHold && reading.Hold);
    }

    private static bool LegacyVolume(WorkspaceDiskAlarmSettings settings, string id, string path) =>
        !RunnerRequestIntent.IsDesktopAlias(id) && settings.Runners.TryGetValue(id, out var root)
        && !string.IsNullOrWhiteSpace(root)
        && (path == root || settings.IncludeRootAndTemp && path is "/" or "/tmp");

    private static Reading Classify(WorkspaceDiskAlarmSettings settings, RunnerHostDiskDto disk, DateTimeOffset observedAt)
    {
        var warning = AttentionService.IsWorkspaceDiskLow(disk.FreeBytes, disk.TotalBytes, settings.UsedPercent);
        return new Reading(disk, observedAt,
            warning || Below(disk, settings.WarnFreeGiB),
            Below(disk, settings.MinFreeGiB), Below(disk, settings.HoldFreeGiB))
        {
            WarningPercent = warning,
            CriticalPercent = AttentionService.IsWorkspaceDiskLow(disk.FreeBytes, disk.TotalBytes, CriticalUsedPercent),
        };
    }

    private static bool Below(RunnerHostDiskDto disk, int gib) =>
        RunnerDiskFloor.IsBelow(disk.FreeBytes, disk.TotalBytes, gib);
}
