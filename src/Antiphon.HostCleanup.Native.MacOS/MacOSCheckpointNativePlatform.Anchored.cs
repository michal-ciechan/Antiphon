using System.Runtime.InteropServices;
using static Antiphon.HostCleanup.Checkpoints.Darwin;

namespace Antiphon.HostCleanup.Checkpoints;

// The Linux project's anchored operations on Darwin calls: every component is opened O_DIRECTORY|O_NOFOLLOW relative to
// its parent descriptor, every entry is statted without following it, and every unlink is relative to the descriptor
// that was checked. Darwin openat has no RESOLVE_NO_SYMLINKS either, so the walk itself is the guarantee.
public sealed partial class MacOSCheckpointNativePlatform
{
    private const int DirectoryNoFollow = ODirectory | ONoFollow | OCloExec;

    public override void DeleteAnchored(string path, FilesystemIdentity expectedEntry, bool directory)
    {
        var parent = Path.GetDirectoryName(path);
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(parent) || !AnchoredDelete.EntryNameSafe(windows: false, name))
            throw new IOException("anchored-path-unsafe");
        // A swapped symlink at the parent fails here (ELOOP) and is not deleted.
        var fd = Open(SystemLinksResolved(parent), DirectoryNoFollow);
        if (fd < 0) throw new IOException("anchored-open-failed: " + Errno(Marshal.GetLastPInvokeError()));
        try
        {
            if (FStat(fd, out var parentStat) != 0)
                throw new IOException("anchored-parent-stat-failed: " + Errno(Marshal.GetLastPInvokeError()));
            if (FStatAt(fd, name, out var entry, AtSymlinkNoFollow) != 0)
                throw new IOException("anchored-entry-stat-failed: " + Errno(Marshal.GetLastPInvokeError()));
            if (!AnchoredDelete.Allowed(true, parentStat.Kind == SIfDir, false, expectedEntry, entry.Identity, entry.Kind == SIfLnk))
                throw new IOException("anchored-identity-mismatch");
            if (UnlinkAt(fd, name, directory ? AtRemoveDir : 0) != 0)
                throw new IOException("anchored-unlink-failed: " + Errno(Marshal.GetLastPInvokeError()));
        }
        finally { _ = Close(fd); }
    }

    public override IReadOnlyList<AnchoredChild> ListAnchored(string directory)
    {
        var fd = OpenNoFollowChain(directory);
        try
        {
            var names = new List<string>();
            foreach (var name in ReadDirectory(fd))
            {
                if (!AnchoredDelete.IncludeListedName(windows: false, name)) continue;
                names.Add(name);
            }
            var children = new List<AnchoredChild>(names.Count);
            foreach (var name in names)
            {
                if (FStatAt(fd, name, out var stat, AtSymlinkNoFollow) != 0)
                    throw AnchoredFailure("anchored-entry-stat-failed", Marshal.GetLastPInvokeError());
                var kind = KindFromMode(stat.Mode);
                children.Add(new AnchoredChild(name, kind, kind == "file" ? CheckedSize(stat.Size) : 0, stat.Device, stat.Inode));
            }
            return children;
        }
        finally { _ = Close(fd); }
    }

    public override void UnlinkAnchored(string directory, string name, bool directoryEntry, ulong device, ulong inode)
    {
        if (!AnchoredDelete.EntryNameSafe(windows: false, name) || name is "." or "..")
            throw new IOException("anchored-path-unsafe");
        var fd = OpenNoFollowChain(directory);
        try
        {
            // FIFO, socket and symlink names are statted, never opened.
            if (FStatAt(fd, name, out var stat, AtSymlinkNoFollow) != 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                // File.Delete tolerated a name that vanished after it was listed.
                if (!directoryEntry && errno == ENoEnt) return;
                throw AnchoredFailure("anchored-entry-stat-failed", errno);
            }
            if (inode != 0 && (stat.Device != device || stat.Inode != inode))
                throw new IOException("anchored-identity-changed");
            var isDirectory = stat.Kind == SIfDir;
            if (directoryEntry != isDirectory)
                throw new IOException(directoryEntry ? "anchored-not-directory" : "anchored-not-leaf");
            if (UnlinkAt(fd, name, directoryEntry ? AtRemoveDir : 0) != 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                if (!directoryEntry && errno == ENoEnt) return;
                throw AnchoredFailure("anchored-unlink-failed", errno);
            }
        }
        finally { _ = Close(fd); }
    }

    public override void TruncateAnchored(string directory, string name, long length)
    {
        if (length < 0) throw new IOException("anchored-path-unsafe");
        if (!AnchoredDelete.EntryNameSafe(windows: false, name) || name is "." or "..")
            throw new IOException("anchored-path-unsafe");
        var fd = OpenNoFollowChain(directory);
        try
        {
            if (FStatAt(fd, name, out var stat, AtSymlinkNoFollow) != 0)
                throw AnchoredFailure("anchored-entry-stat-failed", Marshal.GetLastPInvokeError());
            if (stat.Kind != SIfReg || length > CheckedSize(stat.Size))
                throw new IOException("anchored-not-file");
            // A raced FIFO must not block, and a raced symlink is refused.
            var file = OpenAt(fd, name, OWrOnly | ONoFollow | ONonBlock | OCloExec);
            if (file < 0) throw AnchoredFailure("anchored-open-failed", Marshal.GetLastPInvokeError());
            try
            {
                if (FStat(file, out var opened) != 0 || opened.Kind != SIfReg)
                    throw new IOException("anchored-not-file");
                // A second link names the same bytes outside this root.
                if (opened.Links != 1)
                    throw new AnchoredHardLinkException();
                if (FTruncate(file, length) != 0)
                    throw AnchoredFailure("anchored-truncate-failed", Marshal.GetLastPInvokeError());
                // Preserve durable truncation. A crash must not restore the reclaimed bytes.
                if (FSync(file) != 0)
                    throw AnchoredFailure("anchored-truncate-failed", Marshal.GetLastPInvokeError());
            }
            finally { _ = Close(file); }
        }
        finally { _ = Close(fd); }
    }

    // Open directory one component at a time from "/", each with O_NOFOLLOW, after resolving only the system links.
    private static int OpenNoFollowChain(string directory)
    {
        if (directory.Length == 0 || directory[0] != '/')
            throw new IOException("anchored-path-unsafe");
        var fd = OpenAt(AtFdCwd, "/", DirectoryNoFollow);
        if (fd < 0) throw AnchoredFailure("anchored-open-failed", Marshal.GetLastPInvokeError());
        try
        {
            foreach (var component in SystemLinksResolved(directory).Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (component is "." or ".." || !AnchoredDelete.EntryNameSafe(windows: false, component))
                    throw new IOException("anchored-path-unsafe");
                var next = OpenAt(fd, component, DirectoryNoFollow);
                if (next < 0) throw AnchoredFailure("anchored-open-failed", Marshal.GetLastPInvokeError());
                if (FStat(next, out var stat) != 0 || stat.Kind != SIfDir)
                {
                    _ = Close(next);
                    throw new IOException("anchored-open-failed");
                }
                _ = Close(fd);
                fd = next;
            }
            return fd;
        }
        catch
        {
            _ = Close(fd);
            throw;
        }
    }

    private static string KindFromMode(ushort mode) => (ushort)(mode & SIfMt) switch
    {
        SIfReg => "file",
        SIfDir => "directory",
        SIfLnk => "symlink",
        SIfIfo => "fifo",
        SIfSock => "socket",
        _ => "other",
    };

    private static long CheckedSize(long size) =>
        size < 0 ? throw new IOException("anchored-entry-stat-failed") : size;

    // EPERM, EACCES and EROFS are what File.Delete reports as UnauthorizedAccessException (the same numbers as Linux).
    private static Exception AnchoredFailure(string what, int errno) =>
        errno is 1 or 13 or 30
            ? new UnauthorizedAccessException(what + ": errno=" + errno)
            : new IOException(what + ": " + Errno(errno));

    // Darwin ENOTEMPTY is 66 (Linux 39): its text also says "directory not empty", the OS-neutral words callers match.
    private static string Errno(int errno) => "errno=" + errno + (errno == ENotEmpty ? " (directory not empty)" : "");
}
