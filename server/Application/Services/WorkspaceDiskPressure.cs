using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

public sealed class WorkspaceDiskPressure(HostStatsCache cache, IOptions<WorkspaceDiskAlarmSettings> options, TimeProvider time)
{
    internal const string AlertSource = WorkspaceDiskAlertObservation.AlertSource;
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
        Read(cache, options.Value, runnerId, time.GetUtcNow(), retainStaleHold);

    internal static Reading? Read(HostStatsCache cache, WorkspaceDiskAlarmSettings settings, string runnerId,
        DateTimeOffset now, bool retainStaleHold = false) =>
        ReadVolumes(cache, settings, runnerId, now, retainStaleHold)
            .OrderByDescending(reading => reading.Hold)
            .ThenByDescending(reading => reading.Emergency)
            .ThenByDescending(reading => reading.Warn)
            .ThenBy(reading => reading.Disk.FreeBytes)
            .FirstOrDefault();

    internal IEnumerable<WorkspaceDiskAlertVolume> WatchedVolumes()
    {
        var settings = options.Value;
        if (!settings.Enabled)
            yield break;
        foreach (var (runnerId, path) in settings.Runners)
        {
            if (!IsBoundedAlertVolume(runnerId, path))
                continue;
            yield return new(runnerId, path);
            if (settings.IncludeRootAndTemp && path != "/")
                yield return new(runnerId, "/");
            if (settings.IncludeRootAndTemp && path != "/tmp")
                yield return new(runnerId, "/tmp");
        }
    }

    internal IEnumerable<WorkspaceDiskAlertObservation> ReadAlertObservations(string runnerId)
    {
        var now = time.GetUtcNow();
        var volume = options.Value.Runners.GetValueOrDefault(runnerId);
        if (volume is null || !IsBoundedAlertVolume(runnerId, volume))
            yield break;

        foreach (var reading in ReadVolumes(cache, options.Value, runnerId, now, retainStaleHold: false))
        {
            if (reading.CapturedAt == DateTimeOffset.MinValue || reading.CapturedAt > now + TimeSpan.FromMinutes(1))
                continue;
            var disk = reading.Disk;
            // PostgreSQL timestamps have microsecond precision, even if the wire sample has 100 ns ticks.
            var capturedAt = reading.CapturedAt.UtcDateTime;
            capturedAt = capturedAt.AddTicks(-(capturedAt.Ticks % 10));
            var free = FormattableString.Invariant($"{disk.FreeBytes / (double)(1L << 30):0.#} GiB");
            var detail = $"{disk.Path} has {free} free. New task dispatch is {(reading.Hold ? "held" : "open")} on this runner.";
            var critical = (AttentionService.IsWorkspaceDiskLow(disk.FreeBytes, disk.TotalBytes, CriticalUsedPercent)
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
                var id = CrossingId(runnerId, disk.Path, severity, capturedAt);
                return new(AlertService.CreateAlert(raise, id, capturedAt), thresholds);
            }
        }
    }

    private static Guid CrossingId(string runnerId, string path, AlertSeverity severity, DateTime capturedAt)
    {
        // Validated volume components cannot contain NUL. Use the normalized UTC sample time
        // and numeric severity so process culture and configuration text cannot affect the ID.
        var name = FormattableString.Invariant($"antiphon:workspace-disk-crossing:v1\0{runnerId}\0{path}\0{(int)severity}\0{capturedAt.Ticks}");
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(name), hash);
        hash[6] = (byte)((hash[6] & 0x0f) | 0x80); // Name-based UUID version 8, network byte order.
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return new Guid(hash[..16], bigEndian: true);
    }

    private static IEnumerable<Reading> ReadVolumes(HostStatsCache cache, WorkspaceDiskAlarmSettings settings,
        string runnerId, DateTimeOffset now, bool retainStaleHold)
    {
        if (!settings.Enabled || !settings.Runners.TryGetValue(runnerId, out var volume) || !IsWatched(runnerId, volume))
            return [];

        var sample = cache.Latest(runnerId);
        var disks = retainStaleHold ? cache.LatestDisks(runnerId)
            : sample?.Snapshot.At is { } capturedAt && sample.Snapshot.Current?.Disks is { } current
                ? current.Where(HostStatsCache.IsValidDisk).Select(disk => new HostDiskStatsSample(disk, sample.ObservedAt, capturedAt))
                : [];
        return disks
            .Where(item => item.Disk.Path == volume || settings.IncludeRootAndTemp && item.Disk.Path is "/" or "/tmp")
            .Select(item =>
            {
                var warning = (AttentionService.IsWorkspaceDiskLow(item.Disk.FreeBytes, item.Disk.TotalBytes, settings.UsedPercent)
                    ? PercentageThreshold : 0) | (Below(item.Disk, settings.WarnFreeGiB) ? AbsoluteThreshold : 0);
                return new Reading(item.Disk, item.ObservedAt, warning != 0,
                    Below(item.Disk, settings.MinFreeGiB), Below(item.Disk, settings.HoldFreeGiB))
                {
                    CapturedAt = item.CapturedAt,
                    WarningThresholds = warning,
                };
            })
            .Where(reading => now - reading.ObservedAt <= TimeSpan.FromMinutes(settings.SampleFreshMinutes)
                || retainStaleHold && reading.Hold);
    }

    private static bool IsWatched(string runnerId, string volume) =>
        !RunnerRequestIntent.IsDesktopAlias(runnerId) && !string.IsNullOrWhiteSpace(volume);

    private static bool IsBoundedAlertVolume(string runnerId, string volume) =>
        IsWatched(runnerId, volume) && volume.StartsWith('/') && runnerId.Length <= WorkspaceDiskAlertState.RunnerIdMaxLength
        && volume.Length <= WorkspaceDiskAlertState.VolumePathMaxLength && !runnerId.Contains('\0') && !volume.Contains('\0');

    private static bool Below(RunnerHostDiskDto disk, int gib) =>
        AttentionService.IsWorkspaceDiskUnderFloor(disk.FreeBytes, disk.TotalBytes, gib);
}
