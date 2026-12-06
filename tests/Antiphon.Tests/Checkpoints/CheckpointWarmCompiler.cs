using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Antiphon.Checkpoints;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// Operator decision 2026-12-06 (group-110): a checkpoint test class may let its real <c>dotnet build</c>
/// children share one warm C# compiler server for the test session. Every build still runs, compiles
/// its own fixture and writes its own outputs; only the compiler process is reused, on a pipe private
/// to this test process. Production rows stay cold: <see cref="ProcessDriver"/> applies this only
/// through its internal test hook, and clean-SDK (detached) rows never take the hook.
/// Windows only, where the build policy otherwise disables shared compilation and every driver child
/// runs in a kill-on-close job: a compiler server started by a build inside such a job would die with
/// it, so this class starts the server once from an unjobbed warm-up build and reuses it. Linux keeps
/// its stock compiler behaviour. <see cref="Shutdown"/> (the assembly's session hook) stops every
/// server this class started, by the pid that owns its pipe.
/// </summary>
internal static class CheckpointWarmCompiler
{
    /// <summary>Set to 0 to run these classes cold (A/B timing, bisecting a warm-only failure).</summary>
    public const string DisableVariable = "ANTIPHON_TEST_WARM_COMPILER";

    private static readonly object Gate = new();
    private static readonly List<Process> Servers = [];
    private static string? _pipe;
    private static bool _failed;

    /// <summary>The private pipe, or null before the first warm build (or after a failed warm-up).</summary>
    public static string? PipeName { get { lock (Gate) return _pipe; } }

    /// <summary>Servers this session started (alive or not); for the session hook and its witness.</summary>
    public static int StartedServers { get { lock (Gate) return Servers.Count; } }

    /// <summary>A row runtime whose non-clean <c>dotnet build</c> children use the warm compiler.</summary>
    public static CheckpointApp.Runtime ToolRuntime(CheckpointFixtureGitEnvironment git, TextWriter output) =>
        new()
        {
            Output = output,
            Driver = git.Driver(new ProcessDriver { TestStartOverride = Apply }),
        };

    /// <summary>
    /// Points a <c>dotnet build</c> start at the session's compiler server, starting it first when
    /// needed. Other verbs and other platforms are left exactly as given. A failed warm-up leaves
    /// every later build cold rather than failing the test.
    /// </summary>
    public static void Apply(ProcessStartInfo start)
    {
        if (!OperatingSystem.IsWindows() || !IsDotnetBuild(start) || Environment.GetEnvironmentVariable(DisableVariable) == "0")
            return;
        var pipe = EnsureServer(start);
        if (pipe is null)
            return;
        start.Environment["UseSharedCompilation"] = "true";
        start.Environment["SharedCompilationId"] = pipe;
    }

    public static void Shutdown()
    {
        lock (Gate)
        {
            foreach (var server in Servers)
            {
                try
                {
                    if (!server.HasExited)
                    {
                        server.Kill(entireProcessTree: true);
                        server.WaitForExit(10_000);
                    }
                }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
                server.Dispose();
            }
            Servers.Clear();
        }
    }

    private static bool IsDotnetBuild(ProcessStartInfo start)
    {
        var name = Path.GetFileNameWithoutExtension(start.FileName);
        return name.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            && start.ArgumentList.Count > 0
            && start.ArgumentList[0].Equals("build", StringComparison.OrdinalIgnoreCase);
    }

    private static string? EnsureServer(ProcessStartInfo template)
    {
        lock (Gate)
        {
            if (_failed)
                return null;
            if (_pipe is null)
                AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
            _pipe ??= "antiphon-c723-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N")[..12];
            if (Servers.Count > 0 && !Servers[^1].HasExited)
                return _pipe;
            try
            {
                Servers.Add(WarmUp(template, _pipe));
                return _pipe;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception or TimeoutException)
            {
                // Cold builds stay correct; the session just loses the saving.
                _failed = true;
                Console.Error.WriteLine("CheckpointWarmCompiler: warm-up failed, builds stay cold: " + ex.Message);
                return null;
            }
        }
    }

    // One real build of a one-file project, outside any job, so the compiler client starts the server
    // detached from every later build's kill-on-close job. The same SDK, environment and package cache
    // as the fixture builds, so the server matches their compiler.
    private static Process WarmUp(ProcessStartInfo template, string pipe)
    {
        var root = Path.Combine(Path.GetTempPath(), "antiphon-warm-compiler-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(root);
        try
        {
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
            int buildPid;
            DateTime buildStart;
            using (var build = Process.Start(start) ?? throw new InvalidOperationException("warm-up build did not start"))
            {
                buildPid = build.Id;
                buildStart = build.StartTime;
                var stdout = build.StandardOutput.ReadToEndAsync();
                var stderr = build.StandardError.ReadToEndAsync();
                if (!build.WaitForExit(180_000))
                {
                    build.Kill(entireProcessTree: true);
                    throw new TimeoutException("warm-up build exceeded 180 s");
                }
                if (!Task.WaitAll([stdout, stderr], 30_000))
                    throw new TimeoutException("warm-up build output did not drain");
                if (build.ExitCode != 0)
                    throw new InvalidOperationException("warm-up build exited " + build.ExitCode + ": " + stdout.Result + stderr.Result);
            }
            var pid = ServerProcessId(buildPid, buildStart) ?? throw new InvalidOperationException("warm-up build left no compiler server on " + pipe);
            return Process.GetProcessById(pid);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // The compiler client starts the server as a child of the build's MSBuild process, which for this one-project
    // build is the dotnet process itself. Matched by parent pid and a start time inside the warm-up, never by
    // connecting to the pipe: a client that connects without a request makes the server shut down.
    private static int? ServerProcessId(int buildPid, DateTime buildStart)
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
                try
                {
                    using var candidate = Process.GetProcessById((int)entry.ProcessId);
                    if (candidate.StartTime >= buildStart)
                        return (int)entry.ProcessId;
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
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
