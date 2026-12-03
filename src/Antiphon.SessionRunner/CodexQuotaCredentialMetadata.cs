using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.SessionRunner;

/// <summary>Filesystem identity and link count without opening credentials for data access.</summary>
internal readonly record struct CodexQuotaCredentialMetadata(
    CodexQuotaCredentialMetadata.FileIdentity Identity, uint LinkCount)
{
    internal readonly record struct FileIdentity(ulong Volume, ulong Low, ulong High = 0);

    internal static CodexQuotaCredentialMetadata? Read(string path, bool followLink)
    {
        if (OperatingSystem.IsLinux())
            return ReadLinux(path, followLink);
        if (OperatingSystem.IsWindows())
            return ReadWindows(path, followLink);
        throw new PlatformNotSupportedException("Standing Codex quota credential identity is unavailable.");
    }

    private static CodexQuotaCredentialMetadata? ReadLinux(string path, bool followLink)
    {
        const int cwd = -100, noFollow = 0x100;
        const uint required = 0x105; // STATX_TYPE | STATX_NLINK | STATX_INO
        // Device and inode identify the same file across bind mounts.
        if (Statx(cwd, path, followLink ? 0 : noFollow, required, out var stat) != 0)
        {
            if (Marshal.GetLastPInvokeError() == 2) // ENOENT
                return null;
            throw new IOException("Standing Codex quota credential metadata is unavailable.");
        }
        if ((stat.Mask & required) != required || (stat.Mode & 0xf000) != 0x8000 || stat.Links == 0)
            throw new IOException("Standing Codex quota credentials require identifiable regular files.");

        return new(new(((ulong)stat.DeviceMajor << 32) | stat.DeviceMinor, stat.Inode), stat.Links);
    }

    private static CodexQuotaCredentialMetadata? ReadWindows(string path, bool followLink)
    {
        const uint readAttributes = 0x80, shareAll = 7, openExisting = 3;
        const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        using var handle = CreateFileW(path, readAttributes, shareAll, IntPtr.Zero, openExisting,
            backupSemantics | (followLink ? 0 : openReparsePoint), IntPtr.Zero);
        if (handle.IsInvalid)
        {
            if (Marshal.GetLastPInvokeError() is 2 or 3) // ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND
                return null;
            throw new IOException("Standing Codex quota credential metadata is unavailable.");
        }

        const uint disk = 1, nonRegular = (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device);
        const int fileIdInfo = 18;
        if (GetFileType(handle) != disk || !GetFileInformationByHandle(handle, out var info)
            || (info.Attributes & nonRegular) != 0 || info.Links == 0
            || !GetFileInformationByHandleEx(handle, fileIdInfo, out var id, (uint)Marshal.SizeOf<WindowsFileId>()))
            throw new IOException("Standing Codex quota credentials require identifiable regular files.");

        return new(new(id.Volume, id.Low, id.High), info.Links);
    }

    // statx has a stable 256-byte ABI.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
    }

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct WindowsFileInformation
    {
        [FieldOffset(0)] public uint Attributes;
        [FieldOffset(40)] public uint Links;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsFileId
    {
        public ulong Volume;
        public ulong Low;
        public ulong High;
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask,
        out LinuxStat stat);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(SafeFileHandle file);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out WindowsFileInformation info);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass,
        out WindowsFileId id, uint size);
}
