namespace Antiphon.LandGraphAudit;

/// <summary>
/// One MSBuild pass is the timed unit. The audit runs two passes plus a canary copy.
/// A single 120s wait around that sum refused rc qualification 28bbb58e after the
/// first pass had already printed its not-built lines. Timeouts still refuse (exit 2).
/// </summary>
internal static class EvaluationBudget
{
    // server2 Linux, task 359ea86b, load 55-68, 2026-12-25: one loaded pass measured 43.7 s.
    // That observation is the p95, 43700 ms. TwiceSeconds(43700) is 88 s.
    // The 2026-10-29 sample at 8004259c (nearest-rank p95 22328 ms, 45 s) is the prior budget.
    public const int MeasuredLoadedPassP95Milliseconds = 43700;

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

    // This clock does not follow MeasuredLoadedPassP95Milliseconds.
    // 2026-12-25: one Linux copy stopped at 79.0 s of the 77 s budget.
    // That single observation is the p95, 79000 ms. TwiceSeconds(79000) is 158 s.
    // PROVISIONAL (n=1). The 2026-11-26 sample (task 9695a5d3, nearest-rank p95 38305 ms, 77 s)
    // is the prior budget. The 2026-11-19 sample at 42d7af1f gave the 8 s budget before that.
    public const int MeasuredLinuxCopyP95Milliseconds = 79000;

    public const int WindowsCopyMeasurementMultiplier = 30;

    // Run 28bbb58e finished one pass inside the old combined ceiling and then refused.
    // Windows pass floor. HP-Laptop on 2026-12-28 measured one pass at 113.8 s and 119.1 s
    // and was refused once with exit 2 against the old 120 s floor. Twice that larger sample is 240 s.
    // server2 Linux, task 13415dc5, SHA 1bc573c957d7ce666549bf60342ee89a8ccd44d7, measured
    // pass 1 at 38.3 s and pass 2 at 28.3 s inside the 88 s Linux budget, so this floor stays Windows-only.
    public const int WindowsPassFloorSeconds = 240;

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
