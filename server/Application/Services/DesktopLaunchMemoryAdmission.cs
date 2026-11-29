using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-1478. Snapshot backpressure for a new desktop worker. The floor reads physical
/// <see cref="RunnerHostCurrentDto.MemoryAvailableBytes"/> from fresh desktop evidence.
/// Windows swap fields are commit charge and limit, not available memory. A hold is not a
/// reservation and never stops a process that is already running.
/// </summary>
public sealed class DesktopLaunchMemoryAdmission(
    HostStatsCache cache, HostStatsSettings stats, TimeProvider time, IRunnerHostPollClient? desktop = null)
{
    private const int RefreshTimeoutMs = 1000;

    /// <summary>
    /// A cached hold gets one direct read before deciding. A successful admission can carry
    /// its observation to the spawn check without updating the periodic host stats cache.
    /// </summary>
    internal async Task<(string? HoldDetail, HostStatsSample? Sample)> CheckAsync(
        int floorMb, HostStatsSample? priorAdmission, CancellationToken ct)
    {
        if (floorMb <= 0)
            return (null, null);

        var sample = cache.Latest(RunnerPlatformWire.DesktopId);
        if (priorAdmission is not null && (sample is null || priorAdmission.Snapshot.At >= sample.Snapshot.At))
            sample = priorAdmission;
        var hold = Describe(floorMb, sample, time.GetUtcNow(), stats.StaleAfterMs);
        if (hold is null || desktop is null)
            return (hold, sample);

        using var deadline = new CancellationTokenSource(
            TimeSpan.FromMilliseconds(Math.Min(RefreshTimeoutMs, stats.RequestTimeoutMs)), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        RunnerHostPollResult<RunnerHostStatsDto> result;
        try
        {
            result = await desktop.PollHostStatsAsync(linked.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is (OperationCanceledException or HttpRequestException or IOException or JsonException or NotSupportedException))
        {
            return (hold, sample);
        }
        if (result.Status != RunnerHostPollStatus.Received
            || result.Value is not { At: { } sampledAt, Current: not null } refreshed
            || sample?.Snapshot.At >= sampledAt)
            return (hold, sample);

        var now = time.GetUtcNow();
        var observation = new HostStatsSample(refreshed, sampledAt < now ? sampledAt : now);
        return (Describe(floorMb, observation, now, stats.StaleAfterMs), observation);
    }

    internal static string? Describe(int floorMb, HostStatsSample? sample, DateTimeOffset now, int staleAfterMs)
    {
        if (floorMb <= 0)
            return null;
        if (sample is null)
            return DispatchHoldDetails.DesktopLaunchMemory("unknown", null, null, floorMb);

        var fresh = now - sample.ObservedAt <= TimeSpan.FromMilliseconds(staleAfterMs);
        if (!fresh)
            return DispatchHoldDetails.DesktopLaunchMemory("stale", sample.ObservedAt, null, floorMb);

        var available = AvailableMb(sample.Snapshot.Current?.MemoryAvailableBytes);
        if (available is null)
            return DispatchHoldDetails.DesktopLaunchMemory("fresh", sample.ObservedAt, null, floorMb);
        if (available.Value >= floorMb)
            return null;
        return DispatchHoldDetails.DesktopLaunchMemory("fresh", sample.ObservedAt, available, floorMb);
    }

    /// <summary>Whole mebibytes. Null and negative byte counts are unknown, never zero.</summary>
    private static long? AvailableMb(long? bytes) =>
        bytes is not long value || value < 0 ? null : value / (1024L * 1024L);
}
