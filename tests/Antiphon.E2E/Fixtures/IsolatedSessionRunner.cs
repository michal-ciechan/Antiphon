using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.SessionRunner.Tests;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;

namespace Antiphon.E2E.Fixtures;

/// <summary>
/// A real session-runner process owned by one E2E fixture. Its manifest and log roots are kept
/// under TestOutput so an E2E run can never register a pty-host with the shared production runner.
/// </summary>
internal sealed class IsolatedSessionRunner : IAsyncDisposable, IIsolatedSessionRunnerClient
{
    private static readonly TimeSpan ReadinessBudget = TimeSpan.FromSeconds(15);
    private const string PtyHostDirectory = "pty-hosts";
    private static readonly Dictionary<string, Task> CrashedRunSweeps = [];
    private readonly Func<int> _getRandomAvailablePort;
    private Process? _process;
    private Uri? _cleanupAddress;
    private Task? _stdoutCopy;
    private Task? _stderrCopy;
    private readonly bool _modernPty;

    public IsolatedSessionRunner(Func<int> getRandomAvailablePort, string repositoryRoot, bool modernPty = false)
    {
        _getRandomAvailablePort = getRandomAvailablePort;
        _modernPty = modernPty;
        RunDirectory = Path.Combine(
            repositoryRoot,
            "tests",
            "Antiphon.E2E",
            "TestOutput",
            "runner",
            $"run-{Guid.NewGuid():N}");
    }

    public string RunDirectory { get; }

    public bool DisableBuildSlotMemoryFloor { get; init; }

    internal Action<Process>? BeforeReadiness { get; init; }

    public string BaseUrl { get; private set; } = null!;

    public async Task StartAsync()
    {
        var directories = RunnerChildDirectories.Create(RunDirectory, "logs", PtyHostDirectory);
        var root = Path.GetDirectoryName(RunDirectory)!;
        await SweepCrashedRunsOnceAsync(root);
        // A sweep can first see run-* at the rename. This fixture exclusively owns its
        // files from here on, including across a failed bind. Outside writes are unsupported.
        var staging = Path.Combine(root, "." + Path.GetFileName(RunDirectory));
        Directory.CreateDirectory(staging);
        using (var owner = Process.GetCurrentProcess())
            ProcessMarker.Capture(owner).Write(Path.Combine(staging, "owner.json"));
        Directory.Move(staging, RunDirectory);

        var pending = Path.Combine(RunDirectory, "starting.json");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var port = _getRandomAvailablePort();
            BaseUrl = $"http://127.0.0.1:{port}";
            var process = StartProcess(port, directories);
            _process = process;

            // The child waits on stdin until its identity is recoverable. A crash before
            // this write closes the pipe without admitting it.
            ProcessMarker.Capture(process).Write(pending);
            var launch = Guid.NewGuid().ToString("N");
            process.StandardInput.WriteLine(launch);
            process.StandardInput.Close();
            BeforeReadiness?.Invoke(process);
            var readiness = await WaitUntilHealthyAsync(process);
            if (readiness == Readiness.Ready)
            {
                File.Move(pending, Path.Combine(RunDirectory, "runner.json"));
                _cleanupAddress = new Uri($"{BaseUrl}/{launch}/");
                return;
            }

            await StopAsync();
            var outputTail = GetOutputTail();
            var bindFailure = readiness == Readiness.OtherListener || IsBindFailure(outputTail);

            if (attempt == 0 && bindFailure)
                continue;

            throw new InvalidOperationException(
                $"Isolated session-runner at {BaseUrl} did not become healthy within "
                + $"{ReadinessBudget.TotalSeconds:0} seconds. Captured output tail:{Environment.NewLine}{outputTail}");
        }

