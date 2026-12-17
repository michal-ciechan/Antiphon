using System.Diagnostics;
using System.Runtime.InteropServices;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// Group-110 round 39: on Windows a console child started with CREATE_NO_WINDOW (CreateNoWindow) gets a console of its
// own and with it a conhost.exe process, one per child. The checkpoint children with redirected output share this
// process's console when it has one (CheckpointProcessRunner.ChildNeedsOwnConsole), and the slot holder, which reads
// and writes nothing, starts with no console at all (DETACHED_PROCESS). Each case counts the conhost.exe processes
// the child itself started: a console host is a child of the console process it serves.
[Category("Unit")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointChildConsoleTests
{
    [Test]
    [Timeout(30_000)]
    public async Task runner_child_gets_a_console_host_only_when_this_process_has_no_console(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("console hosts are Windows only");
            return;
        }

        var ownConsole = CheckpointProcessRunner.ChildNeedsOwnConsole();
        ownConsole.ShouldBe(GetConsoleProcessList(new uint[1], 1) == 0, "a child needs its own console only where this process has none");
        var ping = Path.Combine(Environment.SystemDirectory, "PING.EXE");
        var start = new ProcessStartInfo(ping) { ArgumentList = { "-n", "3", "127.0.0.1" } };
        var run = Task.Run(() => CheckpointProcessRunner.Run(start, 20_000, git: false, cancellationToken), cancellationToken);
        // The most console hosts the child had at any one look while it ran (its host starts while it initialises).
        int? child = null;
        var hosts = 0;
        while (!run.IsCompleted)
        {
            if (child is null && ChildrenOf(Environment.ProcessId, "PING.EXE") is [var found, ..]) child = found;
            if (child is { } pid) hosts = Math.Max(hosts, ChildrenOf(pid, "conhost.exe").Count);
            await Task.Delay(20, cancellationToken);
        }
        var result = await run;
        result.Exit.ShouldBe(0, result.Stdout + result.Stderr);
        start.CreateNoWindow.ShouldBe(ownConsole);
        child.ShouldNotBeNull("the child was seen while it ran");
        hosts.ShouldBe(ownConsole ? 1 : 0, ownConsole ? "a console-less parent's child has its own console host" : "the child shares this console");
    }

    [Test]
    [Timeout(30_000)]
    public async Task slot_holder_starts_with_no_console_and_names_its_own_start_time()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("console hosts and DETACHED_PROCESS are Windows only");
            return;
        }

        var holder = ProcessLeaseHolder.Start(Environment.ProcessId);
        var pid = holder.Pid;
        try
        {
            using var process = Process.GetProcessById(pid);
            process.HasExited.ShouldBeFalse();
            holder.ProcessStartUtc.ShouldBe(process.StartTime.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            ChildrenOf(Environment.ProcessId, "dotnet.exe").ShouldContain(pid, "the holder is this process's child");
            // A console host would start while the holder initialises; look for a second.
            for (var look = 0; look < 25; look++)
            {
                ChildrenOf(pid, "conhost.exe").ShouldBeEmpty("a detached holder has no console host");
                await Task.Delay(40);
            }
        }
        finally
        {
            await holder.DisposeAsync();
        }

        Should.Throw<ArgumentException>(() => Process.GetProcessById(pid).Dispose(), "the holder ends with its lease");
    }

    // The live processes named `image` whose parent is `parent`. A pid is checked against the parent's own start: a
    // process whose parent pid was reused is older than that parent and is left out.
    private static List<int> ChildrenOf(int parent, string image)
    {
        DateTime parentStart;
        try { using var owner = Process.GetProcessById(parent); parentStart = owner.StartTime; }
        catch (ArgumentException) { return []; }
        var found = new List<int>();
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == new IntPtr(-1)) throw new InvalidOperationException("process snapshot failed");
        try
        {
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
            {
                if (entry.ParentProcessId != parent || !entry.ExeFile.Equals(image, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    using var candidate = Process.GetProcessById((int)entry.ProcessId);
                    if (candidate.StartTime >= parentStart) found.Add((int)entry.ProcessId);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return found;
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

    [DllImport("kernel32.dll")]
    private static extern uint GetConsoleProcessList(uint[] processList, uint processCount);
}
