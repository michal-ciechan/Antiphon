using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// Operator decision 2026-12-06 (group-110): a checkpoint test class may let its real <c>dotnet build</c>
/// children share one warm C# compiler server. Every build still runs, compiles its own fixture and writes
/// its own outputs; only the compiler process is reused, on a pipe private to this test process. Production
/// rows stay cold: <see cref="ProcessDriver"/> applies this only through its internal test hook.
/// Windows only, where the build policy otherwise disables shared compilation and every driver child runs in
/// a kill-on-close job: a compiler server started by a build inside such a job would die with it, so this
/// class starts the server from an unjobbed warm-up build, once per test process and again after an idle
/// exit. Linux keeps its stock compiler behaviour. <see cref="Shutdown"/> (the assembly hook, with a
/// ProcessExit fallback) kills every server this class started, through the process handle pinned when the
/// server was identified, so a reused pid is never touched.
/// </summary>
internal static class CheckpointWarmCompiler
{
    /// <summary>Set to 0 to run these classes cold (A/B timing, bisecting a warm-only failure).</summary>
    public const string DisableVariable = "ANTIPHON_TEST_WARM_COMPILER";

    // The longest a warm-up build may take before the session gives up and stays cold.
    private static readonly TimeSpan WarmUpLimit = TimeSpan.FromSeconds(90);

    // Serialises warm-ups; waiters honour their test's cancellation token.
    private static readonly SemaphoreSlim WarmUpGate = new(1, 1);
    private static readonly object ServersLock = new();
    private static readonly List<(Process Server, string Root)> Servers = [];
    private static string? _pipe;
    private static bool _failed;

    /// <summary>The private pipe, or null before the first warm build.</summary>
    public static string? PipeName { get { lock (ServersLock) return _pipe; } }

    /// <summary>Servers this session started (alive or not); for the session hook and its witness.</summary>
    public static int StartedServers { get { lock (ServersLock) return Servers.Count; } }

    /// <summary>A row runtime whose <c>dotnet build</c> children use the warm compiler.</summary>
    public static CheckpointApp.Runtime ToolRuntime(CheckpointFixtureGitEnvironment git, TextWriter output) =>
        new()
        {
            Output = output,
            Driver = git.Driver(new ProcessDriver { TestStartOverride = ApplyAsync }),
        };

    /// <summary>Synchronous form for fixture builds that take no cancellation token.</summary>
    public static void Apply(ProcessStartInfo start) => ApplyAsync(start, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>
    /// Points a <c>dotnet build</c> start at the session's compiler server, starting it first when needed.
    /// Other verbs and other platforms are left exactly as given. Any warm-up failure other than the caller's
    /// cancellation leaves this and every later build cold rather than failing the test.
    /// </summary>
    public static async Task ApplyAsync(ProcessStartInfo start, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || !IsDotnetBuild(start) || Environment.GetEnvironmentVariable(DisableVariable) == "0")
            return;
        var pipe = await EnsureServerAsync(start, cancellationToken).ConfigureAwait(false);
        if (pipe is null)
            return;
        start.Environment["UseSharedCompilation"] = "true";
        start.Environment["SharedCompilationId"] = pipe;
    }

    public static void Shutdown()
    {
        lock (ServersLock)
        {
            var failures = new List<Exception>();
            foreach (var (server, root) in Servers)
            {
                try
                {
                    // The handle was pinned when the server was identified: these act on that process only.
                    if (!server.HasExited) server.Kill();
                    if (!server.WaitForExit(10_000))
                        throw new IOException($"Compiler pid={server.Id} still alive, retained {root}");
                    ReadOnlyDirectory.Delete(root);
                }
                catch (Exception error) { failures.Add(new IOException($"Warm compiler cleanup failed for {root}: {error.Message}", error)); }
                finally { server.Dispose(); }
            }
            Servers.Clear();
            if (failures.Count != 0) throw new AggregateException(failures);
        }
    }

    private static bool IsDotnetBuild(ProcessStartInfo start)
    {
        var name = Path.GetFileNameWithoutExtension(start.FileName);
        return name.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            && start.ArgumentList.Count > 0
            && start.ArgumentList[0].Equals("build", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string?> EnsureServerAsync(ProcessStartInfo template, CancellationToken cancellationToken)
    {
        await WarmUpGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string pipe;
            lock (ServersLock)
            {
                if (_failed)
                    return null;
                if (_pipe is null)
                {
                    AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                    {
                        try { Shutdown(); }
                        catch (AggregateException error) { Console.Error.WriteLine(error); }
                    };
                    _pipe = "antiphon-c723-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N")[..12];
                }
                pipe = _pipe;
                if (Servers.Count > 0 && !Servers[^1].Server.HasExited)
                    return pipe;
            }
            // The compiler is an assembly-owned child. Its working directory lives until
            // Shutdown joins it, including when it idles out and another warm-up is needed.
            var root = Path.Combine(Path.GetTempPath(), "antiphon-warm-compiler-" + Guid.NewGuid().ToString("N")[..12]);
            try
            {
                var server = await WarmUpAsync(template, pipe, root, cancellationToken).ConfigureAwait(false);
                lock (ServersLock)
                    Servers.Add((server, root));
                return pipe;
            }
            // A failed join retains the directory. Failure to remove a joined build's
            // directory is also a teardown failure and must escape the cold fallback.
            catch (Exception ex) when (ex is not WarmUpJoinException)
            {
                if (Directory.Exists(root)) ReadOnlyDirectory.Delete(root);
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
                // Cold builds stay correct; the session just loses the saving.
                lock (ServersLock)
                    _failed = true;
                Console.Error.WriteLine("CheckpointWarmCompiler: warm-up failed, builds stay cold: " + ex.Message);
                return null;
            }

        }
        finally
        {
            WarmUpGate.Release();
        }
    }

