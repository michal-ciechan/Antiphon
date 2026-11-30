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

    // The dispatcher checks candidates serially. Both checks share this state for the pass.
    internal sealed class Pass
    {
        public bool RefreshAttempted { get; set; }
        public HostStatsSample? DirectSample { get; set; }
    }

    /// <summary>
    /// The first cached hold in a pass can spend up to one second on a direct read.
    /// The pass shares that observation without updating the periodic host stats cache.
    /// </summary>
    internal async Task<(string? HoldDetail, HostStatsSample? Sample)> CheckAsync(
        int floorMb, HostStatsSample? priorAdmission, Pass pass, CancellationToken ct)
    {
        if (floorMb <= 0)
            return (null, null);

        var sample = LatestCached(priorAdmission);
        var decision = Decide(floorMb, sample, pass.DirectSample);
        if (decision.HoldDetail is null || desktop is null || pass.RefreshAttempted)
            return decision;

        pass.RefreshAttempted = true;
        pass.DirectSample = await RefreshAsync(desktop, sample?.Snapshot.At, ct);
        return Decide(floorMb, LatestCached(sample), pass.DirectSample);
    }

    private HostStatsSample? LatestCached(HostStatsSample? previous)
    {
        var latest = cache.Latest(RunnerPlatformWire.DesktopId);
        return previous is not null && (latest is null || previous.Snapshot.At > latest.Snapshot.At)
            ? previous
            : latest;
    }

    private async Task<HostStatsSample?> RefreshAsync(
        IRunnerHostPollClient client, DateTimeOffset? previousSampleAt, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(
            TimeSpan.FromMilliseconds(Math.Min(RefreshTimeoutMs, stats.RequestTimeoutMs)), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        RunnerHostPollResult<RunnerHostStatsDto> result;
        try
        {
            result = await client.PollHostStatsAsync(linked.Token).WaitAsync(linked.Token);
            linked.Token.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is (OperationCanceledException or HttpRequestException or IOException or JsonException or NotSupportedException))
        {
            return null;
        }
        if (result.Status != RunnerHostPollStatus.Received
            || result.Value is not { At: { } sampledAt, Current: not null } refreshed
            || previousSampleAt >= sampledAt)
            return null;

        var now = time.GetUtcNow();
        return new HostStatsSample(refreshed, sampledAt < now ? sampledAt : now);
    }

    private (string? HoldDetail, HostStatsSample? Sample) Decide(
        int floorMb, HostStatsSample? cached, HostStatsSample? direct)
    {
        var now = time.GetUtcNow();
        if (direct is not null && !(cached?.Snapshot.At >= direct.Snapshot.At))
            return (Describe(floorMb, direct, now, stats.StaleAfterMs), direct);

        var hold = Describe(floorMb, cached, now, stats.StaleAfterMs);
        // A newer cached sample can veto an in-flight direct reply. While both are
        // fresh, enforce the floor against both observations.
        if (hold is null && direct is not null && cached?.Snapshot.At > direct.Snapshot.At
            && IsFresh(direct, now, stats.StaleAfterMs))
            hold = Describe(floorMb, direct, now, stats.StaleAfterMs);
        return (hold, cached);
    }

    internal static string? Describe(int floorMb, HostStatsSample? sample, DateTimeOffset now, int staleAfterMs)
    {
        if (floorMb <= 0)
            return null;
        if (sample is null)
            return DispatchHoldDetails.DesktopLaunchMemory("unknown", null, null, floorMb);

        if (!IsFresh(sample, now, staleAfterMs))
            return DispatchHoldDetails.DesktopLaunchMemory("stale", sample.ObservedAt, null, floorMb);

        var available = AvailableMb(sample.Snapshot.Current?.MemoryAvailableBytes);
        if (available is null)
            return DispatchHoldDetails.DesktopLaunchMemory("fresh", sample.ObservedAt, null, floorMb);
        if (available.Value >= floorMb)
            return null;
        return DispatchHoldDetails.DesktopLaunchMemory("fresh", sample.ObservedAt, available, floorMb);
    }

    private static bool IsFresh(HostStatsSample sample, DateTimeOffset now, int staleAfterMs) =>
        now - sample.ObservedAt <= TimeSpan.FromMilliseconds(staleAfterMs);

    /// <summary>Whole mebibytes. Null and negative byte counts are unknown, never zero.</summary>
    private static long? AvailableMb(long? bytes) =>
        bytes is not long value || value < 0 ? null : value / (1024L * 1024L);
}
