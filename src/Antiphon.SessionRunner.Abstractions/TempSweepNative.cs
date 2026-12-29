using System.Runtime.InteropServices;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.SessionRunner;

// Moved verbatim from RunnerTempSweep.cs (Herdr/Codex extraction slice 15): RunnerWorkspaceNoFollowDelete,
// which the Codex quota probe also uses, reads it.
/// <summary>CARD-1677 S2. lstat-equivalent owner and type (statx with AT_SYMLINK_NOFOLLOW) and the effective uid; Linux only.</summary>
internal static class TempSweepNative
{
    private const int AtFdCwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const uint TypeModeUid = 0x1 | 0x2 | 0x8;
    private static int _useDescriptorMountId;

    /// <summary>The owner uid of the path itself (never its link target); null when it cannot be read or off Linux.</summary>
    internal static int? LstatUid(string path) =>
        LstatOwnerAndMode(path) is { Uid: <= int.MaxValue } entry ? (int)entry.Uid : null;

    internal static (uint Uid, ushort Mode)? LstatOwnerAndMode(string path)
    {
        if (!OperatingSystem.IsLinux())
            return null;
        if (Statx(AtFdCwd, path, AtSymlinkNoFollow, TypeModeUid, out var stat) != 0 || (stat.Mask & TypeModeUid) != TypeModeUid)
            return null;
        return (stat.Uid, stat.Mode);
    }

    /// <summary>The file type bits (<c>S_IFMT</c>) of the path itself; -1 when unreadable or off Linux.</summary>
    internal static int LstatKind(string path)
    {
        if (!OperatingSystem.IsLinux())
            return -1;
        if (Statx(AtFdCwd, path, AtSymlinkNoFollow, TypeModeUid, out var stat) != 0 || (stat.Mask & 0x1) == 0)
            return -1;
        return stat.Mode & 0xF000;
    }

    // Stat each name once. Linux 4.15 needs the descriptor fallback only for directory descent.
    internal static (int Kind, uint Links, long Size, ulong? Mount) SlotEntry(string path)
    {
        const uint fields = 0x1 | 0x4 | 0x200;
        const uint mountId = 0x1000;
        if (Statx(AtFdCwd, path, AtSymlinkNoFollow, fields | mountId, out var stat) != 0
            || (stat.Mask & fields) != fields || stat.Links == 0)
            throw new IOException("Slot entry metadata unavailable.");
        var kind = stat.Mode & 0xF000;
        ulong? mount = (stat.Mask & mountId) != 0 ? stat.MountId : null;
        if (kind == 0x4000 && mount is null)
            mount = DescriptorMountId(AtFdCwd, path) ?? throw new IOException("Slot directory mount unavailable.");
        return (kind, stat.Links, checked((long)stat.Size), mount);
    }

    internal static int EffectiveUid() => OperatingSystem.IsLinux() ? (int)GetEuid() : -1;

    internal static ulong? MountId(int fd, string name)
    {
        const uint mountId = 0x1000;
        const int atEmptyPath = 0x1000;
        if (Volatile.Read(ref _useDescriptorMountId) == 0)
        {
            if (Statx(fd, name, AtSymlinkNoFollow | atEmptyPath, mountId, out var stat) != 0)
                return null;
            if ((stat.Mask & mountId) != 0)
                return stat.MountId;
            Volatile.Write(ref _useDescriptorMountId, 1);
        }

        return DescriptorMountId(fd, name);
    }

    internal static ulong? DescriptorMountId(int fd, string name)
    {
        // Linux 4.15 has statx without STATX_MNT_ID. O_PATH pins any kind
        // of entry without reading it or following a symlink or opening a FIFO for I/O.
        if (name.Length == 0)
            return DescriptorMountId(fd);
        if (!LinuxOpenFlags.Known)
            return null;
        using var entry = new SafeFileHandle((IntPtr)OpenAt(fd, name,
            LinuxOpenFlags.PathOnly | LinuxOpenFlags.NoFollow | LinuxOpenFlags.CloseOnExec), ownsHandle: true);
        return entry.IsInvalid ? null : DescriptorMountId(entry.DangerousGetHandle().ToInt32());
    }

    private static ulong? DescriptorMountId(int fd)
    {
        try
        {
            const string field = "mnt_id:";
            foreach (var line in File.ReadLines($"/proc/self/fdinfo/{fd}"))
                if (line.StartsWith(field, StringComparison.Ordinal))
                    return ulong.TryParse(line.AsSpan(field.Length).Trim(), out var id) ? id : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(144)] public ulong MountId;
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int fd, string path, int flags, uint mask, out LinuxStatx stat);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(int fd, string path, int flags);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEuid();
}
