namespace Antiphon.Checkpoints;

// The seam through which the checkpoint tool starts its dotnet build and run children: every row's build and
// test run, the grouped producer build, and the baseline comparer's git and dotnet children. The tool's real
// driver (ProcessDriver) launches them, so a fake IDriver replaces all of those processes.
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
    // A non-null result refuses the already prepared request before the build child starts.
    internal Func<CancellationToken, Task<DriverResult?>>? BeforeBuildStart { get; init; }
    internal IBuildLaunchObservation? BuildObservation { get; init; }
    // Told when another process kept the child's output open after its end (names and pids, never a command line), and
    // when the output could not be written.
    internal Action<string>? OnPipeHeld { get; init; }

    // Inherited environment names starting with one of these (ignoring case) are removed before Environment is applied.
    public IReadOnlyList<string> ClearedEnvironmentPrefixes { get; init; } = [];

    // Command rows can intentionally run the checkpoint tool under the caller's task storage policy.
    internal bool PreserveCheckpointBinding { get; init; }
}

public sealed record DriverResult(int ExitCode, string Stdout, string Stderr, bool Killed = false, bool TimedOut = false)
{
    // Set only by a driver that observed the child exit and its redirected output close (CARD-1242).
    public DateTimeOffset? Exited { get; init; }
}

// The build-observation attempt a driver stamps when the build child starts and when it exits (CARD-1242).
public interface IBuildLaunchObservation
{
    DateTimeOffset? LaunchedAt { get; set; }
    DateTimeOffset? ExitedAt { get; set; }
}
