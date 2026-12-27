// lstat/open/fstat for the test-phase evidence, the timing readers and the historical evidence on Linux and macOS.
using System;
using System.Runtime.InteropServices;
using Antiphon.HostCleanup.Checkpoints;
namespace Antiphon.TestPhase {
    // The Linux x86_64 struct stat. On macOS FileIdentity fills the same fields from the Darwin struct stat.
    [StructLayout(LayoutKind.Sequential)]
    public struct LinuxStat {
        public ulong Dev;
        public ulong Ino;
        public ulong Nlink;
        public uint Mode;
        public uint Uid;
        public uint Gid;
        public int Pad0;
        public ulong Rdev;
        public long Size;
        public ulong A; public ulong B; public ulong C; public ulong D;
        public ulong E; public ulong F; public ulong G; public ulong H;
        public ulong I; public ulong J; public ulong K; public ulong L;
    }

    // The Darwin 64-bit-inode struct stat (arm64, and x86_64 through the $INODE64 entry points).
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    internal struct DarwinStat {
        [FieldOffset(0)] public int Dev;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(6)] public ushort Nlink;
        [FieldOffset(8)] public ulong Ino;
        [FieldOffset(16)] public uint Uid;
        [FieldOffset(20)] public uint Gid;
        [FieldOffset(24)] public int Rdev;
        [FieldOffset(96)] public long Size;
    }

    // Callers pass the Linux x64 open(2) flag values; on arm64 Linux and on macOS they are translated.
    public static class FileIdentity {
        private static readonly bool Darwin = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
        private static readonly bool DarwinX64 = Darwin && RuntimeInformation.ProcessArchitecture == Architecture.X64;

        public static int LStat(string path, out LinuxStat stat) {
            if (!Darwin) return LinuxLStat(path, out stat);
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
            if (!Darwin) return LinuxFStat(fd, out stat);
            DarwinStat raw;
            int result = DarwinX64 ? DarwinFStatX64(fd, out raw) : DarwinFStat(fd, out raw);
            stat = FromDarwin(raw);
            return result;
        }

        [DllImport("libc", EntryPoint="close", SetLastError=true)]
        public static extern int Close(int fd);

        private static LinuxStat FromDarwin(DarwinStat raw) {
            var stat = new LinuxStat();
            stat.Dev = (uint)raw.Dev;
            stat.Ino = raw.Ino;
            stat.Nlink = raw.Nlink;
            stat.Mode = raw.Mode;
            stat.Uid = raw.Uid;
            stat.Gid = raw.Gid;
            stat.Rdev = (uint)raw.Rdev;
            stat.Size = raw.Size;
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

        [DllImport("libc", EntryPoint="lstat", SetLastError=true)]
        private static extern int LinuxLStat(string path, out LinuxStat stat);
        [DllImport("libc", EntryPoint="open", SetLastError=true)]
        private static extern int LinuxOpen(string path, int flags);
        [DllImport("libc", EntryPoint="fstat", SetLastError=true)]
        private static extern int LinuxFStat(int fd, out LinuxStat stat);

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
