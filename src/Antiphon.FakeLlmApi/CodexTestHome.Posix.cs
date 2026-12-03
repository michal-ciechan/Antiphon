using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.FakeLlmApi;

internal static partial class CodexTestHome
{
    internal readonly record struct PosixFileIdentity(ulong Device, ulong Inode, ulong Mount)
    {
        internal bool SameMount(PosixFileIdentity other) => Device == other.Device && Mount == other.Mount;
    }

    private static ResolvedDirectory ResolvePosix(string directory)
    {
        var pointer = RealPath(directory, IntPtr.Zero);
        if (pointer == IntPtr.Zero)
            throw Refusal("the directory final path could not be determined");
        try
        {
            var path = Marshal.PtrToStringUTF8(pointer)
                ?? throw Refusal("the directory final path could not be determined");
            return new ResolvedDirectory(path, path, path, ReadPosixFileIdentity(path));
        }
        finally
        {
            Free(pointer);
        }
    }

    internal static PosixFileIdentity ReadPosixFileIdentity(string path, bool followLinks = false)
    {
        if (OperatingSystem.IsLinux())
            return ReadLinuxIdentity(path, followLinks);

        if (OperatingSystem.IsMacOS())
        {
            const uint deviceAndInode = 0x02000002;
            const uint noFollow = 1;
            const int resultSize = 16;
            var attributes = new MacAttributeList { BitmapCount = 5, Common = deviceAndInode };
            if (GetPathAttributes(path, ref attributes, out var stat, resultSize, followLinks ? 0u : noFollow) == 0
                && stat.Length == resultSize && stat.Inode != 0)
            {
                return new PosixFileIdentity(stat.Device, stat.Inode, Mount: 0);
            }
        }

        throw Refusal("filesystem identity could not be established");
    }

    private static PosixFileIdentity ReadLinuxIdentity(string path, bool followLinks)
    {
        const int pathOnly = 0x200000, closeOnExec = 0x80000, noFollow = 0x20000;
        var fd = OpenPath(path, pathOnly | closeOnExec | (followLinks ? 0 : noFollow));
        if (fd < 0)
            throw Refusal("filesystem identity could not be established");

        using var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        return ReadLinuxIdentity(fd);
    }

    private static PosixFileIdentity ReadLinuxIdentity(int fd)
    {
        const int emptyPath = 0x1000;
        const uint inode = 0x100, mountId = 0x1000;
        if (Statx(fd, "", emptyPath, inode | mountId, out var stat) != 0
            || (stat.Mask & inode) == 0 || stat.Inode == 0)
        {
            throw Refusal("filesystem identity could not be established");
        }

        // Older Linux kernels lack STATX_MNT_ID. Read the mount for the same open descriptor.
        var mount = (stat.Mask & mountId) != 0 && stat.MountId != 0 ? stat.MountId : ReadLinuxMountId(fd);
        return new PosixFileIdentity(((ulong)stat.DeviceMajor << 32) | stat.DeviceMinor, stat.Inode, mount);
    }

    private static ulong ReadLinuxMountId(int fd)
    {
        const string key = "mnt_id:";
        try
        {
            foreach (var line in File.ReadLines("/proc/self/fdinfo/" + fd.ToString(CultureInfo.InvariantCulture)))
            {
                if (line.StartsWith(key, StringComparison.Ordinal)
                    && ulong.TryParse(line.AsSpan(key.Length).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                    && id != 0)
                {
                    return id;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Refusal("filesystem mount identity could not be established");
        }

        throw Refusal("filesystem mount identity could not be established");
    }

    private static string LinuxPathOnFilesystem(ResolvedDirectory directory)
    {
        // mountinfo describes where the mount begins on its underlying filesystem, including bind mounts.
        var prefix = directory.FileIdentity.Mount.ToString(CultureInfo.InvariantCulture) + " ";
        string? entry;
        try
        {
            entry = File.ReadLines("/proc/self/mountinfo").FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Refusal("filesystem mount identity could not be established");
        }

        var device = FormattableString.Invariant($"{directory.FileIdentity.Device >> 32}:{(uint)directory.FileIdentity.Device}");
        if (entry?.Split(' ', 6) is not { Length: 6 } fields || fields[2] != device)
            throw Refusal("filesystem mount identity could not be established");

        var root = UnescapeMountPath(fields[3]);
        var mountPoint = UnescapeMountPath(fields[4]);
        if (!Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(mountPoint)
            || !IsAtOrBelow(directory.Path, mountPoint, windows: false))
        {
            throw Refusal("filesystem mount identity could not be established");
        }

        return Path.GetFullPath(Path.Combine(root, Path.GetRelativePath(mountPoint, directory.Path)));
    }

    private static string UnescapeMountPath(string path)
        => path.Replace(@"\040", " ", StringComparison.Ordinal)
            .Replace(@"\011", "\t", StringComparison.Ordinal)
            .Replace(@"\012", "\n", StringComparison.Ordinal)
            .Replace(@"\134", @"\", StringComparison.Ordinal);

    // The managed profile can follow HOME. Protect the local account's own profile as well.
    private static string? PosixProfileHome()
    {
        const int bufferSize = 16384;
        var buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            var uid = GetEffectiveUserId();
            if (OperatingSystem.IsMacOS())
            {
                if (GetMacPasswordEntry(uid, out var mac, buffer, bufferSize, out var macResult) == 0)
                    return macResult == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(mac.Home);
            }
            else if (GetLinuxPasswordEntry(uid, out var linux, buffer, bufferSize, out var linuxResult) == 0)
            {
                return linuxResult == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(linux.Home);
            }

            throw Refusal("the user profile could not be determined");
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
        [FieldOffset(144)] public ulong MountId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct MacAttributeList
    {
        [FieldOffset(0)] public ushort BitmapCount;
        [FieldOffset(4)] public uint Common;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MacPathAttributes
    {
        public uint Length;
        public uint Device;
        public ulong Inode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxPasswordEntry
    {
        public IntPtr Name;
        public IntPtr Password;
        public uint UserId;
        public uint GroupId;
        public IntPtr Gecos;
        public IntPtr Home;
        public IntPtr Shell;
    }

    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct MacPasswordEntry
    {
        [FieldOffset(48)] public IntPtr Home;
    }

    [DllImport("libc", EntryPoint = "open")]
    private static extern int OpenPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Statx(int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out LinuxStatx stat);

    [DllImport("libc", EntryPoint = "getattrlist")]
    private static extern int GetPathAttributes([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        ref MacAttributeList attributes, out MacPathAttributes output, nuint length, nuint options);

    [DllImport("libc", EntryPoint = "realpath")]
    private static extern IntPtr RealPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr resolved);

    [DllImport("libc", EntryPoint = "free")]
    private static extern void Free(IntPtr pointer);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    [DllImport("libc", EntryPoint = "getpwuid_r")]
    private static extern int GetLinuxPasswordEntry(
        uint uid, out LinuxPasswordEntry entry, IntPtr buffer, nuint length, out IntPtr result);

    [DllImport("libc", EntryPoint = "getpwuid_r")]
    private static extern int GetMacPasswordEntry(
        uint uid, out MacPasswordEntry entry, IntPtr buffer, nuint length, out IntPtr result);
}
