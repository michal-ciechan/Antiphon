using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.HostCleanup.Checkpoints;

public sealed partial class LinuxCheckpointNativePlatform
{
    public override IReadOnlyList<AnchoredChild> ListAnchored(string directory) => ListAnchoredLinux(directory);

    public override void UnlinkAnchored(string directory, string name, bool directoryEntry, ulong device, ulong inode) =>
        UnlinkAnchoredLinux(directory, name, directoryEntry, device, inode);

    public override void TruncateAnchored(string directory, string name, long length)
    {
        if (length < 0) throw new IOException("anchored-path-unsafe");
        TruncateAnchoredLinux(directory, name, length);
    }

    // O_DIRECTORY|O_NOFOLLOW|O_CLOEXEC. A symlink component fails the walk (ELOOP)
    // before any unlinkat. Kernel 4.15 has no openat2 RESOLVE_NO_SYMLINKS.
    private const int LinuxDirectoryNoFollow = 0x10000 | 0x20000 | 0x80000;

    private IReadOnlyList<AnchoredChild> ListAnchoredLinux(string directory)
    {
        var fd = OpenNoFollowChain(directory);
        try
        {
            var names = new List<string>();
            foreach (var entry in Directory.EnumerateFileSystemEntries("/proc/self/fd/" + fd))
            {
                var name = Path.GetFileName(entry);
                if (!AnchoredDelete.IncludeListedName(windows: false, name)) continue;
                names.Add(name);
            }
            var children = new List<AnchoredChild>(names.Count);
            foreach (var name in names)
            {
                if (Statx(fd, name, 0x100, 0x3CF, out var stat) != 0)
                    throw AnchoredFailure("anchored-entry-stat-failed", Marshal.GetLastPInvokeError());
                if ((stat.Mask & 0x3CF) != 0x3CF)
                    throw new IOException("anchored-entry-stat-failed");
                var kind = KindFromMode(stat.Mode);
                children.Add(new AnchoredChild(name, kind, kind == "file" ? CheckedSize(stat.Size) : 0,
                    LinuxDevice(stat), stat.Inode));
            }
            return children;
        }
        finally { _ = CloseNative(fd); }
    }

    private void UnlinkAnchoredLinux(string directory, string name, bool directoryEntry, ulong device, ulong inode)
    {
        if (!AnchoredDelete.EntryNameSafe(windows: false, name) || name is "." or "..")
            throw new IOException("anchored-path-unsafe");
        var fd = OpenNoFollowChain(directory);
        try
        {
            // AT_SYMLINK_NOFOLLOW. FIFO, socket and symlink names are not opened.
            if (Statx(fd, name, 0x100, 0x3CF, out var stat) != 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                // File.Delete tolerated a name that vanished after it was listed.
                if (!directoryEntry && errno == 2) return;
                throw AnchoredFailure("anchored-entry-stat-failed", errno);
            }
            if ((stat.Mask & 0x3CF) != 0x3CF)
                throw new IOException("anchored-entry-stat-failed");
            if (inode != 0 && (LinuxDevice(stat) != device || stat.Inode != inode))
                throw new IOException("anchored-identity-changed");
            var isDirectory = (stat.Mode & 0xF000) == 0x4000;
            if (directoryEntry != isDirectory)
                throw new IOException(directoryEntry ? "anchored-not-directory" : "anchored-not-leaf");
            if (UnlinkAt(fd, name, directoryEntry ? 0x200 : 0) != 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                if (!directoryEntry && errno == 2) return;
                throw AnchoredFailure("anchored-unlink-failed", errno);
            }
        }
        finally { _ = CloseNative(fd); }
    }

