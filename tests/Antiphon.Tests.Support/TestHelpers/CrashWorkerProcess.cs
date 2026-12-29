using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Launches one owned crash worker with <c>dotnet</c>: the test assembly of the caller, with its own deps file.
/// Connection text stays in the child environment. Ready observation reads after subscribe and
/// after file and exit events. A contended open retries within the observer's cancellation budget.
/// </summary>
internal static class CrashWorkerProcess
{
    internal const string StdoutSentinel = "c889-ready-diagnostic";
    internal const string StderrSentinel = "c889-stderr-diagnostic";
    internal const string ConnectionSentinel = "c889-connection-sentinel";
    internal const string SentinelVariable = "ANTIPHON_C889_CONNECTION_SENTINEL";

    internal sealed record Spec(
        string Marker,
        string RequestJson,
        string ConnectionVariable,
        string ConnectionString,
        string TreenodeFilter,
        string ReadyPath,
        string RequestedCut);

    internal sealed record Prepared(ProcessStartInfo Start, Spec Spec);

    internal sealed class Running : IAsyncDisposable
    {
        public required Process Process { get; init; }
        public required Task<string> Stdout { get; init; }
        public required Task<string> Stderr { get; init; }

        public async Task DrainAsync()
        {
            if (!Process.HasExited)
                Process.Kill(entireProcessTree: true);
            await Process.WaitForExitAsync();
            await Task.WhenAll(Stdout, Stderr);
        }

        public async ValueTask DisposeAsync() => await DrainAsync();
    }

    internal readonly record struct ReadyView(
        string Outcome, string? Cut, int? Pid, int? ExitCode, string? Error);

    private static Stream? _standardOutput;

    /// <summary>
    /// The testing host replaces <see cref="Console.Out"/> before the assembly hook. Write the
    /// diagnostic to the process stdout handle and keep that stream alive so a later collection
    /// does not close the handle. The parent's drain then observes the sentinel.
    /// </summary>
    internal static void WriteStdoutSentinel()
    {
        var bytes = Encoding.UTF8.GetBytes(StdoutSentinel + Environment.NewLine);
        _standardOutput ??= Console.OpenStandardOutput();
        _standardOutput.Write(bytes, 0, bytes.Length);
        _standardOutput.Flush();
    }

