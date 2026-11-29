using System.Diagnostics;
using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.Checkpoints;

// The CLI normally uses one context per process. In-process fixtures that model
// separate invocations can bind each asynchronous flow to its own registry.
public static class CheckpointCleanupDefaults
{
    private static readonly CheckpointCleanupContext ProcessContext = new(new CheckpointNativeIo(), new CheckpointNativeGitRunner());
    private static readonly AsyncLocal<CheckpointCleanupContext?> ScopedContext = new();

    public static CheckpointCleanupContext Context => ScopedContext.Value ?? ProcessContext;

    internal static IDisposable UseContext(CheckpointCleanupContext context)
    {
        var previous = ScopedContext.Value;
        ScopedContext.Value = context;
        return new ContextScope(previous);
    }

    private sealed class ContextScope(CheckpointCleanupContext? previous) : IDisposable
    {
        public void Dispose() => ScopedContext.Value = previous;
    }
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
        var start = new ProcessStartInfo(request.Executable) { WorkingDirectory = request.WorkingDirectory };
        foreach (var argument in request.Arguments) start.ArgumentList.Add(argument);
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