        throw new InvalidOperationException("The isolated session-runner did not start.");
    }

    public string GetOutputTail()
    {
        var stdout = ReadTail(Path.Combine(RunDirectory, "stdout.log"));
        var stderr = ReadTail(Path.Combine(RunDirectory, "stderr.log"));
        return $"[stdout]{Environment.NewLine}{stdout}{Environment.NewLine}[stderr]{Environment.NewLine}{stderr}";
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    /// <summary>
    /// Gets the complete session list from this fixture's dedicated runner. Because the runner is
    /// structurally owned by this fixture, this list is the teardown authority rather than a
    /// database-derived subset of it.
    /// </summary>
    public async Task<IReadOnlyList<RunnerSessionDto>> ListSessionsAsync(CancellationToken cancellationToken)
    {
        using var client = CreateClient();
        return await client.GetFromJsonAsync<IReadOnlyList<RunnerSessionDto>>("sessions", cancellationToken)
            ?? [];
    }

    /// <summary>Uses the runner's sanctioned bulk endpoint to stop every session and pty-host.</summary>
    public async Task KillAllSessionsAsync(CancellationToken cancellationToken)
    {
        using var client = CreateClient();
        using var response = await client.PostAsync("sessions/kill-all", content: null, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Stops only the runner child. Detached pty-hosts must already have been proved gone by the
    /// fixture census; a runner tree-kill intentionally cannot reach them.
    /// </summary>
    public async Task StopAsync()
    {
        var process = Interlocked.Exchange(ref _process, null);
        if (process is not null)
            await StopProcessAsync(process);
    }

    /// <summary>Removes a clean run's diagnostic root without masking teardown evidence on failure.</summary>
    public void DeleteRunDirectory()
    {
        if (Directory.Exists(RunDirectory)) ReadOnlyDirectory.Delete(RunDirectory);
    }

    private Process StartProcess(int port, RunnerChildDirectories directories)
    {
        using var span = TestTrace.ChunkSpan("E2E isolated runner process launch");
        var runnerPath = TestAppHostPath.Resolve(
            "Antiphon.SessionRunner", AppContext.BaseDirectory,
            OperatingSystem.IsWindows(), siblingProducer: false);
        var runnerDll = Path.Combine(AppContext.BaseDirectory, "Antiphon.SessionRunner.dll");
        var useDll = !File.Exists(runnerPath);
        if (useDll && !File.Exists(runnerDll))
            throw new FileNotFoundException(
                "Antiphon.SessionRunner was not copied to the E2E output directory. "
                + "The E2E project must reference Antiphon.SessionRunner. Attempted "
                + runnerPath + " and " + runnerDll, runnerDll);

        var startInfo = new ProcessStartInfo
        {
            FileName = useDll ? "dotnet" : runnerPath,
            WorkingDirectory = RunDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (useDll) startInfo.ArgumentList.Add(runnerDll);
        startInfo.ArgumentList.Add("--owned-stdin");
        startInfo.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
        startInfo.Environment["SessionRunner__PtyHostLingerHours"] = "0.02";
        // The Land fixture builds Owned.csproj under a real lease, independent of desktop free memory.
        if (DisableBuildSlotMemoryFloor) startInfo.Environment["SessionRunner__BuildSlots__MinAvailableMemoryMb"] = "0";
        // false omits configuration: the platform default is modern on Windows, UnixPty on Unix.
        if (_modernPty) startInfo.Environment["SessionRunner__PtyBackend"] = "modern";
        startInfo.Environment["Serilog__LogPath"] = RunDirectory;
        directories.ApplyTo(startInfo);

        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start {runnerPath}.");

        _stdoutCopy = CopyOutputAsync(process.StandardOutput, Path.Combine(RunDirectory, "stdout.log"));
        _stderrCopy = CopyOutputAsync(process.StandardError, Path.Combine(RunDirectory, "stderr.log"));
        return process;
    }

    private enum Readiness { Ready, OtherListener, Failed }

    private async Task<Readiness> WaitUntilHealthyAsync(Process process)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(1) };
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < ReadinessBudget)
        {
            if (process.HasExited)
                return Readiness.Failed;

            try
            {
                using var response = await client.GetAsync($"{BaseUrl}/health");
                if (response.StatusCode == HttpStatusCode.OK)
                    return response.Headers.TryGetValues("X-Antiphon-Runner-Pid", out var values)
                        && values.SequenceEqual([process.Id.ToString()]) && !process.HasExited
                        ? Readiness.Ready : Readiness.OtherListener;
            }
            catch (HttpRequestException)
            {
                // The process has not bound its listener yet.
            }
            catch (TaskCanceledException)
            {
                // A listener that has not started can consume this short probe timeout.
            }

            await Task.Delay(100);
        }

        return Readiness.Failed;
    }

    private static async Task CopyOutputAsync(StreamReader source, string destination)
    {
        await using var writer = new StreamWriter(destination, append: false) { AutoFlush = true };
        while (await source.ReadLineAsync() is { } line)
            await writer.WriteLineAsync(line);
    }

    private async Task StopProcessAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            using (TestTrace.ChunkSpan("E2E isolated runner process wait"))
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (InvalidOperationException) when (process.HasExited) { }
        finally
        {
            await DrainOutputAsync();
            process.Dispose();
        }
    }

    private async Task DrainOutputAsync()
    {
        var copies = new[] { _stdoutCopy, _stderrCopy }.Where(task => task is not null).Cast<Task>().ToArray();
        if (copies.Length == 0)
            return;

        try
        {
            await Task.WhenAll(copies).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (TimeoutException)
        {
            // The child may still be flushing as it is killed; its files remain the best evidence.
        }
    }

    private static bool IsBindFailure(string output) =>
        output.Contains("address already in use", StringComparison.OrdinalIgnoreCase)
        || output.Contains("Only one usage of each socket address", StringComparison.OrdinalIgnoreCase);

    private static string ReadTail(string path)
    {
        if (!File.Exists(path))
            return "(no output captured)";

        var content = File.ReadAllText(path);
        const int maxCharacters = 8_000;
        return content.Length <= maxCharacters ? content : content[^maxCharacters..];
    }

    private HttpClient CreateClient() => new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        BaseAddress = _cleanupAddress ?? throw new HttpRequestException("No isolated runner was admitted."),
        Timeout = TimeSpan.FromSeconds(10)
    };

    private static Task SweepCrashedRunsOnceAsync(string runnerRoot)
    {
        lock (CrashedRunSweeps)
        {
            if (!CrashedRunSweeps.TryGetValue(runnerRoot, out var sweep))
                CrashedRunSweeps[runnerRoot] = sweep = SweepCrashedRunsAsync(runnerRoot, SystemRunProcess.Open);
            return sweep;
        }
    }

    /// <summary>
    /// Reaps detached hosts left by a previously crashed E2E process. This intentionally examines
    /// only the fixed E2E TestOutput/runner root; no production manifest directory is ever swept.
    /// </summary>
    internal static async Task SweepCrashedRunsAsync(string runnerRoot, Func<int, IRunProcess?> open,
        Action<string>? delete = null, TextWriter? log = null)
    {
        if (!Directory.Exists(runnerRoot)) return;
        delete ??= ReadOnlyDirectory.Delete;
        log ??= Console.Error;
        foreach (var run in Directory.EnumerateDirectories(runnerRoot, "run-*"))
        {
            try
            {
                var owner = ProcessMarker.Read(run, "owner.json");
                if (owner?.IsAlive(open) == true) continue;

                var runner = ProcessMarker.Read(run, "runner.json") ?? ProcessMarker.Read(run, "starting.json");
                // Legacy directories have no test-host identity. Never stop a live runner on that evidence.
                if (owner is null && runner?.IsAlive(open) == true) continue;
                if (owner is not null && runner is not null)
                    await runner.StopRunnerAsync(open);

                // Stop the launcher before taking the final census of detached hosts.
                var settings = new SessionRunnerSettings { PtyHostDir = Path.Combine(run, PtyHostDirectory) };
                if (Directory.Exists(settings.PtyHostManifestDir))
                {
                    var confirmed = true;
                    foreach (var path in Directory.EnumerateFiles(settings.PtyHostManifestDir, "*.json"))
                    {
                        var manifest = PtyHostManifest.TryLoad(path)
                            ?? throw new IOException($"Cannot read pty-host manifest {path}");
                        confirmed &= StopHostAndConfirmChildExit(manifest, open);
                    }
                    if (!confirmed)
                        throw new IOException("pty-host or terminal child exit unconfirmed, keeping manifests");
                }

                delete(run);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                or Win32Exception or OperationCanceledException or PlatformNotSupportedException)
            {
                // Preserve recovery evidence. One inaccessible run must not fault the cached sweep.
                if (Directory.Exists(run)) log.WriteLine($"left {run}: {ex.Message}");
            }
        }
    }

    private static bool StopHostAndConfirmChildExit(PtyHostManifest manifest, Func<int, IRunProcess?> open)
    {
        if (manifest.HostPid <= 0 || manifest.HostStartTimeUtc == default || manifest.ChildPid is not > 0)
            return false;
        using var host = open(manifest.HostPid);
        if (host is not null && !host.TryStopHost(manifest) && host.Identify() is { } current)
        {
            // A refused stop is safe only if this PID now belongs to another generation.
            var linux = manifest.HostIdentity is { LinuxStartTicks: long ticks } identity
                ? new LinuxProcessIdentity(identity.BootId, ticks) : null;
            if ((current.Linux is not null && linux is null)
                || new ProcessMarker(manifest.HostPid, manifest.HostStartTimeUtc, linux).Matches(current))
                return false;
        }

        // The host may already be gone, or the stop could not pin a direct child.
        // A PID alone is sufficient to withhold deletion, never to authorize a signal.
        using var child = open(manifest.ChildPid.Value);
        return child is null || child.HasExited;
    }

    private sealed record ProcessMarker(int Pid, DateTime ProcessStartTimeUtc, LinuxProcessIdentity? Linux = null)
    {
        public static ProcessMarker Capture(Process process) =>
            new(process.Id, process.StartTime.ToUniversalTime(), OperatingSystem.IsLinux()
                ? LinuxProcessIdentity.TryRead(process.Id) ?? throw new IOException("Cannot identify isolated process.")
                : null);

        public void Write(string path)
        {
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this));
            File.Move(path + ".tmp", path, overwrite: true);
        }

        public static ProcessMarker? Read(string directory, string file)
        {
            try
            {
                var marker = JsonSerializer.Deserialize<ProcessMarker>(File.ReadAllText(Path.Combine(directory, file)));
                return marker is { Pid: > 0, ProcessStartTimeUtc.Kind: DateTimeKind.Utc }
                    ? marker : throw new IOException($"Invalid {file}");
            }
            catch (FileNotFoundException) { return null; }
        }

        public bool IsAlive(Func<int, IRunProcess?> open)
        {
            using var process = open(Pid);
            return process?.Identify() is { } identity && Matches(identity);
        }

        public async Task StopRunnerAsync(Func<int, IRunProcess?> open)
        {
            using var process = open(Pid);
            if (process?.Identify() is not { } identity || !Matches(identity)) return;
            if (!string.Equals(identity.Name, "Antiphon.SessionRunner", StringComparison.OrdinalIgnoreCase)
                && identity.Name != "dotnet") return;

            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.StopAsync(budget.Token);
        }

        // Linux UTC conversions vary between readers. The kernel boot and start ticks
        // identify that generation exactly. Windows records the handle's UTC creation time.
        public bool Matches(ProcessIdentity identity) => Linux is not null
            ? Linux == identity.Linux
            : ProcessStartTimeUtc == identity.StartTimeUtc;
    }
}

