using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.SessionRunner.Contracts;

public static class OwnerPrivateCredentialFile
{
    private const UnixFileMode OwnerMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const ushort OwnerOnlyRegularFile = 0x8000 | (ushort)OwnerMode;
    private const uint FixedDrive = 3, DiskFile = 1;

    public static FileStream Create(string path) => OperatingSystem.IsWindows()
        ? CreateWindows(path)
        : CreatePosix(path);

    private static FileStream CreatePosix(string path)
    {
        var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = OwnerMode,
        });
        try
        {
            if (!OperatingSystem.IsMacOS() || IsMacPrivate(stream.SafeFileHandle.DangerousGetHandle().ToInt32()))
                return stream;
            throw new IOException("The new credential file is not owner-private.");
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static FileStream? OpenRead(string path) => OperatingSystem.IsWindows() ? OpenWindows(path) : OpenPosix(path);

    [SupportedOSPlatform("windows")]
    internal static bool IsFixedWindowsDrive(string path) => GetDriveType(path[..2] + "\\") == FixedDrive;

    [SupportedOSPlatform("windows")]
    private static FileStream CreateWindows(string path)
    {
        if (!RunnerHttpCredentials.IsLocalAbsolutePath(path))
            throw new IOException("The credential file requires a fixed local volume.");

        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        var user = identity.User ?? throw new InvalidOperationException("The current Windows account has no SID.");
        var security = new FileSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        var stream = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.ReadData,
            FileShare.None, 4096, FileOptions.None, security);
        try
        {
            if (IsFixedWindowsFile(stream.SafeFileHandle))
                return stream;
            throw new IOException("The credential file requires a fixed local volume.");
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static FileStream? OpenWindows(string path)
    {
        const uint genericRead = 0x80000000, openExisting = 3, openReparsePoint = 0x00200000;
        const FileShare share = FileShare.ReadWrite | FileShare.Delete;
        const FileAttributes refused = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device;
        var handle = CreateFile(path, genericRead, share, IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (error is 32 or 33)
                throw new IOException("The credential file is locked.", unchecked((int)(0x80070000u | (uint)error)));
            return null;
        }

        FileStream? stream = null;
        try
        {
            if (IsFixedWindowsFile(handle) && GetFileInformationByHandle(handle, out var info)
                && (info.Attributes & refused) == 0 && info.Links == 1)
            {
                stream = new FileStream(handle, FileAccess.Read);
                if (IsWindowsPrivate(stream))
                    return stream;
            }
        }
        catch
        {
            stream?.Dispose();
            handle.Dispose();
            throw;
        }
        stream?.Dispose();
        handle.Dispose();
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static bool IsFixedWindowsFile(SafeFileHandle handle)
    {
        if (GetFileType(handle) != DiskFile)
            return false;

        // The caller's drive letter does not identify the volume after traversing reparse
        // points. Network shares do not have volume GUID paths.
        const uint volumeGuidOpenedPath = 0x1 | 0x8;
        var path = new StringBuilder(260);
        var length = GetFinalPathNameByHandle(handle, path, (uint)path.Capacity, volumeGuidOpenedPath);
        if (length >= path.Capacity && length <= 32768)
        {
            path.EnsureCapacity(checked((int)length + 1));
            length = GetFinalPathNameByHandle(handle, path, (uint)path.Capacity, volumeGuidOpenedPath);
        }
        return length > 0 && length < path.Capacity && IsFixedWindowsHandlePath(path.ToString(), GetDriveType);
    }

    internal static bool IsFixedWindowsHandlePath(string finalPath, Func<string, uint> driveType)
    {
        const string prefix = @"\\?\Volume{";
        var guidEnd = prefix.Length + 36;
        var rootLength = guidEnd + 2;
        return finalPath.Length >= rootLength && finalPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && finalPath[guidEnd] == '}' && finalPath[guidEnd + 1] == '\\'
            && Guid.TryParseExact(finalPath.AsSpan(prefix.Length, 36), "D", out _)
            && driveType(finalPath[..rootLength]) == FixedDrive;
    }

    [SupportedOSPlatform("windows")]
    private static bool IsWindowsPrivate(FileStream stream)
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        var descriptor = new RawSecurityDescriptor(stream.GetAccessControl().GetSecurityDescriptorBinaryForm(), 0);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        return identity.User is { } user && (descriptor.Owner == user || descriptor.Owner == system || descriptor.Owner == administrators)
            && descriptor.DiscretionaryAcl is { } acl
            && acl.Cast<GenericAce>().All(ace => ace is QualifiedAce rule
                && (rule.AceQualifier == AceQualifier.AccessDenied
                    || rule.AceQualifier == AceQualifier.AccessAllowed
                    && (rule.SecurityIdentifier == user || rule.SecurityIdentifier == system || rule.SecurityIdentifier == administrators)));
    }

    private static FileStream? OpenPosix(string path)
    {
        // O_NONBLOCK keeps a substituted FIFO from blocking admission. Validate the same
        // descriptor the reader consumes, including its type, owner and permission bits.
        const int sharedNonBlockingLock = 1 | 4;
        var mac = OperatingSystem.IsMacOS();
        if (!mac && !OperatingSystem.IsLinux())
            return null;
        const int macReadFlags = 0x4 | 0x01000000 | 0x100; // O_NONBLOCK | O_CLOEXEC | O_NOFOLLOW
        const int linuxNonBlockingCloseOnExec = 0x800 | 0x80000;
        var linuxNoFollow = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64 ? 0x8000 : 0x20000;
        var fd = Open(path, mac ? macReadFlags : linuxNonBlockingCloseOnExec | linuxNoFollow);
        if (fd < 0)
            return null;
        var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        try
        {
            if ((mac ? IsMacPrivate(fd) : IsLinuxPrivate(fd))
                && Flock(fd, sharedNonBlockingLock) == 0)
                return new SharedLockStream(handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
        handle.Dispose();
        return null;
    }

    // flock belongs to the open file description, and a child forked meanwhile keeps a copy of it
    // until it execs. close() alone would leave the shared lock to that copy (CARD-2729, as CARD-2726).
    private sealed class SharedLockStream(SafeFileHandle handle) : FileStream(handle, FileAccess.Read)
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing && !handle.IsClosed)
                Flock(handle, 8); // LOCK_UN
            base.Dispose(disposing);
        }
    }

    private static bool IsLinuxPrivate(int fd)
    {
        const int emptyPath = 0x1000;
        const uint typeModeLinksUid = 0x0f;
        return Statx(fd, "", emptyPath, typeModeLinksUid, out var stat) == 0
            && (stat.Mask & typeModeLinksUid) == typeModeLinksUid
            && stat.Uid == GetEffectiveUid() && stat.Mode == OwnerOnlyRegularFile && stat.Links == 1;
    }

    private static bool IsMacPrivate(int fd)
    {
        const int fileSecAcl = 5;
        var security = FileSecInit();
        if (security == IntPtr.Zero)
            return false;
        try
        {
            // Darwin's 64-bit inode ABI has an explicit symbol suffix on Intel.
            var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? MacFstatX64(fd, out var stat, security)
                : MacFstat(fd, out stat, security);
            return result == 0 && stat.Uid == GetEffectiveUid() && stat.Mode == OwnerOnlyRegularFile && stat.Links == 1
                && FileSecQueryProperty(security, fileSecAcl, out var hasAcl) == 0 && hasAcl == 0;
        }
        finally
        {
            FileSecFree(security);
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct MacStat
    {
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(6)] public ushort Links;
        [FieldOffset(16)] public uint Uid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(28)] public ushort Mode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsFileInformation
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(SafeFileHandle handle);

    [DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveType(string root);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out WindowsFileInformation info);

    [DllImport("libc", EntryPoint = "open")]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Statx(int fd, string path, int flags, uint mask, out LinuxStat stat);

    [DllImport("libc", EntryPoint = "fstatx_np")]
    private static extern int MacFstat(int fd, out MacStat stat, IntPtr security);

    [DllImport("libc", EntryPoint = "fstatx_np$INODE64")]
    private static extern int MacFstatX64(int fd, out MacStat stat, IntPtr security);

    [DllImport("libc", EntryPoint = "filesec_init")]
    private static extern IntPtr FileSecInit();

    [DllImport("libc", EntryPoint = "filesec_query_property")]
    private static extern int FileSecQueryProperty(IntPtr security, int property, out int present);

    [DllImport("libc", EntryPoint = "filesec_free")]
    private static extern void FileSecFree(IntPtr security);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUid();

    [DllImport("libc", EntryPoint = "flock")]
    private static extern int Flock(int fd, int operation);

    [DllImport("libc", EntryPoint = "flock")]
    private static extern int Flock(SafeFileHandle handle, int operation);
}
