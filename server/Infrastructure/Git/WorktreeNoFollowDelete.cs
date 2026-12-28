using System.ComponentModel;
using System.Globalization;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.Server.Infrastructure.Git;

/// <summary>
/// CARD-0665 (review 5b79328d item 1): the one recursive delete guarded removal uses. Git for
/// Windows deletes through a directory junction, so a link that replaces a checked directory after
/// the last reading would carry deletion outside the tree. Here a reparse point (junction, symbolic
/// link, mount point) is removed as the link itself and never enumerated. On Windows each entry is
/// opened without following links, inspected and deleted through that same handle, and a directory
/// is held open without delete sharing while its children go, so it cannot be renamed or replaced
/// by a link underneath the walk.
/// </summary>
internal static class WorktreeNoFollowDelete
{
    /// <summary>
    /// Renames the tree to its recorded sibling (<see cref="WorktreeSetAside.SetAsidePath"/>) so the
    /// registration of an absent directory can be dropped while the bytes can still be put back.
    /// Nothing is followed: a rename moves the entry itself, and it refuses a taken destination. A
    /// scanner holding an entry for a moment is waited out as the no-follow open waits; a lasting
    /// hold still refuses.
    /// </summary>
    public static void MoveAside(string path, string aside, WorktreeRenames? renames = null)
    {
        var r = renames ?? WorktreeRenames.System;
        RejectUndeletable(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        r.Retrying(r.MoveDirectory, Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), aside);
    }

    /// <summary>
    /// Refuses, before anything moves or goes, a tree that would only go in part. CARD-2838: a volume mounted in it would
    /// be emptied before its folder is found "busy". Linux lists every mount in one table; the device number says nothing
    /// there, because a bind mount of a folder or a file has the tree's own. macOS has no such mounts, so another device is
    /// another volume. It also lets an owner lock a file or folder (Finder's "Locked", <c>chflags uchg</c>), whose unlink
    /// is refused once the names before it are gone.
    /// </summary>
    internal static void RejectUndeletable(string path)
    {
        if (OperatingSystem.IsLinux())
            foreach (var mount in DriveInfo.GetDrives())
                if (mount.Name == path || mount.Name.StartsWith(path + "/", StringComparison.Ordinal))
                    throw new IOException("no_follow_mount: " + mount.Name);
        if (!Mac || Statx(AtFdCwd, path, AtSymlinkNoFollow, StatxBasicStats, out var root) != 0 || KindOf(root) != "dir") return;
        var parent = Path.GetDirectoryName(path) ?? path;
        if (Statx(AtFdCwd, parent, 0, StatxBasicStats, out var above) != 0) throw Failure("stat", parent);
        foreach (var entry in Walk(path).Select(e => e.Path).Prepend(Path.Combine(path, ".git")).Prepend(path))
            if (Statx(AtFdCwd, entry, AtSymlinkNoFollow, StatxBasicStats, out var stat) == 0)
            {
                if ((stat.DevMajor, stat.DevMinor) != (above.DevMajor, above.DevMinor)) throw new IOException("no_follow_mount: " + entry);
                if ((stat.Attributes & MacLocked) != 0) throw new IOException("no_follow_immutable: " + entry);
            }
    }

    /// <summary>The walk's own refusal with its path, <c>no_follow_mount: /path</c>, for the operator; null for a failed call,
    /// which its error code names.</summary>
    internal static string? RefusalOf(Exception ex) => ex.Message.StartsWith("no_follow_", StringComparison.Ordinal)
        && !ex.Message.Contains("_failed: ", StringComparison.Ordinal) ? ex.Message : null;

