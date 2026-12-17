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
// and writes nothing, starts with no console at all (DETACHED_PROCESS). The console-host cases count the conhost.exe
// processes the child itself started (a console host is a child of the console process it serves). Real processes on
// a real console: a contract, so it runs here, not in the logic chunk. No case sends a console event to this process.
[Category("Integration")]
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
        // About three seconds of life: the looks below are bounded by the child's lifetime, not by a fixed wait. A console
        // host starts while the child initialises, so it is counted at the most it had at any look.
        var start = new ProcessStartInfo(ping) { ArgumentList = { "-n", "4", "127.0.0.1" } };
        var run = Task.Run(() => CheckpointProcessRunner.Run(start, 20_000, git: false, cancellationToken), cancellationToken);
        int? child = null;
        var hosts = 0;
        while (!run.IsCompleted)
        {
            if (child is null && ChildrenOf(Environment.ProcessId, "PING.EXE") is [var found, ..]) child = found;
            if (child is { } pid) hosts = Math.Max(hosts, ChildrenOf(pid, "conhost.exe").Count);
            await Task.WhenAny(run, Task.Delay(100, cancellationToken));
        }
        var result = await run;
        result.Exit.ShouldBe(0, result.Stdout + result.Stderr);
        start.CreateNoWindow.ShouldBe(ownConsole);
        child.ShouldNotBeNull("the child was seen while it ran");
        hosts.ShouldBe(ownConsole ? 1 : 0, ownConsole ? "a console-less parent's child has its own console host" : "the child shares this console");
    }

    // A shared-console child that ends with STATUS_CONTROL_C_EXIT took the caller's Ctrl+C before the caller's own handler
    // ran: cancellation, never an answer. 130 alone, or the same exit from a child with its own console, is an answer.
    [Test]
    public void console_interrupt_exit_is_cancellation_only_for_a_shared_console()
    {
        CheckpointProcessRunner.StatusControlCExit.ShouldBe(-1073741510);
        CheckpointProcessRunner.EndedByConsoleInterrupt(sharedConsole: true, CheckpointProcessRunner.StatusControlCExit).ShouldBeTrue();
        CheckpointProcessRunner.EndedByConsoleInterrupt(sharedConsole: false, CheckpointProcessRunner.StatusControlCExit).ShouldBeFalse();
        CheckpointProcessRunner.EndedByConsoleInterrupt(sharedConsole: true, 130).ShouldBeFalse();
        CheckpointProcessRunner.EndedByConsoleInterrupt(sharedConsole: true, 0).ShouldBeFalse();
        CheckpointProcessRunner.EndedByConsoleInterrupt(sharedConsole: true, 128).ShouldBeFalse();
    }

    // The runner's own path, with a child that just exits with the interrupt's status (no console event is sent).
    [Test]
    [Timeout(30_000)]
    public void runner_reports_a_shared_console_childs_interrupt_exit_as_cancellation(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("STATUS_CONTROL_C_EXIT is a Windows status");
            return;
        }

        ProcessStartInfo Exit(int code) => new(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            { ArgumentList = { "/d", "/c", "exit " + code.ToString(System.Globalization.CultureInfo.InvariantCulture) } };
        var interrupted = Exit(CheckpointProcessRunner.StatusControlCExit);
        if (CheckpointProcessRunner.ChildNeedsOwnConsole())
            CheckpointProcessRunner.Run(interrupted, 20_000, git: false, cancellationToken).Exit.ShouldBe(CheckpointProcessRunner.StatusControlCExit);
        else
            Should.Throw<CheckpointProcessRunner.ConsoleInterruptedException>(() =>
                CheckpointProcessRunner.Run(interrupted, 20_000, git: false, cancellationToken));
        var plain = CheckpointProcessRunner.Run(Exit(130), 20_000, git: false, cancellationToken);
        plain.Exit.ShouldBe(130);
        plain.TimedOut.ShouldBeFalse();
    }

    // Standard input is a pipe the runner closes at once: a child that reads it to the end finishes at once instead of
    // waiting on the caller's console.
    [Test]
    [Timeout(30_000)]
    public void runner_child_reads_end_of_file_on_standard_input(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("findstr is a Windows program");
            return;
        }

        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "findstr.exe")) { ArgumentList = { "x" } };
        var result = CheckpointProcessRunner.Run(start, 10_000, git: false, cancellationToken);
        result.TimedOut.ShouldBeFalse("the child got end-of-file, not the console");
        result.Exit.ShouldBe(1, "findstr found nothing in an empty input");
        start.RedirectStandardInput.ShouldBeTrue();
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
        // Opened while the holder runs and kept: its exit is waited on through this handle, not looked up by pid.
        using var process = Process.GetProcessById(holder.Pid);
        try
        {
            process.HasExited.ShouldBeFalse();
            holder.ProcessStartUtc.ShouldBe(process.StartTime.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            ChildrenOf(Environment.ProcessId, "dotnet.exe").ShouldContain(holder.Pid, "the holder is this process's child");
            // The holder lives until its lease ends; a console host would start while it initialises. Looked for over
            // its first second of life, measured from its own start time.
            while (DateTime.Now - process.StartTime < TimeSpan.FromSeconds(1))
            {
                ChildrenOf(holder.Pid, "conhost.exe").ShouldBeEmpty("a detached holder has no console host");
                process.WaitForExit(100).ShouldBeFalse("the holder stays alive until its lease ends");
            }
            ChildrenOf(holder.Pid, "conhost.exe").ShouldBeEmpty("a detached holder has no console host");
        }
        finally
        {
            await holder.DisposeAsync();
        }

        process.WaitForExit(10_000).ShouldBeTrue("the holder ends with its lease");
    }

    // The holder starts this process's own dotnet.exe when that is the host; anything else is found as "dotnet".
    [Test]
    public void slot_holder_host_is_the_running_dotnet_when_there_is_one()
    {
        var dotnet = Path.Combine(Path.GetTempPath(), "sdk root", "dotnet.exe");
        ProcessLeaseHolder.HostDotnet(dotnet).ShouldBe(dotnet);
        ProcessLeaseHolder.HostDotnet(Path.Combine(Path.GetTempPath(), "Antiphon.Tests.Checkpoints.exe")).ShouldBe("dotnet");
        ProcessLeaseHolder.HostDotnet("dotnet.exe").ShouldBe("dotnet", "a relative path is searched for, as before");
        ProcessLeaseHolder.HostDotnet(null).ShouldBe("dotnet");
        ProcessLeaseHolder.HostDotnet("").ShouldBe("dotnet");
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
