using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.SessionRunner.Contracts;

public static class OwnerPrivateCredentialFile
{
    private const UnixFileMode OwnerMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const FileShare ReadShare = FileShare.ReadWrite | FileShare.Delete;

    public static FileStream Create(string path) => OperatingSystem.IsWindows()
        ? CreateWindows(path)
        : new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = OwnerMode,
        });

    internal static FileStream? OpenRead(string path)
    {
        if (OperatingSystem.IsLinux())
            return OpenLinux(path);
        if (!OperatingSystem.IsWindows()
            || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            return null;
        var stream = File.Open(path, FileMode.Open, FileAccess.Read, ReadShare);
        try
        {
            if (IsWindowsPrivate(stream))
                return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        stream.Dispose();
        return null;
    }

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
        const uint typeModeUid = 0x0b;
        var noFollow = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64 ? 0x8000 : 0x20000;
        var fd = Open(path, nonBlocking | closeOnExec | noFollow);
        if (fd < 0)
            return null;
        var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        try
        {
            if (Statx(fd, "", emptyPath, typeModeUid, out var stat) == 0 && (stat.Mask & typeModeUid) == typeModeUid
                && stat.Uid == GetEffectiveUid() && stat.Mode == (0x8000 | (int)OwnerMode))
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
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc", EntryPoint = "open")]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Statx(int fd, string path, int flags, uint mask, out LinuxStat stat);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUid();
}