    /// <summary>Puts a set-aside tree back; false when its path has been taken or the move fails.</summary>
    public static bool Restore(string aside, string path)
    {
        try { Directory.Move(aside, Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Deletes <paramref name="path"/> and everything below it without following a link.</summary>
    public static void Delete(string path, bool preserveNestedRepositories = false)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var protectedRoot = preserveNestedRepositories ? full : null;
        if (preserveNestedRepositories)
        {
            var repositories = WorktreeNestedRepositories.Find(full);
            if (repositories.Length != 0) throw new NestedRepositoryPreservedException(repositories);
        }
        // A name created after the receipt was sealed is still here. Refuse before any unlink.
        RemovalApproval.Current.Value?.RejectDrift(full);
        RejectUndeletable(full);
        if (OperatingSystem.IsWindows()) DeleteWindows(full, "", protectedRoot);
        else DeleteLinux(full, protectedRoot);
    }

    /// <summary>
    /// The set-aside tree's delete. On Windows a scanner or indexer holding an entry refuses the walk,
    /// or leaves a deleted name visible while its handle stays open; the whole walk is re-run, which
    /// re-checks every guard, at most <see cref="WorktreeRenames.SharingAttempts"/> times. A preserved
    /// nested repository and any other error are the refusal at once. After the last attempt the
    /// refusal stands: nothing is forced, and the caller keeps the record so a later pass resumes.
    /// </summary>
    public static void DeleteSettled(string path, bool preserveNestedRepositories, WorktreeRenames? renames = null)
    {
        var r = renames ?? WorktreeRenames.System;
        for (var attempt = 1; ; attempt++)
        {
            if (attempt > 1)
            {
                r.Pause(WorktreeRenames.SharingPause);
                if (IsAbsent(path)) return;
            }
            try { r.DeleteTree(path, preserveNestedRepositories); }
            catch (Exception ex) when (attempt < WorktreeRenames.SharingAttempts && r.IsTransientDelete(ex)) { continue; }
            if (!r.Windows || attempt == WorktreeRenames.SharingAttempts || IsAbsent(path)) return;
        }
    }

    private static bool IsAbsent(string path)
    {
        try { _ = File.GetAttributes(path); return false; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
    }

    private static void DeleteWindows(string path, string relative, string? protectedRoot)
    {
        using var handle = OpenNoFollow(path);
        if (!GetFileInformationByHandle(handle, out var info)) throw Failure("inspect", path);
        const uint directory = 0x10, reparsePoint = 0x400;
        var isLink = (info.FileAttributes & reparsePoint) != 0;
        var isDirectory = !isLink && (info.FileAttributes & directory) != 0;
        // CARD-1717 B-3: the held handle shares no delete, so this name is not replaced between its hash and delete.
        // A-B-3: the hash shares no write, so a handle already open for writing refuses it (sharing violation) and
        // none can write while it reads.
        var approval = RemovalApproval.Current.Value;
        if (approval is not null && relative.Length != 0)
            approval.RejectChanged(relative, isLink ? "link" : isDirectory ? "dir" : "file",
                () =>
                {
                    Probe.Value?.Hashed(path);
                    CountHash(path);
                    return WindowsRegularFileHash(path, denyWrite: true);
                });
        if (isDirectory)
        {
            WorktreeNestedRepositories.ThrowIfRepository(path, protectedRoot);
            // The held handle pins this directory, so the listing below resolves through it.
            var children = Directory.EnumerateFileSystemEntries(path, "*", ListOnly).ToList();
            approval?.RejectUnapproved(relative, children.Select(c => Path.GetFileName(c)));
            foreach (var child in children)
            {
                WorktreeNestedRepositories.ThrowIfMarkerAppeared(path, protectedRoot);
                var name = Path.GetFileName(child);
                DeleteWindows(child, relative.Length == 0 ? name : relative + "/" + name, protectedRoot);
            }
            WorktreeNestedRepositories.ThrowIfRepository(path, protectedRoot);
        }
        MarkDeleted(handle, path);
    }

    private static SafeFileHandle OpenNoFollow(string path)
    {
        // DELETE | FILE_READ_ATTRIBUTES; share read and write but not delete, so while this handle is
        // open nobody can rename, delete or replace the entry. FILE_FLAG_OPEN_REPARSE_POINT opens a
        // link itself; FILE_FLAG_BACKUP_SEMANTICS allows a directory handle. A scanner or indexer may
        // hold an entry for a moment; a lasting sharing violation is residue.
        for (var attempt = 1; ; attempt++)
        {
            var handle = CreateFileW(path, 0x00010000 | 0x80, 0x1 | 0x2, IntPtr.Zero, 3, 0x00200000 | 0x02000000, IntPtr.Zero);
            if (!handle.IsInvalid) return handle;
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (error != 32 || attempt == WorktreeRenames.SharingAttempts) throw Failure("open", path, error);
            Thread.Sleep(WorktreeRenames.SharingPause);
        }
    }

    private static void MarkDeleted(SafeFileHandle handle, string path)
    {
        // FILE_DISPOSITION_DELETE | POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE: the name goes at once
        // so the parent can follow, and a read-only file goes as Git would remove it.
        // Debug 847c35c6 / Review c67d7aff B-1: a refusal is never retried on this handle. It admits writers once
        // the receipt hash's deny-write handle has closed, so a later success could delete bytes the receipt never
        // approved. The refusal (5, 32 or 33 from a scanner) goes back to DeleteSettled, whose next walk re-checks
        // drift, and hashes each file again before that file goes.
        var probe = Probe.Value;
        SettleDisposition(path, extended =>
            probe?.Disposition(path, extended) is { } injected ? injected : SetDisposition(handle, extended));
    }

    /// <summary>
    /// The disposition decision over one attempt function (null on success, else its Win32 code): the
    /// extended disposition once; the classic one once, only where the volume lacks the extended class
    /// (FAT, some network shares: 87, 1 or 50); any other refusal is thrown at once, with its raw code, and
    /// never attempted again on the same handle (Review a5ebf1e9 item 1).
    /// </summary>
    internal static void SettleDisposition(string path, Func<bool, int?> attempt)
    {
        var error = attempt(true);
        if (error is null) return;
        if (error is not (87 or 1 or 50)) throw Failure("delete", path, error);
        if (attempt(false) is { } classic) throw Failure("delete", path, classic);
    }

    private static int? SetDisposition(SafeFileHandle handle, bool extended)
    {
        if (extended)
        {
            var ex = new FileDispositionInfoEx { Flags = 0x1 | 0x2 | 0x10 };
            return SetFileInformationByHandle(handle, 21, ref ex, (uint)Marshal.SizeOf<FileDispositionInfoEx>())
                ? null : Marshal.GetLastPInvokeError();
        }
        var classic = new FileDispositionInfo { DeleteFile = 1 };
        return SetFileInformationByHandle(handle, 4, ref classic, (uint)Marshal.SizeOf<FileDispositionInfo>())
            ? null : Marshal.GetLastPInvokeError();
    }

    /// <summary>
    /// Review a5ebf1e9 item 1: the test seam on the Windows disposition and receipt hash. Null in
    /// production; it is internal, read only by <see cref="MarkDeleted"/> and the walk's hash, and set by
    /// no configuration or environment value. A test sets it for its own async flow to report a Win32
    /// refusal at the disposition itself, after the walk's receipt hash, with the real walk, handles and
    /// filesystem.
    /// </summary>
    internal static readonly AsyncLocal<DispositionProbe?> Probe = new();

    internal sealed class DispositionProbe
    {
        /// <summary>Path and extended (false: classic) to a Win32 code reported instead of the call, or null for the real call.</summary>
        public Func<string, bool, int?> Disposition { get; init; } = (_, _) => null;

        /// <summary>Each path whose receipt hash runs, before it is hashed.</summary>
        public Action<string> Hashed { get; init; } = _ => { };
    }

    /// <summary>
    /// Counts the removal's per-path reads for a test's own async flow. Null in production; it changes no decision.
    /// </summary>
    internal static readonly AsyncLocal<ReadTally?> Tally = new();

    internal sealed class ReadTally
    {
        /// <summary>One call that opens or stats a single path for its attributes.</summary>
        public int PathReads;
        /// <summary>One question whether a repository marker has appeared in a directory, asked before each entry of it is
        /// deleted. Counted on Windows only; the others ask a held descriptor.</summary>
        public int MarkerReads;
        /// <summary>One listing of a directory that only looks for a repository marker.</summary>
        public int MarkerListings;
        /// <summary>One file read to its end for a digest.</summary>
        public int FileHashes;
        /// <summary>Each path counted above, before it is read (off Windows a file about to be unlinked gives its name only).
        /// A test changes the tree here, as another process could.</summary>
        public Action<string> Reading { get; init; } = _ => { };
    }

    internal static void CountPathRead(string path)
    {
        if (Tally.Value is not { } tally) return;
        Interlocked.Increment(ref tally.PathReads);
        tally.Reading(path);
    }

    internal static void CountMarkerRead(string path)
    {
        if (Tally.Value is not { } tally) return;
        Interlocked.Increment(ref tally.MarkerReads);
        tally.Reading(path);
    }

    private static void CountHash(string path)
    {
        if (Tally.Value is not { } tally) return;
        Interlocked.Increment(ref tally.FileHashes);
        tally.Reading(path);
    }

    // CARD-1717 D-5: a path walk can lstat a directory and then enumerate the symlink that replaced it.
    // Linux holds a directory descriptor from a no-follow walk and unlinks names relative to that
    // descriptor. macOS runs the same walk (the names below say Linux): its calls are the same POSIX ones, and
    // only their numbers, the stat structure and the listing differ. A swapped symlink is unlinked as the link; a different directory inode is refused.
    private static void DeleteLinux(string path, string? protectedRoot)
    {
        var parentPath = Path.GetDirectoryName(path) ?? throw Failure("open", path);
        using var parent = OpenLinuxDirectory(parentPath);
        DeleteLinuxName(new(path, protectedRoot is not null, MountOf(parent), []), parent, Path.GetFileName(path), "");
    }

    /// <summary>What one delete keeps the same in every folder: its root, whether it keeps a nested repository, the mount
    /// the root's parent is on, and the held folders that a repository may still appear in.</summary>
    private sealed record LinuxWalk(string Root, bool PreserveNested, string Mount, List<(SafeFileHandle Directory, string Relative)> Open);

    /// <summary>The mount a held folder is on. A bind mount keeps the device number, so Linux is asked for the mount's own
    /// id: here and not by statx, which gives it from kernel 5.8 on (production runs 4.15).</summary>
    private static string MountOf(SafeFileHandle dir)
    {
        if (Mac) return TryStat(Fd(dir), "", AtEmptyPath, out var stat) ? $"{stat.DevMajor}:{stat.DevMinor}" : throw Failure("stat", ".");
        return File.ReadLines("/proc/self/fdinfo/" + Fd(dir)).FirstOrDefault(line => line.StartsWith("mnt_id:", StringComparison.Ordinal))
            ?? throw new IOException("no_follow_mount_unknown");
    }

    /// <summary>Device and inode of the directory entry itself. A symlink is not followed.</summary>
    internal static string DirectoryIdentity(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (OperatingSystem.IsWindows()) return WindowsDirectoryIdentity(full);
        var parentPath = Path.GetDirectoryName(full) ?? throw Failure("open", full);
        using var parent = OpenLinuxDirectory(parentPath);
        if (!TryStat(Fd(parent), Path.GetFileName(full), AtSymlinkNoFollow, out var stat)) throw Failure("stat", full);
        return LinuxIdentity(stat);
    }

    /// <summary>No-follow kind, length and UTC write ticks. Null when the entry is already absent.</summary>
    internal static EntryStamp? TryStamp(string path)
    {
        CountPathRead(path);
        if (!OperatingSystem.IsWindows())
        {
            if (Statx(AtFdCwd, path, AtSymlinkNoFollow, StatxBasicStats, out var stat) != 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error is ENoEnt or ENotDir) return null;
                throw Failure("stat", path, error);
            }
            return StampOf(stat);
        }
        if (!GetFileAttributesExW(path, 0, out var data))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is 2 or 3) return null;
            throw Failure("stat", path, error);
        }
        var windowsKind = (data.FileAttributes & 0x400) != 0 ? "link" : (data.FileAttributes & 0x10) != 0 ? "dir" : "file";
        var windowsLength = windowsKind == "file" ? ((long)data.FileSizeHigh << 32) | data.FileSizeLow : 0;
        var write = ((long)data.LastWriteHigh << 32) | data.LastWriteLow;
        return new EntryStamp(windowsKind, windowsLength, DateTime.FromFileTimeUtc(write).Ticks);
    }

