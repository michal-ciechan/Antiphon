using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Antiphon.HostCleanup.Checkpoints;

// libSystem declarations for macOS on arm64 and x86_64. Values are Darwin's, not Linux's.
// x86_64 keeps the legacy 32-bit-inode stat/readdir under the plain names; the 64-bit-inode ABI this file reads is
// exported there as name$INODE64. arm64 only has the 64-bit-inode ABI, under the plain names.
[SupportedOSPlatform("macos")]
internal static class Darwin
{
    internal const int AtFdCwd = -2;
    internal const int AtSymlinkNoFollow = 0x20;
    internal const int AtRemoveDir = 0x80;

    internal const int ORdOnly = 0x0;
    internal const int OWrOnly = 0x1;
    internal const int ORdWr = 0x2;
    internal const int ONonBlock = 0x4;
    internal const int ONoFollow = 0x100;
    internal const int ODirectory = 0x100000;
    internal const int OCloExec = 0x1000000;

    internal const uint SfRestricted = 0x00080000; // <sys/stat.h> st_flags: System Integrity Protection.

    internal const int ENoEnt = 2;
    internal const int ESrch = 3;

    // <sys/proc_info.h> struct proc_bsdinfo (136 bytes): only the fields read here.
    [StructLayout(LayoutKind.Explicit, Size = 136)]
    internal struct BsdInfo
    {
        [FieldOffset(4)] public uint Status;
        [FieldOffset(12)] public uint Pid;
        [FieldOffset(120)] public ulong StartSeconds;
        [FieldOffset(128)] public ulong StartMicroseconds;
    }

    private const int ProcPidTbsdInfo = 3;

    // proc_pidinfo answers the bytes it wrote; anything short of the whole struct is a failure (errno ESRCH: no pid).
    internal static bool ProcessBsdInfo(int pid, out BsdInfo info) =>
        ProcPidInfo(pid, ProcPidTbsdInfo, 0, out info, Marshal.SizeOf<BsdInfo>()) == Marshal.SizeOf<BsdInfo>() && info.Pid == (uint)pid;

    [DllImport("libproc", EntryPoint = "proc_pidinfo", SetLastError = true)]
    private static extern int ProcPidInfo(int pid, int flavor, ulong arg, out BsdInfo buffer, int size);
    internal const int ENotDir = 20;
    internal const int ENotEmpty = 66;

    internal const ushort SIfMt = 0xF000, SIfReg = 0x8000, SIfDir = 0x4000, SIfLnk = 0xA000, SIfIfo = 0x1000, SIfSock = 0xC000;

    private const int FGetPath = 50;
    private const int MaxPathLen = 1024;

    private static readonly bool X64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;

    // struct stat with 64-bit inodes (<sys/stat.h>, __DARWIN_64_BIT_INO_T): 144 bytes on both architectures.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    internal struct Stat
    {
        [FieldOffset(0)] public int Dev;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(6)] public ushort Links;
        [FieldOffset(8)] public ulong Inode;
        [FieldOffset(16)] public uint Uid;
        [FieldOffset(20)] public uint Gid;
        [FieldOffset(24)] public int RDev;
        [FieldOffset(32)] public long AtimeSec;
        [FieldOffset(40)] public long AtimeNsec;
        [FieldOffset(48)] public long MtimeSec;
        [FieldOffset(56)] public long MtimeNsec;
        [FieldOffset(64)] public long CtimeSec;
        [FieldOffset(72)] public long CtimeNsec;
        [FieldOffset(80)] public long BirthSec;
        [FieldOffset(88)] public long BirthNsec;
        [FieldOffset(96)] public long Size;
        [FieldOffset(104)] public long Blocks;
        [FieldOffset(112)] public int BlockSize;
        [FieldOffset(116)] public uint Flags;
        [FieldOffset(120)] public uint Generation;

