using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.SessionRunner;

/// <summary>One row of the OS process table: what the census needs to walk a pane's shell children.</summary>
internal sealed record HerdrCensusProcess(int Pid, int ParentPid, string Name);

/// <summary>The OS process table the census reads. Windows only today; tests supply their own.</summary>
internal interface IHerdrProcessTable
{
    /// <summary>Every process with its parent, or null when the table cannot be read.</summary>
    IReadOnlyList<HerdrCensusProcess>? Snapshot();

    /// <summary>The process start time in UTC, or null when it cannot be read (gone, or no access).</summary>
    DateTime? StartedAtUtc(int pid);

    /// <summary>The process argv, or null when its command line cannot be read.</summary>
    IReadOnlyList<string>? Argv(int pid);
}

/// <summary>
/// GitHub #263: herdr's <c>pane.process_info</c> on Windows lists one process per pane: the topmost process herdr recognises
/// as an agent, else the pane shell (0.8.2 and 0.9.x share this code). A nested shell, an editor or a build is never
/// listed, so named-tab placement could take a busy pane for an idle one. The census adds each direct child of the pane
/// shell whose process subtree holds nothing herdr listed: an agent herdr recognised already stands for its own branch
/// (its wrapper, its MCP servers, its git), so close and restart checks that treat extra entries as foreign keep their
/// meaning. It adds only to panes of the herdr it is talking to: the shell must be a child of that herdr process and
/// start after it, and a child must start after the shell, so a reused PID is never counted.
/// </summary>
internal static class HerdrPaneProcessCensus
{
    /// <summary>
    /// Returns <paramref name="info"/> with the census entries appended after herdr's own, or unchanged when the census
    /// cannot vouch for the pane (no shell pid, another herdr's pane, an unreadable table).
    /// </summary>
    public static HerdrPaneProcessInfo Augment(
        HerdrPaneProcessInfo info, int herdrPid, DateTime? herdrStartedAtUtc, IHerdrProcessTable table, out bool ran)
    {
        ran = false;
        if (info.ShellPid is not > 0 || herdrPid <= 0)
            return info;
        var shellPid = info.ShellPid.Value;
        var snapshot = table.Snapshot();
        if (snapshot is null)
            return info;
        var shell = snapshot.FirstOrDefault(p => p.Pid == shellPid);
        if (shell is null || shell.ParentPid != herdrPid)
            return info;
        var shellStarted = table.StartedAtUtc(shellPid);
        if (shellStarted is null || (herdrStartedAtUtc is { } herdrStarted && shellStarted < herdrStarted))
            return info;

        ran = true;
        var listed = (info.ForegroundProcesses ?? []).Select(p => p.Pid).ToHashSet();
        var children = snapshot.Where(p => p.Pid != p.ParentPid).ToLookup(p => p.ParentPid);
        var added = new List<HerdrPaneProcess>();
        foreach (var child in children[shellPid])
        {
            if (child.Pid == shellPid || listed.Contains(child.Pid) || BranchHolds(child.Pid, children, listed))
                continue;
            if (table.StartedAtUtc(child.Pid) is not { } started || started < shellStarted)
                continue;
            var argv = table.Argv(child.Pid);
            added.Add(new HerdrPaneProcess(child.Pid, child.Name, argv is { Count: > 0 } ? argv : [child.Name]));
        }

        return added.Count == 0 ? info : info with { ForegroundProcesses = [.. info.ForegroundProcesses ?? [], .. added] };
    }

    private static bool BranchHolds(int root, ILookup<int, HerdrCensusProcess> children, HashSet<int> listed)
    {
        var seen = new HashSet<int> { root };
        var queue = new Queue<int>([root]);
        while (queue.Count > 0)
        {
            foreach (var next in children[queue.Dequeue()])
            {
                if (listed.Contains(next.Pid))
                    return true;
                if (seen.Add(next.Pid))
                    queue.Enqueue(next.Pid);
            }
        }

        return false;
    }

    /// <summary>The herdr process id and start time from a connection's instance id (<c>pid:startTicksUtc</c>).</summary>
    public static bool TryParseInstance(string? instanceId, out int pid, out DateTime? startedAtUtc)
    {
        pid = 0;
        startedAtUtc = null;
        if (instanceId is null)
            return false;
        var colon = instanceId.IndexOf(':');
        if (!int.TryParse(colon < 0 ? instanceId : instanceId[..colon], out pid) || pid <= 0)
            return false;
        if (colon >= 0 && long.TryParse(instanceId[(colon + 1)..], out var ticks)
            && ticks >= DateTime.MinValue.Ticks && ticks <= DateTime.MaxValue.Ticks)
            startedAtUtc = new DateTime(ticks, DateTimeKind.Utc);
        return true;
    }
}

/// <summary>GitHub #263: the Windows process table (toolhelp snapshot, start times, command lines).</summary>
internal sealed class WindowsHerdrProcessTable : IHerdrProcessTable
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessCommandLineInformation = 60;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    public IReadOnlyList<HerdrCensusProcess>? Snapshot()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid)
            return null;
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (!Process32FirstW(snapshot, ref entry))
            return null;
        var result = new List<HerdrCensusProcess>();
        do { result.Add(new HerdrCensusProcess((int)entry.Pid, (int)entry.ParentPid, entry.Exe)); }
        while (Process32NextW(snapshot, ref entry));
        return Marshal.GetLastWin32Error() == 18 ? result : null;
    }

    public DateTime? StartedAtUtc(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? null : process.StartTime.ToUniversalTime();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    public IReadOnlyList<string>? Argv(int pid)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        using var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle.IsInvalid)
            return null;
        var status = NtQueryInformationProcess(handle, ProcessCommandLineInformation, IntPtr.Zero, 0, out var needed);
        if (status != StatusInfoLengthMismatch || needed <= 0 || needed > 1 << 20)
            return null;
        var buffer = Marshal.AllocHGlobal(needed);
        try
        {
            if (NtQueryInformationProcess(handle, ProcessCommandLineInformation, buffer, needed, out _) != 0)
                return null;
            var text = Marshal.PtrToStructure<UnicodeString>(buffer);
            if (text.Buffer == IntPtr.Zero || text.Length == 0)
                return null;
            return Split(Marshal.PtrToStringUni(text.Buffer, text.Length / 2));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static IReadOnlyList<string>? Split(string commandLine)
    {
        var argv = CommandLineToArgvW(commandLine, out var count);
        if (argv == IntPtr.Zero)
            return null;
        try
        {
            var result = new string[count];
            for (var i = 0; i < count; i++)
                result[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) ?? "";
            return result;
        }
        finally
        {
            LocalFree(argv);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length, MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, Pid;
        public UIntPtr Heap;
        public uint Module, Threads, ParentPid;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Exe;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(SafeProcessHandle process, int informationClass, IntPtr information, int length, out int returned);
    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
}
