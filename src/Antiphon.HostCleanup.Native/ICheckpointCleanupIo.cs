namespace Antiphon.HostCleanup.Checkpoints;

// MacOS: Darwin. POSIX semantics like Linux (inodes, modes, euid owner) without /proc or statx.
public enum CheckpointPlatform { Linux, Windows, Other, MacOS }

// Observations only. Custody, admission and receipt interpretation belong to callers.
public readonly record struct CheckpointStat(string Kind, ulong Device, ulong Inode, long Size,
    long Modified, long Changed, ushort Mode = 0, uint Links = 0, uint Owner = 0, long Created = 0);

// Volume is the Linux device id or the Windows volume serial. FileId is the inode or
// file index. Created is the birth time in Unix nanoseconds, or zero when the filesystem
// has none. A zero FileId is not a bound identity.
public readonly record struct FilesystemIdentity(ulong Volume, ulong FileId, long Created)
{
    public bool IsBound => FileId != 0;
    public bool SameAs(FilesystemIdentity other) =>
        IsBound && Volume == other.Volume && FileId == other.FileId && Created == other.Created;
}

public static class FilesystemIdentityReader
{
    public static FilesystemIdentity Read(ICheckpointCleanupIo io, string path)
    {
        try
        {
            var stat = io.Platform == CheckpointPlatform.Windows ? io.CustodyStat(path) : io.Stat(path);
            if (stat.Kind is not ("file" or "directory") || stat.Inode == 0) return default;
            return new FilesystemIdentity(stat.Device, stat.Inode, stat.Created);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                   or FileNotFoundException or DirectoryNotFoundException)
        {
            return default;
        }
    }
}

// The parent handle must already have been opened without following a reparse point.
// A junction or symlink at that path, or an entry whose identity is no longer the one
// recorded for it, is not deleted. Native Windows junction execution is not this decision.
public static class AnchoredDelete
{
    public static bool Allowed(bool parentOpenedWithoutFollow, bool parentIsDirectory, bool parentIsReparse,
        FilesystemIdentity expectedEntry, FilesystemIdentity entryThroughParent, bool entryIsReparse) =>
        parentOpenedWithoutFollow && parentIsDirectory && !parentIsReparse && !entryIsReparse
        && expectedEntry.SameAs(entryThroughParent);

    // A colon is an NTFS alternate-data-stream separator. A backslash separates Windows
    // paths. Linux names may contain either; only '/' splits a component there.
    public static bool EntryNameSafe(bool windows, string name) =>
        !string.IsNullOrEmpty(name)
        && name.IndexOf('/') < 0
        && (!windows || (name.IndexOf('\\') < 0 && !name.Contains(':')));

    // False for "." and "..". A name this layer still refuses is an error, not an absence,
    // so the caller keeps the root and its marker.
    public static bool IncludeListedName(bool windows, string name)
    {
        if (name is "." or "..") return false;
        if (!EntryNameSafe(windows, name))
            throw new IOException("anchored-name-refused");
        return true;
    }
}
// Device is the Linux device id or the Windows volume serial. Inode is the inode or file index.
// A zero Inode is unbound and is not checked at unlink.
public readonly record struct AnchoredChild(string Name, string Kind, long Size, ulong Device = 0, ulong Inode = 0);

// Truncation would change bytes reachable through another hard link. The caller unlinks the name.
public sealed class AnchoredHardLinkException : IOException
{
    public AnchoredHardLinkException() : base("anchored-hard-link") { }
}
public readonly record struct CheckpointHandleStat(bool Regular, ulong Links, ulong Size, string Path);
// MetadataOnly: the caller only Inspects the handle and never opens its stream (CheckpointFileReader.Verify). An
// implementation may then open without data access (Windows: attributes only); Inspect must answer the same.
// UnixFlags are the open(2) values of x64 Linux (O_NOFOLLOW 0x20000, O_NONBLOCK 0x800, O_CLOEXEC 0x80000, ...). Linux
// translates them for its own architecture. Another POSIX implementation translates each bit to its own value and
// refuses a bit it cannot translate.
public readonly record struct CheckpointReadOpen(int UnixFlags, uint WindowsFlags, bool MetadataOnly = false);
public sealed record CheckpointGitRequest(string Executable, string WorkingDirectory,
    IReadOnlyList<string> Arguments, int TimeoutMilliseconds);
