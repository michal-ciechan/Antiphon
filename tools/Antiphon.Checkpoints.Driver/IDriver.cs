using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.Checkpoints;

// The seam through which the checkpoint tool starts its dotnet build and run children: every row's build and
// test run, the grouped producer build, and the baseline comparer's git and dotnet children. The tool's real
// driver (ProcessDriver) confines and launches them, including the msbuild project-graph evaluation it runs
// before a confined build, so a fake IDriver replaces all of those processes.
public interface IDriver
{
    Task<DriverResult> RunAsync(DriverRequest request, CancellationToken cancellationToken);

    void Kill(bool entireProcessTree);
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
    public IBuildLedger? Ledger { get; init; }
    internal IReadOnlyDictionary<string, (long Length, string Sha256)>? VerifiedOutputs { get; init; }
    internal bool StrictAdmission { get; init; }
    internal bool HeadSource { get; init; }
    internal CheckpointCleanupContext? OutputContext { get; init; }
    internal int GraphEvaluationParallelism { get; init; } = 1;
    // A non-null result refuses the already prepared request before the build child starts.
    internal Func<CancellationToken, Task<DriverResult?>>? BeforeBuildStart { get; init; }
    internal IBuildLaunchObservation? BuildObservation { get; init; }

    // Inherited environment names starting with one of these (ignoring case) are removed before Environment is applied.
    public IReadOnlyList<string> ClearedEnvironmentPrefixes { get; init; } = [];
}

public sealed record DriverResult(int ExitCode, string Stdout, string Stderr, bool Killed = false, bool TimedOut = false)
{
    // Set only by a driver that observed the child exit and its redirected output close (CARD-1242).
    public DateTimeOffset? Exited { get; init; }
    internal bool CacheTransitionRefused { get; init; }
}

// The pre-slot ledger a confining driver verifies (CARD-1241). The checkpoint tool's BuildConfinement.Ledger is
// the only implementation; a fake driver only records it.
public interface IBuildLedger
{
}

// The build-observation attempt a driver stamps when the build child starts and when it exits (CARD-1242).
public interface IBuildLaunchObservation
{
    DateTimeOffset? LaunchedAt { get; set; }
    DateTimeOffset? ExitedAt { get; set; }
}