        public readonly ulong Device => unchecked((uint)Dev);
        public readonly ushort Kind => (ushort)(Mode & SIfMt);
        public readonly long Modified => MtimeSec * 1_000_000_000 + MtimeNsec;
        public readonly long Changed => CtimeSec * 1_000_000_000 + CtimeNsec;
        public readonly long Created => BirthSec * 1_000_000_000 + BirthNsec;
        public readonly FilesystemIdentity Identity => new(Device, Inode, Created);
    }

    internal static int FStatAt(int dirfd, string path, out Stat stat, int flags) =>
        X64 ? FStatAtX64(dirfd, path, out stat, flags) : FStatAtArm64(dirfd, path, out stat, flags);

    internal static int FStat(int fd, out Stat stat) => X64 ? FStatX64(fd, out stat) : FStatArm64(fd, out stat);

    // The names in one directory, read through a duplicate of fd (fdopendir takes ownership of what it is given).
    // "." and ".." are included; the caller filters them.
    internal static List<string> ReadDirectory(int fd)
    {
        var copy = Dup(fd);
        if (copy < 0) throw new IOException("anchored-enumeration-failed: errno=" + Marshal.GetLastPInvokeError());
        var dir = X64 ? FdOpenDirX64(copy) : FdOpenDirArm64(copy);
        if (dir == IntPtr.Zero)
        {
            var error = Marshal.GetLastPInvokeError();
            _ = Close(copy);
            throw new IOException("anchored-enumeration-failed: errno=" + error);
        }
        try
        {
            var names = new List<string>();
            while (true)
            {
                // SetLastError clears errno before the call: NULL with errno 0 is the end of the directory.
                var entry = X64 ? ReadDirX64(dir) : ReadDirArm64(dir);
                if (entry == IntPtr.Zero)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error != 0) throw new IOException("anchored-enumeration-failed: errno=" + error);
                    return names;
                }
                // struct dirent (64-bit inode): d_ino u64 @0, d_seekoff u64 @8, d_reclen u16 @16, d_namlen u16 @18,
                // d_type u8 @20, d_name[1024] @21.
                var length = (ushort)Marshal.ReadInt16(entry, 18);
                if (length is 0 or > 1023) throw new IOException("unverifiable directory entry");
                var bytes = new byte[length];
                Marshal.Copy(IntPtr.Add(entry, 21), bytes, 0, length);
                var name = new UTF8Encoding(false, throwOnInvalidBytes: false).GetString(bytes);
                if (name.Contains('\uFFFD')) throw new IOException("unverifiable directory entry encoding");
                names.Add(name);
            }
        }
        finally { _ = CloseDir(dir); }
    }

    // fcntl(F_GETPATH): the path the kernel has for an open descriptor. fcntl is variadic. Apple arm64 passes every
    // variadic argument on the stack, so the buffer is the ninth argument there, after six ignored register slots;
    // x86_64 passes it in the third register as for a named argument.
    internal static string? DescriptorPath(int fd)
    {
        var buffer = new byte[MaxPathLen];
        var result = X64 ? FcntlPathX64(fd, FGetPath, buffer) : FcntlPathArm64(fd, FGetPath, 0, 0, 0, 0, 0, 0, buffer);
        if (result == -1) return null;
        var end = Array.IndexOf(buffer, (byte)0);
        return end <= 0 ? null : Encoding.UTF8.GetString(buffer, 0, end);
    }

    // kern.bootsessionuuid: a UUID the kernel draws once per boot, as Linux's boot_id.
    internal static string? BootSessionId()
    {
        var length = (nuint)64;
        var buffer = new byte[64];
        if (SysCtlByName("kern.bootsessionuuid", buffer, ref length, IntPtr.Zero, 0) != 0 || length == 0 || length > 64)
            return null;
        var text = Encoding.ASCII.GetString(buffer, 0, (int)length).TrimEnd('\0').Trim();
        return text.Length == 0 ? null : text;
    }

    [DllImport("libc", EntryPoint = "fstatat", SetLastError = true)] private static extern int FStatAtArm64(int dirfd, string path, out Stat stat, int flags);
    [DllImport("libc", EntryPoint = "fstatat$INODE64", SetLastError = true)] private static extern int FStatAtX64(int dirfd, string path, out Stat stat, int flags);
    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)] private static extern int FStatArm64(int fd, out Stat stat);
    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)] private static extern int FStatX64(int fd, out Stat stat);
    [DllImport("libc", EntryPoint = "fdopendir", SetLastError = true)] private static extern IntPtr FdOpenDirArm64(int fd);
    [DllImport("libc", EntryPoint = "fdopendir$INODE64", SetLastError = true)] private static extern IntPtr FdOpenDirX64(int fd);
    [DllImport("libc", EntryPoint = "readdir", SetLastError = true)] private static extern IntPtr ReadDirArm64(IntPtr dir);
    [DllImport("libc", EntryPoint = "readdir$INODE64", SetLastError = true)] private static extern IntPtr ReadDirX64(IntPtr dir);
    [DllImport("libc", EntryPoint = "closedir", SetLastError = true)] private static extern int CloseDir(IntPtr dir);
    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)] private static extern int FcntlPathX64(int fd, int cmd, byte[] buffer);
    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)] private static extern int FcntlPathArm64(int fd, int cmd, nint r2, nint r3, nint r4, nint r5, nint r6, nint r7, byte[] buffer);
    [DllImport("libc", EntryPoint = "sysctlbyname", SetLastError = true)] private static extern int SysCtlByName(string name, byte[] value, ref nuint length, IntPtr newValue, nuint newLength);

    // open and openat are variadic only in their mode argument, which these calls never pass.
    [DllImport("libc", EntryPoint = "open", SetLastError = true)] internal static extern int Open(string path, int flags);
    [DllImport("libc", EntryPoint = "openat", SetLastError = true)] internal static extern int OpenAt(int dirfd, string path, int flags);
    [DllImport("libc", EntryPoint = "close", SetLastError = true)] internal static extern int Close(int fd);
    [DllImport("libc", EntryPoint = "dup", SetLastError = true)] private static extern int Dup(int fd);
    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)] internal static extern int UnlinkAt(int dirfd, string path, int flags);
    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)] internal static extern int MakeDirectory(string path, ushort mode);
    [DllImport("libc", EntryPoint = "ftruncate", SetLastError = true)] internal static extern int FTruncate(int fd, long length);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)] private static extern int FSyncNative(int fd);
    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)] private static extern int FcntlNoArgument(int fd, int cmd);

    // Darwin fsync stops at the drive's cache; F_FULLFSYNC asks the drive to flush it, as Linux fsync guarantees.
    // A filesystem without F_FULLFSYNC (some network and FUSE mounts) still gets fsync.
    internal static int FSync(int fd) => FcntlNoArgument(fd, 51) == 0 ? 0 : FSyncNative(fd);
    [DllImport("libc", EntryPoint = "rename", SetLastError = true)] internal static extern int Rename(string source, string destination);
    [DllImport("libc", EntryPoint = "geteuid")] internal static extern uint GetEuid();
}
