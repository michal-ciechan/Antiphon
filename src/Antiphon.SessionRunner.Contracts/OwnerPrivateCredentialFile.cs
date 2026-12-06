using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.SessionRunner.Contracts;

public static class OwnerPrivateCredentialFile
{
    private const UnixFileMode OwnerMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static FileStream Create(string path) => OperatingSystem.IsWindows()
        ? CreateWindows(path)
        : new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = OwnerMode,
        });

    internal static FileStream? OpenRead(string path) => OperatingSystem.IsLinux() ? OpenLinux(path)
        : OperatingSystem.IsWindows() ? OpenWindows(path) : null;

    [SupportedOSPlatform("windows")]
    private static FileStream CreateWindows(string path)
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        var user = identity.User ?? throw new InvalidOperationException("The current Windows account has no SID.");
        var security = new FileSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.ReadData,
            FileShare.None, 4096, FileOptions.None, security);
    }

    [SupportedOSPlatform("windows")]
    private static FileStream? OpenWindows(string path)
    {
        const uint genericRead = 0x80000000, openExisting = 3, openReparsePoint = 0x00200000, disk = 1;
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
            if (GetFileType(handle) == disk && GetFileInformationByHandle(handle, out var info)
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

    private static FileStream? OpenLinux(string path)
    {
        // O_NONBLOCK keeps a substituted FIFO from blocking admission. Validate the same
        // descriptor the reader consumes, including its type, owner and permission bits.
        const int nonBlocking = 0x800, closeOnExec = 0x80000, emptyPath = 0x1000;
        const uint typeModeLinksUid = 0x0f;
        const int sharedNonBlockingLock = 1 | 4;
        var noFollow = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64 ? 0x8000 : 0x20000;
        var fd = Open(path, nonBlocking | closeOnExec | noFollow);
        if (fd < 0)
            return null;
        var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        try
        {
            if (Statx(fd, "", emptyPath, typeModeLinksUid, out var stat) == 0 && (stat.Mask & typeModeLinksUid) == typeModeLinksUid
                && stat.Uid == GetEffectiveUid() && stat.Mode == (0x8000 | (int)OwnerMode) && stat.Links == 1
                && Flock(fd, sharedNonBlockingLock) == 0)
                return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
        handle.Dispose();
        return null;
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

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out WindowsFileInformation info);

    [DllImport("libc", EntryPoint = "open")]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Statx(int fd, string path, int flags, uint mask, out LinuxStat stat);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUid();

    [DllImport("libc", EntryPoint = "flock")]
    private static extern int Flock(int fd, int operation);
}
