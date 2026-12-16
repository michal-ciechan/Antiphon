namespace Antiphon.LandGraphAudit;

/// <summary>
/// One MSBuild pass is the timed unit. The audit runs two passes plus a canary copy.
/// A single 120s wait around that sum refused rc qualification 28bbb58e after the
/// first pass had already printed its not-built lines. Timeouts still refuse (exit 2).
/// </summary>
internal static class EvaluationBudget
{
    // server2 Linux, 24 CPUs, HEAD 8004259c, Antiphon.sln, 2026-10-29.
    // Unloaded wall ms: 31730, 29499, 26271.
    // Wall ms with 8 CPU burners: 26551, 34593, 34761 (nearest-rank p95 34761, 2x = 70s).
    // Loaded time to the first not-built line (expression scan + pass 1): 11848, 19267, 22328.
    // Nearest-rank p95 for n=3 is rank ceil(0.95*n)=3, so 22328. Twice that is 45s.
    // Loaded time after that line (copy + pass 2): 14703, 12433, 15326.
    public const int MeasuredLoadedPassP95Milliseconds = 22328;

    // Plain byte copy of this tree on server2, 2026-10-29. Three samples of the
    // tracked set (9138 paths, 182462478 bytes): 1957, 2253, 2249 ms. Userspace
    // read/write, so this is slower than File.Copy. Nearest-rank p95 for n=3 is
    // rank 3, so 2253. This sample stays the Windows multiplier base.
    // PROVISIONAL calibration from three native Windows CanaryRepository.Create runs,
    // DESKTOP-KTLKPIF, 2026-10-29, task 0a72f317, tool SHA-256
    // 5EBF83ADDF00F41391AC6AD5C19EF19FA754BE215F70A06560E3922817C853BB:
    // 33515.1436, 25745.3282, 25641.6397 ms. Nearest-rank p95 is 33515.1436 ms.
    // Ceiling(2 * p95 / 2253) = 30; the resulting 68s budget rounds up twice
    // the measured native copy. The old multiplier 5 (12s) timed out on this tree.
    // Re-measure on the next native qualification; see docs/orchestration-loop.md.
    public const int MeasuredCopyP95Milliseconds = 2253;

    // server2 Linux, 24 CPUs, Antiphon.sln at 77ba2e55, 2026-11-26 (Debug task 9695a5d3).
    // Timed CanaryRepository.Create inside the audit with a 90 s diagnostic copy deadline.
    // Start load ranged from 19.62 to 68.19. Of 21 samples, 20 finished and one exceeded 90 s.
    // With that timeout ranked above all completions, nearest-rank p95 is rank 20: 38305 ms.
    // TwiceSeconds(38305) is 77 s. The 2026-11-19 sample at 42d7af1f gave the prior 8 s budget.
    public const int MeasuredLinuxCopyP95Milliseconds = 38305;

    public const int WindowsCopyMeasurementMultiplier = 30;

    // CARD-2521: native Windows pass durations, DESKTOP-KTLKPIF, codex 0.177.4 measurement Custom 35b464f4,
    // 2026-12-15, three --check runs at 2ef1590d2 (two passes each) under desktop load:
    // 53.3, 72.6, 78.2, 96.7, 107.6, 107.8 s. Nearest-rank p95 for n=6 is rank 6, so 107.8 s.
    // The former 120 s floor (qualification 28bbb58e) left 10% headroom at the worst sample.
    public const int MeasuredWindowsPassP95Milliseconds = 107800;

    // Run 28bbb58e finished one pass inside the old combined ceiling and then refused.
    // Windows keeps that 120s as a per-pass floor until a Windows pass duration is recorded.
    public const int WindowsPassFloorSeconds = 120;

    public const int Passes = 2;

    // SDK discovery sits outside the phase clocks. The process ceiling has to outlive them.
    public const int StartupGraceSeconds = 60;

    public static int PassSeconds(int measuredPassP95Milliseconds, bool windows)
    {
        var twice = TwiceSeconds(measuredPassP95Milliseconds);
        return windows ? Math.Max(twice, WindowsPassFloorSeconds) : twice;
    }

    public static int CopySeconds(int measuredCopyP95Milliseconds, bool windows)
    {
        if (!windows) return TwiceSeconds(measuredCopyP95Milliseconds);
        if (measuredCopyP95Milliseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(measuredCopyP95Milliseconds));
        var scaled = (int)(((long)measuredCopyP95Milliseconds * WindowsCopyMeasurementMultiplier + 999) / 1000);
        return Math.Max(1, scaled);
    }

    public static int TotalSeconds(int passSeconds, int passes, int copySeconds)
    {
        if (passes < 1) throw new ArgumentOutOfRangeException(nameof(passes));
        if (passSeconds < 1 || copySeconds < 1) throw new ArgumentOutOfRangeException(nameof(passSeconds));
        return passSeconds * passes + copySeconds;
    }

    public static int HostCopyP95Milliseconds =>
        OperatingSystem.IsWindows() ? MeasuredCopyP95Milliseconds : MeasuredLinuxCopyP95Milliseconds;

    public static int ToolCeilingSeconds =>
        TotalSeconds(
            PassSeconds(MeasuredLoadedPassP95Milliseconds, OperatingSystem.IsWindows()),
            Passes,
            CopySeconds(HostCopyP95Milliseconds, OperatingSystem.IsWindows())) + StartupGraceSeconds;

    public static TimeSpan PassTimeout => TimeSpan.FromSeconds(
        PassSeconds(MeasuredLoadedPassP95Milliseconds, OperatingSystem.IsWindows()));

    public static TimeSpan CopyTimeout => TimeSpan.FromSeconds(
        CopySeconds(HostCopyP95Milliseconds, OperatingSystem.IsWindows()));

    private static int TwiceSeconds(int measuredP95Milliseconds)
    {
        if (measuredP95Milliseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(measuredP95Milliseconds));
        var seconds = (int)(((long)measuredP95Milliseconds * 2 + 999) / 1000);
        return Math.Max(1, seconds);
    }
}
