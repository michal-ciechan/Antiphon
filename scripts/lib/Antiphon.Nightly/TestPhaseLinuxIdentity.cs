// lstat/open/fstat for the test-phase evidence, the timing readers and the historical evidence on Linux and macOS.
using System;
using System.Runtime.InteropServices;
using Antiphon.HostCleanup.Checkpoints;
namespace Antiphon.TestPhase {
    // The fields of struct stat that are read here, with the values Linux and macOS give them.
    public struct LinuxStat {
        public ulong Dev;
        public ulong Ino;
        public ulong Nlink;
        public uint Mode;
        public uint Uid;
        public long Size;
        public long MtimeSeconds;
        public long MtimeNanoseconds;
    }

    // struct statx is the same on every architecture. struct stat is not.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    internal struct LinuxStatx {
        [FieldOffset(16)] public uint Nlink;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Ino;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(112)] public long MtimeSeconds;
        [FieldOffset(120)] public uint MtimeNanoseconds;
        [FieldOffset(136)] public uint DevMajor;
        [FieldOffset(140)] public uint DevMinor;
    }

    // The Darwin 64-bit-inode struct stat (arm64, and x86_64 through the $INODE64 entry points).
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    internal struct DarwinStat {
        [FieldOffset(0)] public int Dev;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(6)] public ushort Nlink;
        [FieldOffset(8)] public ulong Ino;
        [FieldOffset(16)] public uint Uid;
        [FieldOffset(48)] public long MtimeSeconds;
        [FieldOffset(56)] public long MtimeNanoseconds;
        [FieldOffset(96)] public long Size;
    }

    // Callers pass the Linux x64 open(2) flag values; on arm64 Linux and on macOS they are translated.
    public static class FileIdentity {
        private static readonly bool Darwin = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
        private static readonly bool DarwinX64 = Darwin && RuntimeInformation.ProcessArchitecture == Architecture.X64;

        public static int LStat(string path, out LinuxStat stat) {
            if (!Darwin) return LinuxStatOf(-100, path, 0x100 | 0x800, out stat); // AT_FDCWD, AT_SYMLINK_NOFOLLOW | AT_NO_AUTOMOUNT, as lstat
            DarwinStat raw;
            int result = DarwinX64 ? DarwinLStatX64(path, out raw) : DarwinLStat(path, out raw);
            stat = FromDarwin(raw);
            return result;
        }

        public static int Open(string path, int flags) {
            if (!Darwin) return LinuxOpen(path, X64OpenFlags.ForThisMachine(flags));
            return DarwinOpen(path, DarwinFlags(flags));
        }

        public static int FStat(int fd, out LinuxStat stat) {
            if (!Darwin) return LinuxStatOf(fd, "", 0x1000, out stat); // AT_EMPTY_PATH
            DarwinStat raw;
            int result = DarwinX64 ? DarwinFStatX64(fd, out raw) : DarwinFStat(fd, out raw);
            stat = FromDarwin(raw);
            return result;
        }

        [DllImport("libc", EntryPoint="close", SetLastError=true)]
        public static extern int Close(int fd);

        private static int LinuxStatOf(int fd, string path, int flags, out LinuxStat stat) {
            LinuxStatx raw;
            int result = Statx(fd, path, flags, 0x7ff, out raw);
            stat = new LinuxStat();
            // The dev_t of struct stat.
            stat.Dev = (raw.DevMinor & 0xffUL) | ((raw.DevMajor & 0xfffUL) << 8)
                | ((raw.DevMinor & ~0xffUL) << 12) | ((raw.DevMajor & ~0xfffUL) << 32);
            stat.Ino = raw.Ino;
            stat.Nlink = raw.Nlink;
            stat.Mode = raw.Mode;
            stat.Uid = raw.Uid;
            stat.Size = (long)raw.Size;
            stat.MtimeSeconds = raw.MtimeSeconds;
            stat.MtimeNanoseconds = raw.MtimeNanoseconds;
            return result;
        }

        private static LinuxStat FromDarwin(DarwinStat raw) {
            var stat = new LinuxStat();
            stat.Dev = (uint)raw.Dev;
            stat.Ino = raw.Ino;
            stat.Nlink = raw.Nlink;
            stat.Mode = raw.Mode;
            stat.Uid = raw.Uid;
            stat.Size = raw.Size;
            stat.MtimeSeconds = raw.MtimeSeconds;
            stat.MtimeNanoseconds = raw.MtimeNanoseconds;
            return stat;
        }

        private static int DarwinFlags(int linux) {
            int darwin = linux & 0x3;                       // O_RDONLY / O_WRONLY / O_RDWR
            if ((linux & 0x40) != 0) darwin |= 0x200;       // O_CREAT
            if ((linux & 0x80) != 0) darwin |= 0x800;       // O_EXCL
            if ((linux & 0x200) != 0) darwin |= 0x400;      // O_TRUNC
            if ((linux & 0x400) != 0) darwin |= 0x8;        // O_APPEND
            if ((linux & 0x800) != 0) darwin |= 0x4;        // O_NONBLOCK
            if ((linux & 0x10000) != 0) darwin |= 0x100000; // O_DIRECTORY
            if ((linux & 0x20000) != 0) darwin |= 0x100;    // O_NOFOLLOW
            if ((linux & 0x80000) != 0) darwin |= 0x1000000; // O_CLOEXEC
            return darwin;
        }

        [DllImport("libc", EntryPoint="statx", SetLastError=true)]
        private static extern int Statx(int fd, string path, int flags, uint mask, out LinuxStatx stat);
        [DllImport("libc", EntryPoint="open", SetLastError=true)]
        private static extern int LinuxOpen(string path, int flags);

        [DllImport("libc", EntryPoint="lstat", SetLastError=true)]
        private static extern int DarwinLStat(string path, out DarwinStat stat);
        [DllImport("libc", EntryPoint="lstat$INODE64", SetLastError=true)]
        private static extern int DarwinLStatX64(string path, out DarwinStat stat);
        [DllImport("libc", EntryPoint="open", SetLastError=true)]
        private static extern int DarwinOpen(string path, int flags);
        [DllImport("libc", EntryPoint="fstat", SetLastError=true)]
        private static extern int DarwinFStat(int fd, out DarwinStat stat);
        [DllImport("libc", EntryPoint="fstat$INODE64", SetLastError=true)]
        private static extern int DarwinFStatX64(int fd, out DarwinStat stat);
    }
}