public sealed record CheckpointGitResult(int Exit, string Stdout, string Stderr, bool TimedOut);

public interface ICheckpointGitRunner
{
    CheckpointGitResult Run(CheckpointGitRequest request);
}

public interface ICheckpointReadHandle : IDisposable
{
    CheckpointHandleStat Inspect();
    /// <summary>Inspect's size alone, for a second look at a handle that was already inspected.</summary>
    ulong Size() => Inspect().Size;
    Stream OpenStream();
}

// A stall refusal names a holder only when one is known. Null leaves the stall text unchanged.
public interface ICheckpointReadHolders
{
    string? Holder(string path);
}

public readonly record struct CheckpointProcessSnapshot(long StartToken, char State, bool HasExited);

public interface ICheckpointCleanupIo
{
    int CurrentProcessId { get; }
    string MachineName { get; }
    string BootId { get; }
    string PidNamespace { get; }
    string ImageDirectory { get; }
    string CurrentDirectory { get; }
    CheckpointProcessSnapshot Process(int pid);
    DateTime CreationTimeUtc(string path);
    DateTime LastWriteTimeUtc(string path);
    string StreamPath(Stream stream);
    CheckpointPlatform Platform { get; }
    uint Owner { get; }
    bool FileExists(string path);
    bool DirectoryExists(string path);
    // DirectoryExists || FileExists: something exists at the name (it is not followed). An implementation may answer
    // from one read only where that read gives the same answer as the pair; the default asks both, in that order.
    bool Exists(string path) => DirectoryExists(path) || FileExists(path);
    FileAttributes Attributes(string path);
    string? LinkTarget(string path);
    long Length(string path);
    IEnumerable<string> Enumerate(string path);
    CheckpointStat Stat(string path, bool portable = false);
    // Seal custody. Linux returns Stat. Windows reads the opened handle. The ledger stamp stays Stat,
    // which on Windows has no inode and no change time.
    CheckpointStat CustodyStat(string path);
    int CreateExclusiveDirectory(string path);
    void CreateDirectory(string path);
    Stream Open(string path, FileMode mode, FileAccess access, FileShare share);
    ICheckpointReadHandle OpenRead(string path, CheckpointReadOpen request);
    void WriteBytes(string path, ReadOnlySpan<byte> bytes);
    void AppendText(string path, string text);
    void Copy(string source, string destination, bool overwrite);
    void Move(string source, string destination, bool overwrite);