/// <summary>
/// The deliberate teardown order. Keeping it outside the fixture makes the safety property unit
/// testable without starting a PostgreSQL container, a runner executable, or real processes.
/// </summary>
internal static class IsolatedSessionRunnerTeardown
{
    public static async Task<IReadOnlyList<RunnerSessionDto>> SnapshotKillAllThenCensusAsync(
        IIsolatedSessionRunnerClient runner,
        Func<IReadOnlyList<RunnerSessionDto>, Task> snapshotObserved,
        Func<IReadOnlyList<SessionHostSnapshot>, Task> census,
        Action<Exception> killAllFailed,
        CancellationToken cancellationToken)
    {
        var listed = await runner.ListSessionsAsync(cancellationToken);
        await snapshotObserved(listed);

        // Snapshot before kill-all: an exited session no longer names the host that must be
        // censused, and no database subset is allowed to discard an unclaimed runner session.
        var hosts = listed
            .Where(session => session.HostPid is int pid && pid > 0)
            .Select(session => new SessionHostSnapshot(session.SessionId, session.HostPid!.Value))
            .ToList();

        try
        {
            await runner.KillAllSessionsAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            // The census still runs after an unsuccessful request: this is the only way a failed
            // pipe cleanup becomes a red leak rather than an unobserved teardown error.
            killAllFailed(ex);
        }

        await census(hosts);
        return listed;
    }
}

