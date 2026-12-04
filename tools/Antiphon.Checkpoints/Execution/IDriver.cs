using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.Checkpoints;

public interface IPlatform
{
    bool IsWindows { get; }
}

public sealed class RuntimePlatform : IPlatform
{
    public bool IsWindows => OperatingSystem.IsWindows();
}

public sealed record DriverRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    string? LogPath = null,
    Action<string>? OnOutput = null,
    IReadOnlyDictionary<string, string>? Environment = null)
{
    // Stamps of files outside the build's write roots, taken before the build slot; the build stamps the others inside it.
    public BuildConfinement.Ledger? Ledger { get; init; }
    internal bool HeadSource { get; init; }
    internal CleanProjectBuild? CleanProject { get; init; }
    internal CheckpointCleanupContext? OutputContext { get; init; }
    internal int GraphEvaluationParallelism { get; init; } = 1;
    // A non-null result refuses the already prepared request before the build child starts.
    internal Func<CancellationToken, Task<DriverResult?>>? BeforeBuildStart { get; init; }
    internal CheckpointBuildObservation.Attempt? BuildObservation { get; init; }

    // Inherited environment names starting with one of these (ignoring case) are removed before Environment is applied.
    public IReadOnlyList<string> ClearedEnvironmentPrefixes { get; init; } = [];
}

public sealed record DriverResult(int ExitCode, string Stdout, string Stderr, bool Killed = false, bool TimedOut = false)
{
    // Set only by a driver that observed the child exit and its redirected output close (CARD-1242).
    public DateTimeOffset? Exited { get; init; }
    internal bool CacheTransitionRefused { get; init; }
}

public interface IDriver
{
    Task<DriverResult> RunAsync(DriverRequest request, CancellationToken cancellationToken);

    void Kill(bool entireProcessTree);
}

// A driver that confines real builds lets the scheduler stamp files outside the write roots before it
// takes the build slot, re-check them once it is granted and verify them after release (CARD-1241).
public interface IConfinedDriver : IDriver
{
    BuildConfinement.LedgerCapture CaptureLedger(DriverRequest request);
}
