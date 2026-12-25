using System.Diagnostics;

namespace Antiphon.RepoCommands;

/// <summary>GitHub #257: how one process ended: the exit code (null when it timed out or did not start), its output tail and last stdout line.</summary>
public sealed record RepoCommandProcessResult(int? ExitCode, bool TimedOut, string? StartError, long DurationMs, string LogTail, string? LastStdoutLine);

/// <summary>
/// GitHub #257: runs argv as a process with no shell, the rules of the after-merge deployer (#239, <c>ProcessDeployRunner</c>): stdin
/// closed, stdout and stderr kept as a <see cref="RepoCommandRun.LogTailLines"/>-line tail, and the timeout kills the whole process
/// tree. The last non-empty stdout line is kept apart: a command reports through it.
/// </summary>
public static class RepoCommandProcess
{
    public const int MaxLineChars = 2000;

    public static async Task<RepoCommandProcessResult> RunAsync(
        IReadOnlyList<string> argv, string workingDirectory, IReadOnlyDictionary<string, string> environment, TimeSpan timeout, CancellationToken ct)
    {
        if (argv.Count == 0)
            return new RepoCommandProcessResult(null, false, "The command has no program.", 0, "", null);
        var start = new ProcessStartInfo(argv[0])
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in argv.Skip(1))
            start.ArgumentList.Add(arg);
        foreach (var (name, value) in environment)
            start.Environment[name] = value;

        var tail = new Queue<string>();
        string? lastStdout = null;
        var gate = new object();
        void Line(string? line, bool stdout)
        {
            if (line is null)
                return;
            if (line.Length > MaxLineChars && !(stdout && line.TrimStart().StartsWith('{')))
                line = line[..MaxLineChars] + "...";
            lock (gate)
            {
                if (stdout && line.Trim().Length > 0)
                    lastStdout = line.Length > RepoCommandReport.MaxLineChars ? null : line;
                tail.Enqueue(line.Length > MaxLineChars ? line[..MaxLineChars] + "..." : line);
                while (tail.Count > RepoCommandRun.LogTailLines)
                    tail.Dequeue();
            }
        }

        (string Tail, string? Last) Snapshot()
        {
            lock (gate)
                return (string.Join('\n', tail), lastStdout);
        }

        var clock = Stopwatch.StartNew();
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("the process did not start");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new RepoCommandProcessResult(null, false, $"Could not start '{argv[0]}' in {workingDirectory}: {ex.Message}", clock.ElapsedMilliseconds, "", null);
        }

        using (process)
        {
            process.StandardInput.Close();
            process.OutputDataReceived += (_, e) => Line(e.Data, stdout: true);
            process.ErrorDataReceived += (_, e) => Line(e.Data, stdout: false);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(deadline.Token);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // Already gone.
                }

                if (ct.IsCancellationRequested)
                    throw;
                var (stopped, _) = Snapshot();
                return new RepoCommandProcessResult(null, true, null, clock.ElapsedMilliseconds, stopped, null);
            }

            process.WaitForExit(); // drains the redirected streams
            var (text, last) = Snapshot();
            return new RepoCommandProcessResult(process.ExitCode, false, null, clock.ElapsedMilliseconds, text, last);
        }
    }
}
