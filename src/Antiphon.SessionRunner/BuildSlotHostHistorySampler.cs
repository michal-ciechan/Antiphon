using System.Globalization;
using Microsoft.Extensions.Options;

namespace Antiphon.SessionRunner;

internal sealed class BuildSlotHostHistorySampler(
    BuildSlotHistory history, IOptions<BuildSlotSettings> settings, TimeProvider time) : BackgroundService
{
    private readonly IHostStatsProbe _host = new SystemHostStatsProbe(new());
    private readonly BuildSlotDiskActivity _disk = new(settings.Value.HistoryDiskMount, time,
        hostDevice: settings.Value.HistoryDiskDevice);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        do
        {
            var at = time.GetUtcNow();
            var sample = _host.Read();
            var (device, busy) = _disk.Read();
            history.Sample(new(at, sample?.Load1, sample?.CpuPercent,
                sample?.MemoryAvailableBytes / (1024 * 1024), busy, device));
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

/// <summary>Linux I/O milliseconds for the block device backing the configured mount.</summary>
internal sealed class BuildSlotDiskActivity(string? mount, TimeProvider time, Func<string, IEnumerable<string>>? read = null,
    string? hostDevice = null)
{
    private readonly Func<string, IEnumerable<string>> _read = read ?? File.ReadLines;
    private (string Device, long BusyMs, long Tick)? _previous;

    internal (string? Device, double? BusyPercent) Read()
    {
        var current = ReadCounter();
        var previous = _previous;
        _previous = current;
        if (current is not { } sample)
            return (null, null);
        if (previous is not { } old || old.Device != sample.Device || old.BusyMs > sample.BusyMs)
            return (sample.Device, null);

        var elapsed = time.GetElapsedTime(old.Tick, sample.Tick).TotalMilliseconds;
        return (sample.Device, elapsed > 0 ? Math.Min(100, 100d * (sample.BusyMs - old.BusyMs) / elapsed) : null);
    }

    private (string Device, long BusyMs, long Tick)? ReadCounter()
    {
        try
        {
            var deviceId = hostDevice;
            if (string.IsNullOrWhiteSpace(deviceId) && !string.IsNullOrWhiteSpace(mount))
                deviceId = _read("/proc/self/mountinfo")
                    .Select(SplitFields).FirstOrDefault(fields => fields.Length >= 5 && fields[4] == mount)?[2];
            if (string.IsNullOrWhiteSpace(deviceId))
                return null;

            foreach (var line in _read("/proc/diskstats"))
            {
                var fields = SplitFields(line);
                if (fields.Length >= 14 && fields[0] + ":" + fields[1] == deviceId
                    && long.TryParse(fields[12], NumberStyles.None, CultureInfo.InvariantCulture, out var busyMs))
                    return (fields[2], busyMs, time.GetTimestamp());
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Host metrics are optional. Leave a gap if this mount has no readable block counters.
        }

        return null;
    }

    private static string[] SplitFields(string line) => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
}
