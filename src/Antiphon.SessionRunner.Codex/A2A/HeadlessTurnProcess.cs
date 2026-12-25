using System.Diagnostics;
using System.Text;
using Antiphon.Agents.Pty;

namespace Antiphon.SessionRunner.Agent2Agent;

/// <summary>
/// One headless CLI turn to start: Codex, Grok or Claude. <paramref name="Stdin"/> null closes stdin at once.
/// <paramref name="RemovedEnvironment"/> names variables of the runner's environment the child must not inherit.
/// </summary>
public sealed record HeadlessTurnStartInfo(
    string Executable, IReadOnlyList<string> Arguments, string WorkingDirectory,
    IReadOnlyDictionary<string, string> Environment, string? Stdin, IReadOnlyList<string>? RemovedEnvironment = null);

/// <summary>A started headless CLI child (<c>codex exec</c>, <c>grok -p</c>). The seam that tests replace.</summary>
public interface IHeadlessTurnProcess : IDisposable
{
    TextReader StandardOutput { get; }
    /// <summary>The last <see cref="HeadlessProcessLauncher.StderrTailLimit"/> characters of stderr, complete once the process exits.</summary>
    Task<string> StandardErrorTail { get; }
    Task WaitForExitAsync(CancellationToken cancellationToken);
    int ExitCode { get; }
    void KillTree();
}

/// <summary>Waits shared by the Codex and Grok turn runners.</summary>
public static class HeadlessTurnWaits
{
    public const int CallerStderrLimit = 1000;
    private static readonly TimeSpan KillWait = TimeSpan.FromSeconds(5);
    // Stderr reaches EOF when the CLI exits unless a leftover child holds it; the job kill on dispose ends that child.
    private static readonly TimeSpan StderrWait = TimeSpan.FromSeconds(2);

    public static async Task<string> StderrAsync(IHeadlessTurnProcess process, TimeProvider clock)
    {
        try { return (await process.StandardErrorTail.WaitAsync(StderrWait, clock)).Trim(); }
        catch (TimeoutException) { return ""; }
    }

    public static async Task WaitAfterKillAsync(IHeadlessTurnProcess process, TimeProvider clock)
    {
        try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(KillWait, clock); }
        catch (TimeoutException) { }
    }

    /// <summary>The short stderr tail a caller sees; the runner log keeps the full one.</summary>
    public static string ForCaller(string stderr) =>
        stderr.Length > CallerStderrLimit ? "..." + stderr[^CallerStderrLimit..] : stderr;
}

/// <summary>
/// Starts a native CLI for one turn in a kill-on-close Job Object, so a command the agent leaves running (and that still
/// holds its stdout or stderr pipe) cannot outlive the turn.
/// </summary>
public static class HeadlessProcessLauncher
{
    public const int StderrTailLimit = 4096;

    /// <param name="executableSetting">The settings key named in a not-found or not-native refusal, e.g. CodexExecutable.</param>
    public static IHeadlessTurnProcess Start(HeadlessTurnStartInfo info, string executableSetting)
    {
        var executable = Resolve(info.Executable, info.WorkingDirectory, executableSetting);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = info.WorkingDirectory,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in info.Arguments) start.ArgumentList.Add(argument);
        foreach (var name in info.RemovedEnvironment ?? []) start.Environment.Remove(name);
        foreach (var (key, value) in info.Environment) start.Environment[key] = value;
        var process = Process.Start(start) ?? throw new InvalidOperationException("Process.Start returned no process.");
        KillOnCloseJob job;
        try { job = KillOnCloseJob.Assign(process.Id); }
        catch (System.ComponentModel.Win32Exception)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            process.Dispose();
            throw;
        }
        return new Child(process, job, info.Stdin);
    }

    /// <summary>The full path of a native executable, from PATH or as given. Windows refuses .cmd/.ps1 shims.</summary>
    internal static string Resolve(string executable, string cwd, string executableSetting)
    {
        string? resolved;
        if (OperatingSystem.IsWindows())
        {
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "",
                ["PATHEXT"] = Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE",
            };
            var candidate = WindowsCommandLine.ResolveExecutable(executable, cwd, env);
            resolved = File.Exists(candidate) ? Path.GetFullPath(candidate) : null;
        }
        else
        {
            resolved = Path.IsPathRooted(executable) ? (File.Exists(executable) ? executable : null)
                : (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                    .Where(dir => dir.Length != 0).Select(dir => Path.Combine(dir, executable)).FirstOrDefault(File.Exists);
        }
        if (resolved is null)
            throw new InvalidOperationException($"'{executable}' was not found on PATH. Set {RunnerA2ASettings.SectionName}:{executableSetting}.");
        if (OperatingSystem.IsWindows() && !Path.GetExtension(resolved).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"'{resolved}' is not a native executable. Point {RunnerA2ASettings.SectionName}:{executableSetting} at the .exe.");
        return resolved;
    }

    private sealed class Child : IHeadlessTurnProcess
    {
        private readonly Process _process;
        private readonly KillOnCloseJob _job;

        public Child(Process process, KillOnCloseJob job, string? stdin)
        {
            _process = process;
            _job = job;
            StandardErrorTail = ReadTailAsync(process.StandardError);
            // The CLI reads the whole prompt before it starts; write it (if any), then close stdin.
            _ = WriteStdinAsync(stdin);
        }

        public TextReader StandardOutput => _process.StandardOutput;
        public Task<string> StandardErrorTail { get; }
        public int ExitCode => _process.ExitCode;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => _process.WaitForExitAsync(cancellationToken);

        public void KillTree()
        {
            _job.Terminate();
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        }

        /// <summary>Ends the turn's whole job, including commands the agent left running after it exited.</summary>
        public void Dispose()
        {
            KillTree();
            _job.Dispose();
            _process.Dispose();
        }

        private async Task WriteStdinAsync(string? stdin)
        {
            try
            {
                if (stdin is not null)
                {
                    await _process.StandardInput.WriteAsync(stdin);
                    await _process.StandardInput.FlushAsync();
                }
                _process.StandardInput.Close();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        }

        private static async Task<string> ReadTailAsync(StreamReader reader)
        {
            var tail = new StringBuilder();
            var buffer = new char[1024];
            int read;
            try
            {
                while ((read = await reader.ReadAsync(buffer)) != 0)
                {
                    tail.Append(buffer, 0, read);
                    if (tail.Length > StderrTailLimit) tail.Remove(0, tail.Length - StderrTailLimit);
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            return tail.ToString();
        }
    }
}
