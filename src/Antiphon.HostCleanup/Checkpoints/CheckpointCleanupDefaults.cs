using System.Diagnostics;
using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.Checkpoints;

// One immutable composition per process. A fresh explicit context has its own registry.
public static class CheckpointCleanupDefaults
{
    public static CheckpointCleanupContext Context { get; } = new(new CheckpointNativeIo(), new CheckpointNativeGitRunner());
}

public sealed class CheckpointNativeGitRunner : ICheckpointGitRunner
{
    private readonly Func<ProcessStartInfo, int, bool, CheckpointProcessRunner.Result> _run;

    public CheckpointNativeGitRunner(Func<ProcessStartInfo, int, bool, CheckpointProcessRunner.Result>? run = null)
    {
        _run = run ?? ((start, timeout, git) => CheckpointProcessRunner.Run(start, timeout, git: git));
        RunsRealGit = run is null;
    }

    /// <summary>
    /// No custom runner was supplied: this runs the real git, so its index reads may be answered in process
    /// instead (SafeDelete). A supplied runner (a test's observer or fake) always gets the git request.
    /// </summary>
    public bool RunsRealGit { get; }

    public CheckpointGitResult Run(CheckpointGitRequest request)
    {
        // git prints paths as UTF-8 whatever the console code page (SafeDelete compares listed names).
        var start = new ProcessStartInfo(request.Executable)
        {
            WorkingDirectory = request.WorkingDirectory,
            StandardOutputEncoding = new System.Text.UTF8Encoding(false),
        };
        foreach (var argument in request.Arguments) start.ArgumentList.Add(argument);
        // git refuses --icase-pathspecs beside an inherited GIT_LITERAL_PATHSPECS. The query's paths are absolute and
        // checked glob-free before (or, on a git route, only loosened toward "tracked"), so dropping it is safe.
        if (request.Arguments.Contains("--icase-pathspecs")) start.Environment.Remove("GIT_LITERAL_PATHSPECS");
        var result = _run(start, request.TimeoutMilliseconds, true);
        return new(result.Exit, result.Stdout, result.Stderr, result.TimedOut);
    }
}

// ExclusiveDirectory.cs is also compiled alone by the PowerShell native facade.
public static partial class ExclusiveDirectory
{
    public static string? Create(CheckpointCleanupContext context, string path)
    {
        var error = context.Io.CreateExclusiveDirectory(path);
        return error == 0 ? null : error is 17 or 80 or 183 ? "pre-existing-output" : "output-create-failed:" + error;
    }
}