    /// <param name="testAssembly">The assembly that holds the worker and runs it in its assembly hook.</param>
    /// <param name="modes">Every worker of that assembly, so that the child gets one marker only.</param>
    internal static Prepared Prepare(Spec spec, Assembly testAssembly, WorkerModes modes)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Environment.CurrentDirectory,
        };
        start.ArgumentList.Add(testAssembly.Location);
        start.ArgumentList.Add("--treenode-filter");
        start.ArgumentList.Add(spec.TreenodeFilter);
        // Seed every owned marker into this copied environment, then clear them, so a launch
        // that stops clearing fails the single-marker check without touching the parent environment.
        foreach (var mode in modes.All)
            start.Environment[mode.Marker] = "c889-inherited-probe";
        foreach (var mode in modes.All)
            start.Environment.Remove(mode.Marker);
        start.Environment[spec.Marker] = spec.RequestJson;
        start.Environment[spec.ConnectionVariable] = spec.ConnectionString;
        start.Environment[SentinelVariable] = ConnectionSentinel;
        return new Prepared(start, spec);
    }

    internal static Running Start(Prepared prepared)
    {
        var process = Process.Start(prepared.Start)
            ?? throw new InvalidOperationException("crash worker did not start");
        return new Running
        {
            Process = process,
            Stdout = process.StandardOutput.ReadToEndAsync(),
            Stderr = process.StandardError.ReadToEndAsync(),
        };
    }

    internal static ReadyView Decide(
        bool exited, int? exitCode, string? readyText, string requestedCut, int capturedPid, bool cycleEnded)
    {
        if (TryReadReady(readyText, out var cut, out var pid))
        {
            var mismatch = string.Equals(cut, requestedCut, StringComparison.Ordinal) && pid == capturedPid
                ? null
                : "ready identity mismatch";
            return new ReadyView("accepted", cut, pid, exitCode, mismatch);
        }

        if (exited)
            return new ReadyView("early-exit", null, null, exitCode, "child exited before ready");

        if (cycleEnded)
            return new ReadyView("not-ready", null, null, exitCode, "ready not observed");

        return new ReadyView("pending", null, null, null, null);
    }

    internal static async Task<ReadyView> ObserveAsync(
        Process process, string readyPath, string requestedCut, CancellationToken cancellationToken,
        Task? cycleEnded = null)
    {
        // Coalesce file and exit events. Only this task reads the marker or decides the outcome.
        var changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
        });
        var directory = Path.GetDirectoryName(Path.GetFullPath(readyPath))
            ?? throw new InvalidOperationException("ready path has no directory");
        using var watcher = new FileSystemWatcher(directory, Path.GetFileName(readyPath))
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        FileSystemEventHandler onFile = (_, _) => changes.Writer.TryWrite(true);
        EventHandler onExit = (_, _) => changes.Writer.TryWrite(true);
        watcher.Created += onFile;
        watcher.Changed += onFile;
        watcher.Renamed += (_, _) => changes.Writer.TryWrite(true);
        watcher.EnableRaisingEvents = true;
        process.Exited += onExit;
        try
        {
            process.EnableRaisingEvents = true;
            while (true)
            {
                // Sample terminal signals first. If one arrives during the read, recheck
                // so a marker published just before exit can still win the decision.
                var exited = SafeExited(process);
                var cycle = cycleEnded?.IsCompleted == true;
                var captured = await ReadReadyFileAsync(readyPath, cancellationToken);
                var view = Decide(exited, exited ? SafeExitCode(process) : null,
                    captured, requestedCut, process.Id, cycle);
                if (view.Outcome != "pending")
                    return view;

                var changed = changes.Reader.WaitToReadAsync(cancellationToken).AsTask();
                if (cycleEnded is null || await Task.WhenAny(changed, cycleEnded) == changed)
                {
                    await changed;
                    changes.Reader.TryRead(out _);
                }
            }
        }
        finally
        {
            process.Exited -= onExit;
            changes.Writer.TryComplete();
        }
    }

    internal static async Task JoinOwnedAsync(IReadOnlyList<Process> owned, Process? witness)
    {
        if (witness is not null && !SafeExited(witness))
        {
            try { witness.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await witness.WaitForExitAsync();
        }

        foreach (var process in owned)
        {
            if (!SafeExited(process))
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }

            await process.WaitForExitAsync();
        }
    }

    private static bool TryReadReady(string? readyText, out string cut, out int pid)
    {
        cut = "";
        pid = 0;
        if (string.IsNullOrWhiteSpace(readyText)) return false;
        try
        {
            using var doc = JsonDocument.Parse(readyText);
            if (!doc.RootElement.TryGetProperty("cut", out var cutValue)
                || !doc.RootElement.TryGetProperty("worker", out var pidValue)
                || cutValue.ValueKind != JsonValueKind.String
                || pidValue.ValueKind != JsonValueKind.Number)
                return false;
            cut = cutValue.GetString() ?? "";
            pid = pidValue.GetInt32();
            return cut.Length > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task<string?> ReadReadyFileAsync(string path, CancellationToken cancellationToken)
    {
        // Rechecks without a caller token keep the short observation bound.
        var timeout = cancellationToken.CanBeCanceled ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(100);
        try { return await LiveFixtureText.ReadWithRetryAsync(path, timeout, cancellationToken); }
        catch (FileNotFoundException) { return null; }
    }

    private static bool SafeExited(Process process)
    {
        try { return process.HasExited; }
        catch (InvalidOperationException) { return true; }
    }

    private static int? SafeExitCode(Process process)
    {
        try { return process.ExitCode; }
        catch (InvalidOperationException) { return null; }
    }
}