    /// <summary>
    /// Replaces an existing <paramref name="destination"/> with <paramref name="source"/> and leaves the previous file at
    /// <paramref name="backup"/> (a sibling name that does not exist yet) for the caller to restore or delete. On a
    /// failure the previous file is at one of the two names.
    /// </summary>
    void ReplaceKeeping(string source, string destination, string backup)
    {
        Copy(destination, backup, overwrite: false);
        Move(source, destination, overwrite: true);
    }
    void Unlink(string path);
    void RemoveDirectory(string path, bool recursive);
    // Open the parent without following reparse points, require expectedEntry, then delete
    // the final name relative to that directory handle.
    void DeleteAnchored(string path, FilesystemIdentity expectedEntry, bool directory);
    // One name observed without following it. Kind is file, directory, symlink, fifo,
    // socket, or other. Size is the byte length of a regular file and zero otherwise.
    IReadOnlyList<AnchoredChild> ListAnchored(string directory);
    IEnumerable<AnchoredChild> EnumerateAnchored(string directory) => ListAnchored(directory);
    // Unlink this name through an ancestor-safe nofollow walk of directory.
    // Symlink, FIFO and socket names are removed without being opened.
    // device and inode are the identity recorded at listing. Zero inode skips that check.
    void UnlinkAnchored(string directory, string name, bool directoryEntry, ulong device = 0, ulong inode = 0);
    // Shrink a regular file through the same walk. A symlink or FIFO is refused.
    void TruncateAnchored(string directory, string name, long length);
    string? EnvironmentVariable(string name);
    // True only when every path answer above comes from the disk a git child reads (an implementation may inject
    // failures or observe calls, never answer from a model): SafeDelete may then read the index in process
    // instead of asking git. False (the default) leaves every tracked-path question to git.
    bool ReadsRealFileSystem => false;
    // True only when one direct attribute read of the entry itself (not following it) succeeded and showed no
    // reparse point: LinkTarget would answer null and Attributes would show no ReparsePoint, so a link check may stop
    // there. False (the default, and any failure or doubt) leaves the caller to ask LinkTarget and Attributes.
    // Security: a true answer skips every link refusal for that entry. Only an implementation backed by a real,
    // direct, no-follow read of the file system may ever return true; fakes and wrappers must keep the default.
    bool PlainlyNotReparsePoint(string path) => false;
    // PlainlyNotReparsePoint, or the same one direct no-follow read found nothing at the name (not found, path not
    // found): LinkTarget and Attributes would then both fail, which a link check answers as "not a link". The same
    // security rule applies: only a real, direct read may return true; fakes and wrappers keep this default.
    bool PlainlyNotLinkOrAbsent(string path) => PlainlyNotReparsePoint(path);
    // PlainlyNotLinkOrAbsent for the path and every ancestor of it at once, from one open that the system refuses when it
    // meets a link at any component; exists says whether something is at the name. False (the default, and any doubt)
    // leaves the caller to walk the ancestors. The same security rule applies: fakes and wrappers keep this default.
    bool PlainlyNoLinkInPath(string path, out bool exists)
    {
        exists = false;
        return false;
    }
    // True only for a link the operating system owns and protects, which no user process can retarget (macOS: /var,
    // /tmp and /etc, root-owned, SIP-restricted links into /private). An ancestor walk may pass over it as if it were
    // the directory it names; nothing else may. Security: fakes and wrappers keep the default, and every implementation
    // answers false for anything it cannot prove.
    bool IsTrustedSystemLink(string path) => false;
    // WriteBytes, then the identity FilesystemIdentityReader.Read gives for the path. An implementation may instead
    // answer from the handle it wrote through, but only when that handle provably names the entry at the path (it
    // created a new entry there, so there is no link at the final component); anything else must take this default.
    FilesystemIdentity WriteBytesAndIdentity(string path, ReadOnlySpan<byte> bytes)
    {
        WriteBytes(path, bytes);
        return FilesystemIdentityReader.Read(this, path);
    }
    // WriteBytesAndIdentity with what HoldsWritten needs to recognise the file later. Written 0: cannot be recognised.
    WrittenFile WriteBytesStamped(string path, ReadOnlySpan<byte> bytes) => new(WriteBytesAndIdentity(path, bytes), bytes.Length, 0);
    // True only when the entry at the path (no link followed) is provably the very file WriteBytesStamped wrote, under
    // whatever name, nothing has written to it since, and it opened at that path itself: same volume and file id, size
    // and last write time, a regular file, one link, no redirected folder. identity is then what
    // FilesystemIdentityReader.Read gives for the path, from the same open. False says nothing: the caller then compares
    // the content and reads the identity itself. A writer that also puts the write time back is not seen here: the run
    // owns its folder and an outside writer in it is unsupported (docs/project-context.md, sole ownership, CARD-2590).
    // The creation record holds what the tool wrote, so such a file still fails the check before any deletion.
    bool HoldsWritten(string path, WrittenFile file, out FilesystemIdentity identity)
    {
        identity = default;
        return false;
    }
}

/// <summary>A file as its writer left it, read from the handle it was written through.</summary>
public readonly record struct WrittenFile(FilesystemIdentity Identity, long Size, long Written);