internal interface IIsolatedSessionRunnerClient
{
    Task<IReadOnlyList<RunnerSessionDto>> ListSessionsAsync(CancellationToken cancellationToken);
    Task KillAllSessionsAsync(CancellationToken cancellationToken);
}

internal readonly record struct SessionHostSnapshot(Guid SessionId, int HostPid);

internal readonly record struct ProcessIdentity(string Name, DateTime StartTimeUtc, LinuxProcessIdentity? Linux = null);

internal interface IRunProcess : IDisposable
{
    bool HasExited { get; }
    bool TryStopHost(PtyHostManifest manifest);
    ProcessIdentity? Identify();
    Task StopAsync(CancellationToken cancellationToken);
}

internal sealed class SystemRunProcess(Process process) : IRunProcess
{
    private LinuxProcessSignal? _signal;

    public bool HasExited => process.HasExited;

    public bool TryStopHost(PtyHostManifest manifest)
    {
        // Keep stop attempts in memory. An asynchronous diagnostic write into a
        // successfully reaped directory could recreate it after deletion.
        using var intents = new ProcessStopIntentStore(string.Empty, writer: static (_, _) => Task.FromResult(false));
        return AdoptedHostStop.TryStop(manifest, intents);
    }

    public static IRunProcess? Open(int pid)
    {
        try { return new SystemRunProcess(Process.GetProcessById(pid)); }
        catch (ArgumentException) { return null; }
    }

