using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Antiphon.SessionRunner;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// A test's git starter (pass <see cref="Start"/> as the service's process starter) that isolates each child, records
/// every command and runs the test's optional hook once per command, while reads may still be answered in process.
/// The hook runs before the command is answered either way: a read it leaves alone may be answered by libgit2 (still
/// recorded); one whose program, argv, directory or environment it rewrites is run by git as rewritten; what it
/// throws is rethrown where the git start would have thrown it.
/// </summary>
internal sealed class HookedGitStarter(Action<ProcessStartInfo> isolate, Action<ProcessStartInfo> record,
    Func<Action<ProcessStartInfo>?> hook) : RunnerWorkspaceService.IInProcessGitStarter
{
    private sealed class Hooked { public ExceptionDispatchInfo? Error; }
    private readonly ConditionalWeakTable<ProcessStartInfo, Hooked> _hooked = new();

    /// <summary>A git start's program, directory, argv and environment: what a test hook could rewrite.</summary>
    internal static string Shape(ProcessStartInfo psi) => psi.FileName + "\0" + psi.UseShellExecute + "\0" + psi.WorkingDirectory
        + "\0" + string.Join('\0', psi.ArgumentList)
        + "\0\0" + string.Join('\0', psi.Environment.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => e.Key + "=" + e.Value));

    public bool MayAnswerInProcess(ProcessStartInfo psi)
    {
        isolate(psi);
        if (hook() is not { } run) return true;
        var hooked = new Hooked();
        _hooked.AddOrUpdate(psi, hooked);
        record(psi);
        var before = Shape(psi);
        try { run(psi); }
        catch (Exception ex)
        {
            hooked.Error = ExceptionDispatchInfo.Capture(ex);
            return false;
        }
        return Shape(psi) == before;
    }

    public void AnsweredInProcess(ProcessStartInfo psi)
    {
        if (!_hooked.TryGetValue(psi, out _)) record(psi);
    }

    public Process? Start(ProcessStartInfo psi)
    {
        if (_hooked.TryGetValue(psi, out var hooked))
        {
            hooked.Error?.Throw();
            return Process.Start(psi);
        }
        isolate(psi);
        record(psi);
        hook()?.Invoke(psi);
        return Process.Start(psi);
    }
}