    private void TruncateAnchoredLinux(string directory, string name, long length)
    {
        if (!AnchoredDelete.EntryNameSafe(windows: false, name) || name is "." or "..")
            throw new IOException("anchored-path-unsafe");
        var fd = OpenNoFollowChain(directory);
        try
        {
            if (Statx(fd, name, 0x100, 0x3CF, out var stat) != 0)
                throw AnchoredFailure("anchored-entry-stat-failed", Marshal.GetLastPInvokeError());
            if ((stat.Mask & 0x3CF) != 0x3CF)
                throw new IOException("anchored-entry-stat-failed");
            if ((stat.Mode & 0xF000) != 0x8000 || length > CheckedSize(stat.Size))
                throw new IOException("anchored-not-file");
            // O_WRONLY|O_NOFOLLOW|O_NONBLOCK|O_CLOEXEC. A raced FIFO must not block.
            var file = OpenAt(fd, name, 1 | 0x20000 | 0x800 | 0x80000);
            if (file < 0) throw AnchoredFailure("anchored-open-failed", Marshal.GetLastPInvokeError());
            try
            {
                if (Statx(file, "", 0x1000, 0x3CF, out var opened) != 0 || (opened.Mode & 0xF000) != 0x8000)
                    throw new IOException("anchored-not-file");
                // STATX_NLINK is 0x4. A second link names the same bytes outside this root.
                if ((opened.Mask & 0x4) == 0 || opened.Links != 1)
                    throw new AnchoredHardLinkException();
                if (FTruncate(file, length) != 0)
                    throw AnchoredFailure("anchored-truncate-failed", Marshal.GetLastPInvokeError());
                // Preserve durable truncation. A crash must not restore the reclaimed bytes.
                if (Fsync(file) != 0)
                    throw AnchoredFailure("anchored-truncate-failed", Marshal.GetLastPInvokeError());
            }
            finally { _ = CloseNative(file); }
        }
        finally { _ = CloseNative(fd); }
    }

    private static int OpenNoFollowChain(string directory)
    {
        if (directory.Length == 0 || directory[0] != '/')
            throw new IOException("anchored-path-unsafe");
        var fd = OpenAt(-100, "/", LinuxDirectoryNoFollow);
        if (fd < 0) throw AnchoredFailure("anchored-open-failed", Marshal.GetLastPInvokeError());
        try
        {
            foreach (var component in directory.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (component is "." or ".." || !AnchoredDelete.EntryNameSafe(windows: false, component))
                    throw new IOException("anchored-path-unsafe");
                var next = OpenAt(fd, component, LinuxDirectoryNoFollow);
                if (next < 0) throw AnchoredFailure("anchored-open-failed", Marshal.GetLastPInvokeError());
                if (Statx(next, "", 0x1000, 0x3CF, out var stat) != 0 || (stat.Mode & 0xF000) != 0x4000)
                {
                    _ = CloseNative(next);
                    throw new IOException("anchored-open-failed");
                }
                _ = CloseNative(fd);
                fd = next;
            }
            return fd;
        }
        catch
        {
            _ = CloseNative(fd);
            throw;
        }
    }

    private static string KindFromMode(ushort mode) => (mode & 0xF000) switch
    {
        0x8000 => "file",
        0x4000 => "directory",
        0xA000 => "symlink",
        0x1000 => "fifo",
        0xC000 => "socket",
        _ => "other",
    };

    private static long CheckedSize(ulong size) =>
        size > long.MaxValue ? throw new IOException("anchored-entry-stat-failed") : (long)size;

    private static ulong LinuxDevice(LinuxStatx stat) => ((ulong)stat.DevMajor << 32) | stat.DevMinor;

    // EPERM, EACCES and EROFS are what File.Delete reports as UnauthorizedAccessException.
    private static Exception AnchoredFailure(string what, int errno) =>
        errno is 1 or 13 or 30
            ? new UnauthorizedAccessException(what + ": errno=" + errno)
            : new IOException(what + ": errno=" + errno);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(int dirfd, string path, int flags);

    [DllImport("libc", EntryPoint = "ftruncate", SetLastError = true)]
    private static extern int FTruncate(int fd, long length);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(int fd);
}