    // One real build of a one-file project, outside any job, so the compiler client starts the server
    // detached from every later build's kill-on-close job. The same SDK, environment and package cache
    // as the fixture builds, so the server matches their compiler. Killed on cancellation or past the limit.
    private static async Task<Process> WarmUpAsync(ProcessStartInfo template, string pipe, string root, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "Warm.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net9.0</TargetFramework>"
            + "<OutputType>Library</OutputType><ImplicitUsings>disable</ImplicitUsings></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(root, "Warm.cs"), "namespace Warm; public static class Marker { public static int Value => 1; }\n");
        var start = new ProcessStartInfo(template.FileName)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var name in new[] { "NUGET_PACKAGES", "DOTNET_CLI_HOME", "RestoreConfigFile", "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH",
                     "DOTNET_GENERATE_ASPNET_CERTIFICATE" })
            if (template.Environment.TryGetValue(name, out var value) && value is not null)
                start.Environment[name] = value;
        start.Environment["UseSharedCompilation"] = "true";
        start.Environment["SharedCompilationId"] = pipe;
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        foreach (var argument in new[] { "build", "Warm.csproj", "-nodeReuse:false", "-maxcpucount:1", "--nologo", "-p:UseAppHost=false" })
            start.ArgumentList.Add(argument);
        if (template.Environment.TryGetValue("RestoreConfigFile", out var restore) && !string.IsNullOrEmpty(restore))
            start.ArgumentList.Add("--property:RestoreConfigFile=" + restore);

        using var build = Process.Start(start) ?? throw new InvalidOperationException("warm-up build did not start");
        var buildPid = build.Id;
        var buildStart = build.StartTime;
        var stdout = build.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = build.StandardError.ReadToEndAsync(CancellationToken.None);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(WarmUpLimit);
        try
        {
            // Exit and both drains, under one deadline.
            await Task.WhenAll(build.WaitForExitAsync(limit.Token), stdout, stderr).WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!build.HasExited) build.Kill(entireProcessTree: true);
                await Task.WhenAll(build.WaitForExitAsync(), stdout, stderr).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                throw new WarmUpJoinException($"Could not join warm-up pid={buildPid}, retained {root}", error);
            }
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("warm-up build exceeded " + WarmUpLimit.TotalSeconds + " s");
        }
        if (build.ExitCode != 0)
            throw new InvalidOperationException("warm-up build exited " + build.ExitCode + ": " + stdout.Result + stderr.Result);
        return Server(buildPid, buildStart) ?? throw new InvalidOperationException("warm-up build left no compiler server on " + pipe);
    }

    private sealed class WarmUpJoinException(string message, Exception inner) : IOException(message, inner);

    // The compiler client starts the server as a child of the build's MSBuild process, which for this one-project
    // build is the dotnet process itself. Matched by parent pid, then pinned: the handle is opened before the start
    // time is checked on the same object, so a later HasExited or Kill can only reach that process. Never found by
    // connecting to the pipe: a client that connects without a request makes the server shut down.
    private static Process? Server(int buildPid, DateTime buildStart)
    {
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == new IntPtr(-1))
            return null;
        try
        {
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
            {
                if (entry.ParentProcessId != buildPid
                    || !entry.ExeFile.Equals("VBCSCompiler.exe", StringComparison.OrdinalIgnoreCase))
                    continue;
                Process? candidate = null;
                try
                {
                    candidate = Process.GetProcessById((int)entry.ProcessId);
                    _ = candidate.Handle;
                    // Re-check the name on the pinned handle: the snapshot's PID could have been reused.
                    if (candidate.StartTime >= buildStart && !candidate.HasExited
                        && candidate.ProcessName.Equals("VBCSCompiler", StringComparison.OrdinalIgnoreCase))
                    {
                        var pinned = candidate;
                        candidate = null;
                        return pinned;
                    }
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
                finally
                {
                    candidate?.Dispose();
                }
            }
            return null;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }


    private const uint SnapProcess = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
