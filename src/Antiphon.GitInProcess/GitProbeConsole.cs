using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Antiphon.GitInProcess;

/// <summary>
/// The console of the git probes this assembly starts outside any repository (<see cref="GitStatusConfigAgreement"/> and
/// <see cref="GitRemoteConfigView"/>: <c>git config</c> and <c>git var</c>), and their one run.
/// <para>
/// By default every probe gets a console of its own (CreateNoWindow): on Windows a new hidden console, and with it one
/// conhost.exe, per probe. That is what the server and the session runner use, and they never change it: their own
/// console, where they have one (the desktop session runner inherits the hidden console of the cmd.exe its supervisor
/// starts it under), is never shared with a probe, so no console event of theirs reaches one.
/// </para>
/// <para>
/// A host that already shares its console with its other children opts in once, at its start, with
/// <see cref="ShareHostConsole"/> (the checkpoint tool and its test host, group-110 round 41, as round 39 did for its
/// git children). A probe then shares this process's console when it has one, and starts no conhost.exe; it also gets
/// that console's Ctrl+C, Ctrl+Break and close events with this process. A probe that ends with STATUS_CONTROL_C_EXIT
/// on a shared console took the host's interrupt, not git's answer: it reads as not asked (null), as a probe that could
/// not start. A process with no console (a service, a detached executor) keeps a console of its own per probe, opted in
/// or not: there a console-less child would open a visible window. Off Windows the flag has no effect.
/// </para>
/// </summary>
public static class GitProbeConsole
{
    private static volatile bool _shareRequested;

    /// <summary>Lets this process's git probes share its console when it has one; one way, for the process's lifetime.</summary>
    public static void ShareHostConsole() => _shareRequested = true;

    /// <summary>Whether <see cref="ShareHostConsole"/> was called; internal so a test can set and restore it.</summary>
    internal static bool ShareRequested
    {
        get => _shareRequested;
        set => _shareRequested = value;
    }

    /// <summary>Test only: sees each probe's start information just before it starts, in the setting flow only. Never set by a host.</summary>
    internal static readonly AsyncLocal<Action<ProcessStartInfo>?> ProbeStarting = new();

    /// <summary>Test only: reads a probe's standard error in place of the plain drain, in the setting flow only.</summary>
    internal static readonly AsyncLocal<Action<StreamReader>?> ErrorReader = new();

    internal const int StatusControlCExit = unchecked((int)0xC000013A);

    /// <summary>Whether a probe needs a console of its own: always unless the host opted in, is on Windows and has a console.</summary>
    internal static bool NeedsOwnConsole(bool shareRequested, bool windows, uint consoleProcesses) =>
        !shareRequested || !windows || consoleProcesses == 0;

    private static bool NeedsOwnConsole()
    {
        if (!_shareRequested || !OperatingSystem.IsWindows()) return true;
        return NeedsOwnConsole(shareRequested: true, windows: true, GetConsoleProcessList(new uint[1], 1));
    }

    /// <summary>
    /// git's stdout and exit code, or null when it could not start, ran past 30 seconds, took a shared console's interrupt,
    /// or left its stdout open in a descendant.
    /// </summary>
    internal static (string Output, int Exit)? Run(ProcessStartInfo start)
    {
        start.CreateNoWindow = NeedsOwnConsole();
        try
        {
            ProbeStarting.Value?.Invoke(start);
            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            // Read on dedicated threads: this probe blocks its caller (often a pool thread) until git exits, and an async
            // read's continuation then waits for the pool to grow, which took ~15 s in a busy process.
            var read = Task.Factory.StartNew(() => process.StandardOutput.ReadToEnd(), TaskCreationOptions.LongRunning);
            var drain = ErrorReader.Value ?? (static reader => reader.ReadToEnd());
            var errors = Task.Factory.StartNew(() => drain(process.StandardError), TaskCreationOptions.LongRunning);
            if (!process.WaitForExit(30_000))
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                Finish(read, errors);
                return null;
            }
            Finish(read, errors);
            if (!read.IsCompleted) return null;
            var output = read.GetAwaiter().GetResult();
            if (EndedByConsoleInterrupt(sharedConsole: OperatingSystem.IsWindows() && !start.CreateNoWindow, process.ExitCode)) return null;
            return (output, process.ExitCode);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
    }

    // A reader still at work when the process is closed fails on it. git has exited, so both pipes are at their end; the one
    // limit for both is for a pipe a descendant holds open. A reader's failure is observed here and thrown by none.
    private static void Finish(params Task[] readers)
    {
        var done = Task.WhenAll(readers);
        _ = done.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        Task.WaitAny([done], TimeSpan.FromSeconds(5));
    }

    internal static bool EndedByConsoleInterrupt(bool sharedConsole, int exitCode) => sharedConsole && exitCode == StatusControlCExit;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetConsoleProcessList(uint[] processList, uint processCount);
}