    public ProcessIdentity? Identify()
    {
        try
        {
            // Pin the termination target before reading the generation. On Windows
            // Process.StartTime and Kill both use the retained SafeHandle.
            if (OperatingSystem.IsWindows()) _ = process.SafeHandle;
            else if (OperatingSystem.IsLinux()) _signal = LinuxProcessSignal.Bind(process.Id);
            else throw new PlatformNotSupportedException("No generation-bound process stop.");

            if (process.HasExited) return null;
            var linux = OperatingSystem.IsLinux()
                ? LinuxProcessIdentity.TryRead(process.Id) ?? throw new IOException($"Cannot identify pid={process.Id}.")
                : null;
            // Linux comm truncates both Antiphon executable names to 15 characters.
            var name = linux is null ? process.ProcessName
                : Path.GetFileName(process.MainModule?.FileName)?.Replace(" (deleted)", "")
                    ?? throw new IOException($"Cannot read image for pid={process.Id}.");
            return new(name, process.StartTime.ToUniversalTime(), linux);
        }
        catch (InvalidOperationException) when (process.HasExited) { return null; }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            try { process.Kill(); }
            catch (InvalidOperationException) when (process.HasExited) { return; }
        }
        else if (_signal is null || !_signal.Send())
            throw new IOException($"Cannot stop isolated pid={process.Id}.");

        await process.WaitForExitAsync(cancellationToken);
    }

    public void Dispose()
    {
        _signal?.Dispose();
        process.Dispose();
    }
}
