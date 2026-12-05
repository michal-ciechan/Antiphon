using System.Diagnostics;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Infrastructure.Agents.SessionRunner;

/// <summary>
/// CARD-0589 S4: the land verifier's build slot, taken from the local session runner's
/// <c>/build-slots</c> broker with the rules of <c>scripts/lib/build-slot.ps1</c> (D-6): poll in
/// FIFO order at the runner's retry hint, report a <c>BUILD SLOT waiting</c> line on each new reason
/// and once a minute, give up after <see cref="LandingSettings.BuildSlotWaitMinutes"/> (timeout), and
/// build unleased at <c>-maxcpucount:4</c> once the runner has not answered for
/// <see cref="LandingSettings.BuildSlotUnreachableGraceSeconds"/>. The holder is this server
/// process, so the runner reaps the lease if the server dies mid-verification.
/// CARD-1461 option C: once the runner has refused with the memory floor alone for
/// <see cref="LandingSettings.BuildSlotMemoryFloorFallbackMinutes"/> (default 0, off; a busy or
/// missed answer restarts that window), the verifier builds unleased at
/// <see cref="LandingSettings.BuildSlotMemoryFloorFallbackMaxCpuCount"/> with a
/// <c>reason=memory_floor_fallback</c> line logged at Warning. The timeout check stays first, so a
/// window at or above the wait never fires.
/// CARD-1470: the fallback cpu count is clamped to [1, <see cref="Environment.ProcessorCount"/>], and
/// every memory-floor refusal goes to the typed memory-wait callback and onto the hold
/// (<see cref="BuildSlotHold.MemoryWait"/>) so the land records the wait, not only the server log.
/// </summary>
public sealed class SessionRunnerBuildSlotGate(
    ISessionRunnerClient runner,
    TimeProvider time,
    IOptions<LandingSettings> settings,
    ILogger<SessionRunnerBuildSlotGate>? logger = null) : IBuildSlotGate
{
    public const int UnleasedMaxCpuCount = 4;
    private static readonly TimeSpan UnreachableRetry = TimeSpan.FromSeconds(5);

    public Task<BuildSlotHold> AcquireAsync(string label, Action<string> report, CancellationToken ct)
        => AcquireAsync(label, report, null, ct);

    public Task<BuildSlotHold> AcquireAsync(string label, Action<string> report, Action<BuildSlotMemoryWait>? memoryWait, CancellationToken ct)
        => AcquireAsync(label, report, memoryWait, forLanding: false, ct);

    public Task<BuildSlotHold> AcquireForLandingAsync(string label, Action<string> report, Action<BuildSlotMemoryWait>? memoryWait, CancellationToken ct)
        => AcquireAsync(label, report, memoryWait, forLanding: true, ct);

    private async Task<BuildSlotHold> AcquireAsync(string label, Action<string> report, Action<BuildSlotMemoryWait>? memoryWait,
        bool forLanding, CancellationToken ct)
    {
        var options = settings.Value;
        var wait = TimeSpan.FromMinutes(Math.Max(0, options.BuildSlotWaitMinutes));
        var grace = TimeSpan.FromSeconds(Math.Max(0, options.BuildSlotUnreachableGraceSeconds));
        var fallback = TimeSpan.FromMinutes(Math.Max(0, options.BuildSlotMemoryFloorFallbackMinutes));
        // A count of 0 would build with no -maxcpucount at all on a host already short of memory;
        // CARD-1470: and no fallback build may ask for more cpus than the host has.
        var fallbackCpuCount = ClampFallbackCpuCount(options.BuildSlotMemoryFloorFallbackMaxCpuCount);
        DateTime processStart;
        using (var self = Process.GetCurrentProcess())
            processStart = self.StartTime.ToUniversalTime();
        var request = new BuildSlotRequest(Environment.ProcessId, processStart, label) { ForLanding = forLanding };

        var started = time.GetTimestamp();
        TimeSpan? unreachableSince = null;
        // CARD-1461 D-3: elapsed at the last answer that was not a memory-floor refusal, zero at the start.
        var floorSince = TimeSpan.Zero;
        string? lastReason = null;
        var lastReported = TimeSpan.MinValue;
        var position = 0;
        // CARD-1470: total time from each memory-floor refusal to the next answer, and the last one.
        var memoryWaited = TimeSpan.Zero;
        var previousElapsed = TimeSpan.Zero;
        BuildSlotMemoryFloor? lastFloor = null;
        var refusedByFloor = false;
        BuildSlotMemoryWait? Memory(bool fallback = false) => lastFloor is { } f
            ? new(f.AvailableMb, f.FloorMb, memoryWaited, fallback, fallback ? fallbackCpuCount : 0)
            : null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var answer = await runner.AcquireBuildSlotAsync(request, ct);
            var elapsed = time.GetElapsedTime(started);
            // The previous answer's refusal: its time until this answer was spent waiting for memory.
            if (refusedByFloor)
                memoryWaited += elapsed - previousElapsed;
            previousElapsed = elapsed;
            refusedByFloor = answer?.Grant is null && answer?.MemoryFloor is not null;
            if (refusedByFloor)
                lastFloor = answer!.MemoryFloor;
            TimeSpan delay;
            if (answer?.Grant is { } grant)
            {
                if (grant.Unlimited)
                {
                    Report(report, $"BUILD SLOT unlimited maxcpucount={grant.MaxCpuCount}");
                    return new BuildSlotHold(BuildSlotHoldOutcome.Unlimited, null, grant.MaxCpuCount, elapsed, MemoryWait: Memory());
                }
                Report(report, $"BUILD SLOT granted lease={grant.LeaseId} waited={(int)elapsed.TotalSeconds}s maxcpucount={grant.MaxCpuCount}");
                return new BuildSlotHold(BuildSlotHoldOutcome.Granted, grant.LeaseId, grant.MaxCpuCount, elapsed,
                    GrantedTimestamp: time.GetTimestamp(), MemoryWait: Memory());
            }

            if (answer?.DiskRefusal is { } diskRefusal)
            {
                Report(report, $"BUILD SLOT refused waited={(int)elapsed.TotalSeconds}s {diskRefusal}");
                return new BuildSlotHold(BuildSlotHoldOutcome.DiskFloor, null, 0, elapsed, DiskRefusal: diskRefusal);
            }

            // Only a reachable refusal is subject to the wait deadline. A failed request gets
            // its full grace, including when its first answer arrives past that deadline.
            if ((answer?.Busy is not null || answer?.MemoryFloor is not null) && elapsed >= wait)
            {
                Report(report, $"BUILD SLOT timeout after {(int)wait.TotalMinutes}m position={position}");
                return new BuildSlotHold(BuildSlotHoldOutcome.Timeout, null, 0, elapsed, position, MemoryWait: Memory());
            }

            if (answer?.Busy is { } busy)
            {
                unreachableSince = null;
                floorSince = elapsed;
                position = busy.QueuePosition;
                delay = RetryAfter(busy.RetryAfterMs);
                if (lastReason != BuildSlotProblemTypes.Busy || elapsed - lastReported >= TimeSpan.FromMinutes(1))
                {
                    Report(report, $"BUILD SLOT waiting label={label} position={busy.QueuePosition} occupied={busy.Occupied}/{busy.Budget} elapsed={(int)elapsed.TotalMinutes}m");
                    (lastReason, lastReported) = (BuildSlotProblemTypes.Busy, elapsed);
                }
            }
            else if (answer?.MemoryFloor is { } floor)
            {
                unreachableSince = null;
                position = floor.QueuePosition;
                Observe(memoryWait, Memory()!);
                delay = RetryAfter(floor.RetryAfterMs);
                if (fallback > TimeSpan.Zero && elapsed - floorSince >= fallback)
                {
                    Warn(report, $"BUILD SLOT unleased reason=memory_floor_fallback available={floor.AvailableMb}MB floor={floor.FloorMb}MB waited={(int)elapsed.TotalSeconds}s maxcpucount={fallbackCpuCount}");
                    return new BuildSlotHold(BuildSlotHoldOutcome.Unleased, null, fallbackCpuCount, elapsed, floor.QueuePosition,
                        MemoryWait: Memory(fallback: true));
                }
                if (lastReason != BuildSlotProblemTypes.MemoryFloor || elapsed - lastReported >= TimeSpan.FromMinutes(1))
                {
                    Report(report, $"BUILD SLOT waiting label={label} reason=memory_floor available={floor.AvailableMb}MB floor={floor.FloorMb}MB position={floor.QueuePosition} elapsed={(int)elapsed.TotalMinutes}m");
                    (lastReason, lastReported) = (BuildSlotProblemTypes.MemoryFloor, elapsed);
                }
            }
            else
            {
                unreachableSince ??= elapsed;
                floorSince = elapsed;
                delay = UnreachableRetry;
                if (elapsed - unreachableSince >= grace)
                {
                    Report(report, $"BUILD SLOT unleased reason=runner_unreachable maxcpucount={UnleasedMaxCpuCount} last=no answer");
                    return new BuildSlotHold(BuildSlotHoldOutcome.Unleased, null, UnleasedMaxCpuCount, elapsed, MemoryWait: Memory());
                }
            }

            var remaining = unreachableSince is { } since ? grace - (elapsed - since) : wait - elapsed;
            await Task.Delay(delay < remaining ? delay : remaining, time, ct);
        }
    }

    public async Task ReleaseAsync(BuildSlotHold hold, Action<string> report, CancellationToken ct)
    {
        if (hold.Outcome != BuildSlotHoldOutcome.Granted || hold.LeaseId is not { } leaseId)
            return;
        var held = (int)time.GetElapsedTime(hold.GrantedTimestamp).TotalSeconds;
        bool released;
        try
        {
            released = await runner.ReleaseBuildSlotAsync(leaseId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Build slot lease {LeaseId} release failed", leaseId);
            released = false;
        }
        Report(report, released
            ? $"BUILD SLOT released lease={leaseId} held={held}s"
            : $"BUILD SLOT release failed lease={leaseId} held={held}s; the runner reaps it when this process exits");
    }

    /// <summary>CARD-1470: the fallback <c>-maxcpucount</c> is at least 1 and at most the host's logical cpu count.</summary>
    internal static int ClampFallbackCpuCount(int configured) =>
        Math.Clamp(configured, 1, Math.Max(1, Environment.ProcessorCount));

    private static void Observe(Action<BuildSlotMemoryWait>? memoryWait, BuildSlotMemoryWait wait)
    {
        try { memoryWait?.Invoke(wait); } catch (Exception) { /* Status only; never fails the build. */ }
    }

    private static TimeSpan RetryAfter(int retryAfterMs) =>
        TimeSpan.FromMilliseconds(Math.Clamp(retryAfterMs, 250, 60_000));

    private void Report(Action<string> report, string line)
    {
        logger?.LogInformation("{BuildSlotLine}", line);
        try { report(line); } catch (Exception) { /* Evidence only; never fails the build. */ }
    }

    /// <summary>The memory-floor fallback line: the one unbudgeted build an operator must be able to grep for.</summary>
    private void Warn(Action<string> report, string line)
    {
        logger?.LogWarning("{BuildSlotLine}", line);
        try { report(line); } catch (Exception) { /* Evidence only; never fails the build. */ }
    }
}