    /// <summary>One entry of a directory's listing. <see cref="Kind"/> is <see cref="TryStamp"/>'s; null when the entry
    /// was gone before its kind could be read.</summary>
    internal readonly record struct ListedEntry(string Path, string Relative, string? Kind, long Length);

    /// <summary>
    /// Every entry under <paramref name="root"/> except its own <c>.git</c>, each directory before what is in it. A link
    /// is listed and never entered. The kind comes from the directory's own listing, which on Windows already carries the
    /// attributes (reparse point included), so a tree of n files costs one listing per directory instead of n opens. On
    /// Linux and macOS a listing cannot tell a FIFO or socket from a file, so each entry is stamped as before.
    /// <see cref="ListedEntry.Length"/> is the listing's and can lag an open or hard-linked file: it is for reporting.
    /// A caller that compares content reads <see cref="TryStamp"/> or a hash itself.
    /// </summary>
    internal static IEnumerable<ListedEntry> Walk(string root)
    {
        var pending = new Stack<(string Directory, string Relative)>();
        pending.Push((root, ""));
        while (pending.TryPop(out var current))
        {
            foreach (var entry in List(current.Directory, current.Relative))
            {
                if (entry.Relative.Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
                yield return entry;
                if (entry.Kind == "dir") pending.Push((entry.Path, entry.Relative));
            }
        }
    }

    /// <summary>Test seam: true lists as Windows does on any system. Null in production.</summary>
    internal static readonly AsyncLocal<bool?> KindsFromListing = new();

    private static IEnumerable<ListedEntry> List(string directory, string relative)
    {
        string Child(ReadOnlySpan<char> name) => relative.Length == 0 ? name.ToString() : string.Concat(relative, "/", name);
        if (KindsFromListing.Value ?? OperatingSystem.IsWindows())
            return new FileSystemEnumerable<ListedEntry>(directory, (ref FileSystemEntry entry) =>
            {
                var kind = KindOf(entry.Attributes);
                return new(entry.ToSpecifiedFullPath(), Child(entry.FileName), kind, kind == "file" ? entry.Length : 0);
            }, ListOnly);
        return Directory.EnumerateFileSystemEntries(directory).Select(path =>
        {
            var stamp = TryStamp(path);
            return new ListedEntry(path, Child(Path.GetFileName(path.AsSpan())), stamp?.Kind, stamp?.Length ?? 0);
        });
    }

    /// <summary>The paths in a directory, for the repository-marker question of the delete.</summary>
    internal static IEnumerable<string> Names(string directory)
    {
        if (Tally.Value is { } tally) Interlocked.Increment(ref tally.MarkerListings);
        return Directory.EnumerateFileSystemEntries(directory);
    }

    internal static string KindOf(FileAttributes attributes) => (attributes & FileAttributes.ReparsePoint) != 0 ? "link"
        : (attributes & FileAttributes.Directory) != 0 ? "dir" : "file";

    // Test seam for the Win32 result. An unset seam calls the operating system.
    internal static readonly AsyncLocal<Func<string, int?>?> WindowsAttributeError = new();

    /// <summary>Read entry attributes without throwing for a missing file or parent directory.</summary>
    internal static FileAttributes? ReadPathAttributes(string path)
    {
        CountPathRead(path);
        return PathAttributes(path);
    }

    /// <summary><see cref="ReadPathAttributes"/> for a repository marker's name, tallied as that question.</summary>
    internal static FileAttributes? ReadMarkerAttributes(string path)
    {
        CountMarkerRead(path);
        return PathAttributes(path);
    }

    private static FileAttributes? PathAttributes(string path)
    {
        var info = new FileInfo(path);
        var attributes = info.Attributes;
        if (attributes != (FileAttributes)(-1)) return attributes;
        if (!OperatingSystem.IsWindows()) return null;

        // FileInfo also returns -1 for an unready volume on Windows. Confirm the error with
        // the native read so custody and path validation continue to fail closed in that case.
        var fullPath = Path.TrimEndingDirectorySeparator(info.FullName);
        var nativePath = WorktreePathLimit.ExtendedWindowsPath(fullPath);
        const uint failCriticalErrors = 1;
        if (SetThreadErrorMode(GetThreadErrorMode() | failCriticalErrors, out var previousMode))
        {
            try
            {
                var error = WindowsAttributeError.Value?.Invoke(nativePath);
                if (error is null)
                {
                    if (GetFileAttributesExW(nativePath, 0, out var data)) return (FileAttributes)data.FileAttributes;
                    error = Marshal.GetLastPInvokeError();
                }
                if (error is 2 or 3) return null;
                throw Failure("stat", path, error);
            }
            finally { SetThreadErrorMode(previousMode, out _); }
        }

        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    /// <summary>
    /// SHA-256 of a regular file opened without following a link. Null when absent; empty when the
    /// entry exists and is not a regular file.
    /// </summary>
    internal static string? RegularFileHash(string path)
    {
        CountHash(path);
        return OperatingSystem.IsWindows() ? WindowsRegularFileHash(path) : LinuxRegularFileHash(path);
    }

    /// <summary>
    /// Whether the file holds the bytes of <paramref name="sha256"/>. A file <paramref name="hashed"/> already matched
    /// under the stamp it still has is not read again; a match is added with the stamp taken before the read, so a write
    /// during it is seen next time. This only decides whether a walk may go on: the delete hashes the file itself.
    /// </summary>
    internal static bool HasBytes(ListedEntry entry, string sha256, Dictionary<string, EntryStamp>? hashed)
    {
        if (TryStamp(entry.Path) is not { Kind: "file" } stamp) return false;
        if (hashed is not null && hashed.TryGetValue(entry.Relative, out var known) && known == stamp) return true;
        if (!string.Equals(RegularFileHash(entry.Path), sha256, StringComparison.OrdinalIgnoreCase)) return false;
        if (hashed is not null) hashed[entry.Relative] = stamp;
        return true;
    }

    /// <summary>
    /// Git blob id of a regular file opened without following a link. Null when absent; empty when
    /// the entry exists and is not a regular file.
    /// </summary>
    internal static string? GitBlobSha1(string path)
    {
        CountHash(path);
        return OperatingSystem.IsWindows() ? WindowsGitBlob(path) : LinuxGitBlob(path);
    }

    /// <summary>
    /// Receipt SHA-256 and git blob id from one no-follow read. Null when absent; both strings empty
    /// when the entry exists and is not a regular file. The two digests are of those same bytes.
    /// </summary>
    internal static ReceiptDigest? ReadReceipt(string path)
    {
        CountHash(path);
        return OperatingSystem.IsWindows() ? WindowsReadReceipt(path) : LinuxReadReceipt(path);
    }

    internal readonly record struct ReceiptDigest(string Sha256, string GitBlob);

    internal readonly record struct EntryStamp(string Kind, long Length, long MtimeTicks);

    // CARD-1717 B-3: under a receipt each directory's listing is checked once against it, and each entry
    // again (kind, then the bytes of a content-bound file) just before its unlink. Only listed names are
    // unlinked; a name created after the listing is found when the emptied directory is listed again,
    // and the walk stops there with the remainder still in the set-aside.
    private static void DeleteLinuxName(LinuxWalk walk, SafeFileHandle parent, string name, string relative)
    {
        if (!TryStat(Fd(parent), name, AtSymlinkNoFollow, out var listed)) throw Failure("stat", name);
        var kind = listed.Mode & 0xF000;
        var approval = RemovalApproval.Current.Value;
        LinuxStatx? hashed = null;
        if (approval is not null && relative.Length != 0)
            approval.RejectChanged(relative, KindOf(listed), () => HashAt(parent, name, listed, out hashed));
        if (kind == SIfLnk)
        {
            Unlink(parent, name, directory: false);
            return;
        }
        if (kind != SIfDir)
        {
            UnlinkSameNode(parent, name, listed, hashed);
            return;
        }
        SafeFileHandle dir;
        try { dir = OpenAt(Fd(parent), name, ODirectory | ONoFollow | OCloExec, name); }
        catch (IOException)
        {
            if (TryStat(Fd(parent), name, AtSymlinkNoFollow, out var swapped)
                && (swapped.Mode & 0xF000) == SIfLnk)
            {
                Unlink(parent, name, directory: false);
                return;
            }
            throw new IOException("no_follow_identity_changed: " + name);
        }
        using (dir)
        {
            // Something can be mounted after the check of the whole tree.
            if (MountOf(dir) != walk.Mount) throw new IOException("no_follow_mount: " + Path.Combine(walk.Root, relative));
            if (!TryStat(Fd(dir), "", AtEmptyPath, out var opened) || !SameNode(listed, opened))
                throw new IOException("no_follow_identity_changed: " + name);
            var nested = walk.PreserveNested && relative.Length != 0;
            var children = ListDir(dir);
            if (nested && children.Exists(IsRepositoryMarker))
                throw new NestedRepositoryPreservedException([relative + "/"]);
            approval?.RejectUnapproved(relative, children);
            if (nested) walk.Open.Add((dir, relative));
            try
            {
                foreach (var child in children)
                {
                    // The marker check above ran once. A repository created after that listing, in this
                    // directory or in any directory above it, must stop the walk before the next name is unlinked.
                    ThrowIfMarked(walk.Open);
                    DeleteLinuxName(walk, dir, child, relative.Length == 0 ? child : relative + "/" + child);
                }
                ThrowIfMarked(walk.Open);
            }
            finally { if (nested) walk.Open.RemoveAt(walk.Open.Count - 1); }
            if (approval is not null && ListDir(dir).Count != 0)
                throw new ApprovedTreeRejectedException("set_aside_content_changed");
            if (!TryStat(Fd(parent), name, AtSymlinkNoFollow, out var now)) throw Failure("stat", name);
            var nowKind = now.Mode & 0xF000;
            if (nowKind == SIfLnk)
            {
                Unlink(parent, name, directory: false);
                return;
            }
            if (nowKind != SIfDir || !SameNode(listed, now))
                throw new IOException("no_follow_identity_changed: " + name);
            Unlink(parent, name, directory: true);
        }
    }

    /// <summary>
    /// CARD-1717 A-B-3: <paramref name="hashed"/> is the stat the approved hash ended on. A write after it, through a
    /// handle opened at any time, moves the size or the change time, so the bytes are kept and the walk stops. What
    /// remains is a write landing between this statx and the unlinkat, or one in the same coarse clock tick as the
    /// file's previous change that also keeps its size and modification time; nothing short of a lease closes those.
    /// </summary>
    private static void UnlinkSameNode(SafeFileHandle parent, string name, LinuxStatx listed, LinuxStatx? hashed)
    {
        if (!TryStat(Fd(parent), name, AtSymlinkNoFollow, out var now)) throw Failure("stat", name);
        if ((now.Mode & 0xF000) == SIfLnk)
        {
            Unlink(parent, name, directory: false);
            return;
        }
        if (!SameNode(listed, now)) throw new IOException("no_follow_identity_changed: " + name);
        if (hashed is { } proof && !SameContent(proof, now))
            throw new ApprovedTreeRejectedException("set_aside_content_changed");
        Unlink(parent, name, directory: false);
    }

    private static void Unlink(SafeFileHandle parent, string name, bool directory)
    {
        if (unlinkat(Fd(parent), name, directory ? AtRemovedIr : 0) != 0) throw Failure("unlink", name);
    }

    private static List<string> ListDir(SafeFileHandle dir)
    {
        if (Mac) return MacListDir(dir);
        var names = new List<string>();
        foreach (var entry in Directory.EnumerateFileSystemEntries("/proc/self/fd/" + Fd(dir)))
        {
            var child = Path.GetFileName(entry);
            if (child is "." or "..") continue;
            names.Add(child);
        }
        return names;
    }

    private static bool IsRepositoryMarker(string name) =>
        name.Equals(".git", StringComparison.OrdinalIgnoreCase) || name.Equals("HEAD", StringComparison.OrdinalIgnoreCase);

    private static void ThrowIfMarked(List<(SafeFileHandle Directory, string Relative)> open)
    {
        foreach (var (directory, relative) in open)
            if (LinuxDirectoryHasMarker(directory)) throw new NestedRepositoryPreservedException([relative + "/"]);
    }

    private static bool LinuxDirectoryHasMarker(SafeFileHandle dir) =>
        TryStat(Fd(dir), ".git", AtSymlinkNoFollow, out _) || TryStat(Fd(dir), "HEAD", AtSymlinkNoFollow, out _);

    /// <summary>SHA-256 of the regular file <paramref name="name"/> names, opened without following a link. Null
    /// when absent; empty when it is not a regular file or not the inode that was listed.</summary>
    /// <remarks>CARD-1717 A-B-3: a writer that already held the file open can change bytes the hash has already
    /// read. The descriptor is stat'ed before and after the read; a size, modification or change time that moved
    /// means the bytes hashed are not the bytes on disk, and the entry reads as changed. <paramref name="after"/> is
    /// the stat the hash ended on, for the re-check at the unlink.</remarks>
    private static string? HashAt(SafeFileHandle parent, string name, in LinuxStatx listed, out LinuxStatx? after)
    {
        after = null;
        CountHash(name);
        var raw = openat(Fd(parent), name, ORdOnly | ONoFollow | OCloExec);
        if (raw < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is ENoEnt or ENotDir) return null;
            if (error == ELoop) return "";
            throw Failure("open", name, error);
        }
        using var handle = new SafeFileHandle((IntPtr)raw, ownsHandle: true);
        if (!TryStat(Fd(handle), "", AtEmptyPath, out var stat)) throw Failure("stat", name);
        if ((stat.Mode & 0xF000) != SIfReg || !SameNode(listed, stat) || !SameContent(listed, stat)) return "";
        // The stream owns the descriptor; it stays open for the second stat.
        using var stream = new FileStream(handle, FileAccess.Read);
        var hash = Convert.ToHexStringLower(SHA256.HashData(stream));
        if (!TryStat(Fd(handle), "", AtEmptyPath, out var ended) || !SameContent(stat, ended)) return "";
        after = ended;
        return hash;
    }

    private static string KindOf(in LinuxStatx stat) =>
        (stat.Mode & 0xF000) switch { SIfLnk => "link", SIfDir => "dir", SIfReg => "file", _ => "other" };

    private static SafeFileHandle OpenLinuxDirectory(string path)
    {
        // These three are links on macOS's read-only system volume, so nobody can swap them. No other link is resolved.
        if (Mac && path.Split('/', 3) is ["", "var" or "tmp" or "etc", ..])
            path = "/private" + path;
        var current = OpenAt(AtFdCwd, "/", ODirectory | ONoFollow | OCloExec, path);
        try
        {
            foreach (var component in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                var next = OpenAt(Fd(current), component, ODirectory | ONoFollow | OCloExec, path);
                current.Dispose();
                current = next;
            }
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenAt(int dirfd, string name, int flags, string diagnostic)
    {
        var raw = openat(dirfd, name, flags);
        if (raw < 0) throw Failure("open", diagnostic);
        return new SafeFileHandle((IntPtr)raw, ownsHandle: true);
    }

    private static bool TryStat(int dirfd, string name, int flags, out LinuxStatx stat) =>
        Statx(dirfd, name, flags, StatxBasicStats | StatxBtime, out stat) == 0
        && (stat.Mask & (StatxType | StatxMode | StatxIno)) == (StatxType | StatxMode | StatxIno);

    private static bool SameNode(in LinuxStatx left, in LinuxStatx right) =>
        left.Inode == right.Inode && left.DevMajor == right.DevMajor && left.DevMinor == right.DevMinor;

    // CARD-1717 A-B-3: a write moves the change time (which no caller can set back) and the modification time.
    private static bool SameContent(in LinuxStatx left, in LinuxStatx right) => SameNode(left, right)
        && left.Size == right.Size && left.MtimeSec == right.MtimeSec && left.MtimeNsec == right.MtimeNsec
        && left.CtimeSec == right.CtimeSec && left.CtimeNsec == right.CtimeNsec;

    // CARD-1717 B-2: an inode number is reused once its directory is gone. The birth time, where the file
    // system reports one, tells a directory created later at a reused inode from the recorded one.
    private static string LinuxIdentity(in LinuxStatx stat) => (stat.Mask & StatxBtime) == 0
        ? $"{(Mac ? "macos" : "linux")}:{stat.DevMajor}:{stat.DevMinor}:{stat.Inode}"
        : $"{(Mac ? "macos" : "linux")}:{stat.DevMajor}:{stat.DevMinor}:{stat.Inode}:{stat.BtimeSec}.{stat.BtimeNsec:D9}";

    private static EntryStamp StampOf(in LinuxStatx stat)
    {
        var kind = KindOf(stat);
        var ticks = DateTimeOffset.FromUnixTimeSeconds(stat.MtimeSec).Ticks + stat.MtimeNsec / 100;
        return new EntryStamp(kind, kind == "file" ? (long)stat.Size : 0, ticks);
    }

    private static string? LinuxRegularFileHash(string path)
    {
        var raw = openat(AtFdCwd, path, ORdOnly | ONoFollow | OCloExec);
        if (raw < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is ENoEnt or ENotDir) return null;
            if (error == ELoop) return "";
            throw Failure("open", path, error);
        }
        using var handle = new SafeFileHandle((IntPtr)raw, ownsHandle: true);
        if (!TryStat(Fd(handle), "", AtEmptyPath, out var stat)) throw Failure("stat", path);
        if ((stat.Mode & 0xF000) != SIfReg) return "";
        using var stream = new FileStream(handle, FileAccess.Read);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static string? LinuxGitBlob(string path)
    {
        var raw = openat(AtFdCwd, path, ORdOnly | ONoFollow | OCloExec);
        if (raw < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is ENoEnt or ENotDir) return null;
            if (error == ELoop) return "";
            throw Failure("open", path, error);
        }
        using var handle = new SafeFileHandle((IntPtr)raw, ownsHandle: true);
        if (!TryStat(Fd(handle), "", AtEmptyPath, out var stat)) throw Failure("stat", path);
        if ((stat.Mode & 0xF000) != SIfReg) return "";
        using var stream = new FileStream(handle, FileAccess.Read);
        return GitBlobOf(stream);
    }

    private static ReceiptDigest? LinuxReadReceipt(string path)
    {
        var raw = openat(AtFdCwd, path, ORdOnly | ONoFollow | OCloExec);
        if (raw < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is ENoEnt or ENotDir) return null;
            if (error == ELoop) return new("", "");
            throw Failure("open", path, error);
        }
        using var handle = new SafeFileHandle((IntPtr)raw, ownsHandle: true);
        if (!TryStat(Fd(handle), "", AtEmptyPath, out var stat)) throw Failure("stat", path);
        if ((stat.Mode & 0xF000) != SIfReg) return new("", "");
        using var stream = new FileStream(handle, FileAccess.Read);
        return DigestOf(stream);
    }

    private static string WindowsDirectoryIdentity(string path)
    {
        using var handle = OpenNoFollow(path);
        if (!GetFileInformationByHandle(handle, out var info)) throw Failure("inspect", path);
        var prefix = (info.FileAttributes & 0x400) != 0 ? "link" : "win";
        return $"{prefix}:{info.VolumeSerialNumber:x8}:{info.FileIndexHigh:x8}:{info.FileIndexLow:x8}";
    }

    private static string? WindowsRegularFileHash(string path, bool denyWrite = false)
    {
        var handle = CreateFileW(path, 0x80000000, denyWrite ? 0x1u | 0x4 : 0x1 | 0x2 | 0x4, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (error is 2 or 3) return null;
            throw Failure("open", path, error);
        }
        using (handle)
        {
            if (!GetFileInformationByHandle(handle, out var info)) throw Failure("inspect", path);
            if ((info.FileAttributes & 0x400) != 0 || (info.FileAttributes & 0x10) != 0) return "";
            using var stream = new FileStream(handle, FileAccess.Read);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
    }

    private static string? WindowsGitBlob(string path)
    {
        var handle = CreateFileW(path, 0x80000000, 0x1 | 0x2 | 0x4, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (error is 2 or 3) return null;
            throw Failure("open", path, error);
        }
        using (handle)
        {
            if (!GetFileInformationByHandle(handle, out var info)) throw Failure("inspect", path);
            if ((info.FileAttributes & 0x400) != 0 || (info.FileAttributes & 0x10) != 0) return "";
            using var stream = new FileStream(handle, FileAccess.Read);
            return GitBlobOf(stream);
        }
    }

    private static ReceiptDigest? WindowsReadReceipt(string path)
    {
        var handle = CreateFileW(path, 0x80000000, 0x1 | 0x2 | 0x4, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (error is 2 or 3) return null;
            throw Failure("open", path, error);
        }
        using (handle)
        {
            if (!GetFileInformationByHandle(handle, out var info)) throw Failure("inspect", path);
            if ((info.FileAttributes & 0x400) != 0 || (info.FileAttributes & 0x10) != 0) return new("", "");
            using var stream = new FileStream(handle, FileAccess.Read);
            return DigestOf(stream);
        }
    }

    internal static string GitBlobOf(Stream stream)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(Encoding.ASCII.GetBytes("blob "
            + stream.Length.ToString(CultureInfo.InvariantCulture) + "\0"));
        var buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer)) != 0) hash.AppendData(buffer.AsSpan(0, read));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static ReceiptDigest DigestOf(Stream stream)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var git = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        git.AppendData(Encoding.ASCII.GetBytes("blob "
            + stream.Length.ToString(CultureInfo.InvariantCulture) + "\0"));
        var buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer)) != 0)
        {
            var slice = buffer.AsSpan(0, read);
            sha.AppendData(slice);
            git.AppendData(slice);
        }
        return new(Convert.ToHexStringLower(sha.GetHashAndReset()), Convert.ToHexStringLower(git.GetHashAndReset()));
    }

    private static int Fd(SafeFileHandle handle) => handle.DangerousGetHandle().ToInt32();

    // macOS numbers: <sys/fcntl.h>, <sys/errno.h> and <sys/stat.h>, the same on arm64 and x64.
    private static readonly bool Mac = OperatingSystem.IsMacOS();
    private static readonly int AtFdCwd = Mac ? -2 : -100;
    private static readonly int AtSymlinkNoFollow = Mac ? 0x20 : 0x100;
    private static readonly int AtRemovedIr = Mac ? 0x80 : 0x200;
    private const int AtEmptyPath = 0x1000;
    private const int ORdOnly = 0;
    // arm64 Linux gives these two flags other values than x64.
    private static readonly int ODirectory = Mac ? 0x100000 : RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x4000 : 0x10000;
    private static readonly int ONoFollow = Mac ? 0x100 : RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x8000 : 0x20000;
    private static readonly int OCloExec = Mac ? 0x1000000 : 0x80000;
    private const uint StatxBasicStats = 0x7ff;
    private const uint StatxBtime = 0x800;
    private const uint StatxType = 0x1;
    private const uint StatxMode = 0x2;
    private const uint StatxIno = 0x100;
    private const int SIfDir = 0x4000;
    private const int SIfReg = 0x8000;
    private const int SIfLnk = 0xA000;
    private const int ENoEnt = 2;
    private const int ENotDir = 20;
    private static readonly int ELoop = Mac ? 62 : 40;
    // UF_IMMUTABLE, UF_APPEND, SF_IMMUTABLE, SF_APPEND, SF_RESTRICTED and SF_NOUNLINK of st_flags.
    private const ulong MacLocked = 0x2 | 0x4 | 0x20000 | 0x40000 | 0x80000 | 0x100000;

    internal static readonly EnumerationOptions ListOnly = new()
    {
        RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = false, ReturnSpecialDirectories = false,
    };

    private static IOException Failure(string step, string path, int? error = null)
    {
        var code = error ?? Marshal.GetLastPInvokeError();
        return new IOException($"no_follow_{step}_failed: {path}: {new Win32Exception(code).Message}", code);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfoEx { public uint Flags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo { public byte DeleteFile; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint FileAttributes, CreationTimeLow, CreationTimeHigh, LastAccessTimeLow, LastAccessTimeHigh,
            LastWriteTimeLow, LastWriteTimeHigh, VolumeSerialNumber, FileSizeHigh, FileSizeLow,
            NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share,
        IntPtr securityAttributes, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass,
        ref FileDispositionInfoEx info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass,
        ref FileDispositionInfo info, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileAttributesExW(string name, int infoLevel, out Win32FileAttributeData data);

    [DllImport("kernel32.dll")]
    private static extern uint GetThreadErrorMode();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadErrorMode(uint mode, out uint previousMode);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int NativeStatx(int dirfd, string path, int flags, uint mask, out LinuxStatx stat);

    private static int Statx(int dirfd, string path, int flags, uint mask, out LinuxStatx stat)
    {
        if (!Mac) return NativeStatx(dirfd, path, flags, mask, out stat);
        MacStat read;
        var result = flags == AtEmptyPath
            ? MacX64 ? fstat_x64(dirfd, out read) : fstat(dirfd, out read)
            : MacX64 ? fstatat_x64(dirfd, path, out read, flags) : fstatat(dirfd, path, out read, flags);
        stat = new LinuxStatx
        {
            // A volume without birth times reports zero or less.
            Mask = StatxBasicStats | (read.BtimeSec > 0 ? StatxBtime : 0),
            Attributes = read.Flags, Mode = read.Mode, Inode = read.Inode, Size = read.Size,
            BtimeSec = read.BtimeSec, BtimeNsec = (uint)read.BtimeNsec,
            CtimeSec = read.CtimeSec, CtimeNsec = (uint)read.CtimeNsec,
            MtimeSec = read.MtimeSec, MtimeNsec = (uint)read.MtimeNsec,
            DevMajor = read.Device >> 24, DevMinor = read.Device & 0xFFFFFF,
        };
        return result;
    }

    /// <summary>The names in the held directory itself. macOS has no /proc, whose paths lead to it on Linux.</summary>
    private static List<string> MacListDir(SafeFileHandle dir)
    {
        // The stream takes over its descriptor and moves its offset, so it gets one of its own.
        var own = openat(Fd(dir), ".", ODirectory | ONoFollow | OCloExec);
        if (own < 0) throw Failure("list", ".");
        var stream = MacX64 ? fdopendir_x64(own) : fdopendir(own);
        if (stream == IntPtr.Zero)
        {
            var error = Marshal.GetLastPInvokeError();
            close(own);
            throw Failure("list", ".", error);
        }
        try
        {
            var names = new List<string>();
            while (true)
            {
                var entry = MacX64 ? readdir_x64(stream) : readdir(stream);
                // The runtime clears errno before the call, so zero means the end.
                if (entry == IntPtr.Zero) return Marshal.GetLastPInvokeError() == 0 ? names : throw Failure("list", ".");
                // struct dirent with 64-bit inodes: d_namlen at 18, d_name at 21.
                var name = Marshal.PtrToStringUTF8(entry + 21, (ushort)Marshal.ReadInt16(entry, 18));
                if (name is not ("." or "..")) names.Add(name);
            }
        }
        finally { closedir(stream); }
    }

    // On x64 the plain names still mean the structures with 32-bit inodes.
    private static readonly bool MacX64 = Mac && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    [DllImport("libc", SetLastError = true)]
    private static extern int fstat(int fd, out MacStat stat);

    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int fstat_x64(int fd, out MacStat stat);

    [DllImport("libc", SetLastError = true)]
    private static extern int fstatat(int dirfd, string path, out MacStat stat, int flags);

    [DllImport("libc", EntryPoint = "fstatat$INODE64", SetLastError = true)]
    private static extern int fstatat_x64(int dirfd, string path, out MacStat stat, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr fdopendir(int fd);

    [DllImport("libc", EntryPoint = "fdopendir$INODE64", SetLastError = true)]
    private static extern IntPtr fdopendir_x64(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr readdir(IntPtr stream);

    [DllImport("libc", EntryPoint = "readdir$INODE64", SetLastError = true)]
    private static extern IntPtr readdir_x64(IntPtr stream);

    [DllImport("libc")]
    private static extern int closedir(IntPtr stream);

    [DllImport("libc")]
    private static extern int close(int fd);

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct MacStat
    {
        [FieldOffset(0)] public uint Device;
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(8)] public ulong Inode;
        [FieldOffset(48)] public long MtimeSec;
        [FieldOffset(56)] public long MtimeNsec;
        [FieldOffset(64)] public long CtimeSec;
        [FieldOffset(72)] public long CtimeNsec;
        [FieldOffset(80)] public long BtimeSec;
        [FieldOffset(88)] public long BtimeNsec;
        [FieldOffset(96)] public ulong Size;
        [FieldOffset(116)] public uint Flags;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int openat(int dirfd, string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int unlinkat(int dirfd, string path, int flags);

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(0)] public uint Mask;
        /// <summary>On macOS st_flags. Not read on Linux.</summary>
        [FieldOffset(8)] public ulong Attributes;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(80)] public long BtimeSec;
        [FieldOffset(88)] public uint BtimeNsec;
        [FieldOffset(96)] public long CtimeSec;
        [FieldOffset(104)] public uint CtimeNsec;
        [FieldOffset(112)] public long MtimeSec;
        [FieldOffset(120)] public uint MtimeNsec;
        [FieldOffset(136)] public uint DevMajor;
        [FieldOffset(140)] public uint DevMinor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32FileAttributeData
    {
        public uint FileAttributes;
        public uint CreationLow, CreationHigh, LastAccessLow, LastAccessHigh, LastWriteLow, LastWriteHigh;
        public uint FileSizeHigh, FileSizeLow;
    }
}

/// <summary>The set-aside manifest the no-follow delete re-checks. A rejection leaves the remainder in place.</summary>
internal static class RemovalApproval
{
    internal static readonly AsyncLocal<Listing?> Current = new();

    internal sealed class Listing
    {
        public required HashSet<string> Names { get; init; }
        public required Dictionary<string, string> Kinds { get; init; }
        public required Dictionary<string, string> Hashes { get; init; }
        /// <summary>The files this pass has already matched to <see cref="Hashes"/>; see <see cref="WorktreeNoFollowDelete.HasBytes"/>.
        /// Only <see cref="RejectDrift"/> uses it. <see cref="RejectChanged"/> always reads the file.</summary>
        public Dictionary<string, WorktreeNoFollowDelete.EntryStamp>? Hashed { get; init; }

        public void RejectDrift(string root)
        {
            foreach (var entry in WorktreeNoFollowDelete.Walk(root))
            {
                if (entry.Kind is null || !Names.Contains(entry.Relative) || !Kinds.TryGetValue(entry.Relative, out var kind))
                    throw new ApprovedTreeRejectedException("set_aside_content_changed");
                if (entry.Kind == "link") continue;
                if (kind != entry.Kind) throw new ApprovedTreeRejectedException("set_aside_content_changed");
                if (Hashes.TryGetValue(entry.Relative, out var expected)
                    && !WorktreeNoFollowDelete.HasBytes(entry, expected, Hashed))
                    throw new ApprovedTreeRejectedException("set_aside_content_changed");
            }
        }

        /// <summary>A listed name the receipt never approved refuses before anything in its directory goes.</summary>
        public void RejectUnapproved(string relativeDirectory, IEnumerable<string> children)
        {
            foreach (var child in children)
            {
                var relative = relativeDirectory.Length == 0 ? child : relativeDirectory + "/" + child;
                if (!Administrative(relative) && !Names.Contains(relative))
                    throw new ApprovedTreeRejectedException("set_aside_content_changed");
            }
        }

        /// <summary>
        /// The entry about to be unlinked still has its approved kind and, for a content-bound file, the
        /// approved bytes. <paramref name="hash"/> reads the entry the walk will unlink.
        /// </summary>
        public void RejectChanged(string relative, string kind, Func<string?> hash)
        {
            if (Administrative(relative)) return;
            if (!Kinds.TryGetValue(relative, out var approved)) throw new ApprovedTreeRejectedException("set_aside_content_changed");
            // CARD-1017: an approved name that is now a link holds no worktree bytes; it is unlinked, never followed.
            if (kind == "link") return;
            if (approved != kind) throw new ApprovedTreeRejectedException("set_aside_content_changed");
            if (!Hashes.TryGetValue(relative, out var expected)) return;
            var actual = hash();
            if (actual is null || actual.Length == 0 || !actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new ApprovedTreeRejectedException("set_aside_content_changed");
        }

        // The worktree's own .git entry is administrative and never in the receipt.
        private static bool Administrative(string relative) => relative.Equals(".git", StringComparison.OrdinalIgnoreCase)
            || relative.StartsWith(".git/", StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed class ApprovedTreeRejectedException(string reason) : IOException(reason)
{
    public string Reason { get; } = reason;
}
