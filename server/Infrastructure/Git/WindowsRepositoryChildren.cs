using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Antiphon.Server.Infrastructure.Git;

/// <summary>
/// A job assigned after Process.Start misses early forks. Losing the job name on last handle
/// close is not proof of exit either. Use the kernel's process generations and creator PIDs
/// on Windows versions providing SystemBasicProcessInformation. Older systems fail closed.
/// </summary>
internal static class WindowsRepositoryChildren
{
    [SupportedOSPlatform("windows")]
    internal static RepositoryChildCustody? Capture(string marker)
    {
        if (Scope() is not { } scope || Snapshot() is not { } table) return null;
        return new(scope, Environment.ProcessId, table.Values.Max(p => p.Sequence), 0, marker);
    }

    [SupportedOSPlatform("windows")]
    internal static bool Gone(RepositoryChildCustody custody, int? completedPid)
    {
        if (custody.Group != 0 || Scope() != custody.Scope || Snapshot() is not { } table
            || completedPid is int pid && table.ContainsKey(pid)) return false;
        return NoPossibleSurvivor(table, custody.OwnerPid, custody.Generation);
    }

    // In a surviving tree, its oldest surviving member has a missing (or reused) creator
    // PID. Windows retains that PID after reparenting. Reject *every* such orphan born
    // after the pre-launch snapshot, including unrelated ones. No per-process ancestry walks.
    internal static bool NoPossibleSurvivor(Dictionary<int, Entry> table, int ownerPid, long lastBeforeLaunch)
    {
        if (table.TryGetValue(ownerPid, out var owner) && owner.Sequence <= lastBeforeLaunch) return false;
        foreach (var entry in table.Values)
            if (entry.Sequence > lastBeforeLaunch && (entry.Parent <= 0 || !table.TryGetValue(entry.Parent, out var parent)
                || parent.Sequence >= entry.Sequence)) return false;
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static string? Scope()
    {
        // SystemBootEnvironmentInformation starts with the boot GUID. Accept only the desktop.
        var info = new byte[32];
        if (Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control", "ContainerType", null) is not null
            || NtQuerySystemInformation(90, info, info.Length, out var size) != 0 || size < 16) return null;
        var boot = new Guid(info.AsSpan(0, 16));
        return boot == Guid.Empty ? null : "windows/" + boot;
    }

    internal readonly record struct Entry(int Parent, long Sequence);

    [SupportedOSPlatform("windows")]
    private static Dictionary<int, Entry>? Snapshot()
    {
        // SYSTEM_BASICPROCESS_INFORMATION on 64-bit Windows 11 26100.4770 and later.
        if (!Environment.Is64BitProcess) return null;
        var bytes = new byte[256 * 1024];
        if (NtQuerySystemInformation(252, bytes, bytes.Length, out var size) != 0 || size > bytes.Length) return null;
        var rows = new Dictionary<int, Entry>();
        for (int offset = 0; offset <= size - 48;)
        {
            var next = BitConverter.ToInt32(bytes, offset);
            var pid = BitConverter.ToInt64(bytes, offset + 8);
            var parent = BitConverter.ToInt64(bytes, offset + 16);
            var sequence = BitConverter.ToInt64(bytes, offset + 24);
            if (pid is < 0 or > int.MaxValue || parent is < 0 or > int.MaxValue || sequence < 0
                || !rows.TryAdd((int)pid, new((int)parent, sequence))) return null;
            if (next == 0)
                return rows.TryGetValue(Environment.ProcessId, out var caller) && caller.Sequence > 0 ? rows : null;
            if (next < 48 || next > size - offset) return null;
            offset += next;
        }
        return null;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int informationClass, byte[] buffer, int length, out int returned);
}
