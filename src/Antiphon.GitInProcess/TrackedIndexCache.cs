using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using LibGit2Sharp;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.GitInProcess;

/// <summary>
/// Checkpoint custody's tracked-path question (is any index entry of the checkout at <c>owner</c> equal to one of the
/// paths, or under it), answered from a process-wide cache of each checkout's parsed index path set (group-110 round 36,
/// owner decision 2026-12-17). Never a git child: what this cannot read the way git does is refused, not handed on.
/// <para>
/// Load once, reuse while unchanged. A load opens the checkout with libgit2 (LibGit2Sharp: its owner validation and
/// trust decision, safe.directory included, its git-file and work-tree resolution, bare detection), reads the config
/// keys that move the index or the object format, reads <c>&lt;gitdir&gt;/index</c> and parses its path set with
/// <see cref="ParsePaths"/>, then disposes the repository: no handle outlives the load (InProcessGitReads' rule: a
/// kept handle blocks pack deletion on Windows and goes stale). Every lookup first compares a stamp of the index file,
/// the checkout's <c>.git</c> entry and the config files the load read (size, last-write time, change time and the
/// file id: Windows volume serial and file index, whose sequence number changes when a record is reused; Linux device
/// and inode from statx) and requires that no <c>sharedindex.*</c> sits in the git directory; any difference reloads.
/// Git writes the index as index.lock and renames it over the old file, so every rewrite gives a new file id. Stamps
/// are taken before the read, so a rewrite during a load is seen by the next lookup. The file id alone is trusted only
/// on NTFS, whose 64-bit id carries a sequence number. Elsewhere (Linux, where an inode can be reused at once; any
/// other Windows filesystem, ReFS and FAT included) an index whose change time (ctime, Windows ChangeTime: set by the
/// system, never put back by a writer) lies within two seconds of the load is not reused (reloaded on each lookup until
/// it ages); without a file id nothing is reused. A stamp that cannot be read for any reason but a missing name
/// refuses the question (never "no index"); Windows paths go to CreateFileW with the \\?\ prefix, so a checkout past
/// MAX_PATH stamps as any other. At most <see cref="Capacity"/> checkouts are held; the least recently used goes.
/// </para>
/// <para>
/// Known limitations, refused (custody leaves the path in place) rather than answered, and documented in
/// docs/testing-and-build.md (Tracked-path check): a split index (a <c>link</c> extension or any <c>sharedindex.*</c>);
/// a sparse index (an <c>sdir</c> extension or a directory entry); any other required (lower-case) index extension; an
/// index version other than 2, 3 or 4; a checksum that does not match (an all-zero checksum, written with
/// index.skipHash, is accepted as git and libgit2 accept it); an index of 0 bytes or over 1 GiB, or a directory,
/// symbolic link or other reparse point there;
/// an entry name that is empty, absolute, holds a control character, a "." or ".." part or an empty part, or is not
/// UTF-8; unknown extended entry flags; a bare repository; core.worktree set (submodule git dirs included); a work
/// tree libgit2 resolves elsewhere than the checkout (a git file into another repository, a stale linked worktree),
/// except a renamed linked worktree whose .git file names its own git directory (MovedLinkedWorktree); a reftable
/// ref store; a sha256 (any non-sha1) object format; any repository libgit2 does not open (an
/// <c>extensions.partialclone</c> repository, an ownership refusal, a corrupt layout). Not refused, since none
/// changes the index path set: shallow, grafts, replace refs, sparse checkout without a sparse index, worktree config,
/// a promisor remote without the extension. libgit2's ownership decision is accepted as is, including a
/// <c>safe.directory</c> entry from global or system config. <c>ANTIPHON_GIT_INPROCESS=off</c> is not read here;
/// the caller decides whether to ask (CheckpointCleanupContext).
/// </para>
/// <para>
/// Matching (<see cref="Contains"/>): an entry equal to a path or under it (<c>path/...</c>); the empty path, the
/// checkout root, names every entry. Every stage counts (an unmerged path is tracked), and so do gitlinks, symbolic
/// links and skip-worktree or intent-to-add entries: what <c>git ls-files</c> prints. On Windows the comparison folds
/// ASCII letters only (owner decision: "SRC/x.cs" matches the tracked "src/x.cs"; non-ASCII case variants do not).
/// </para>
/// </summary>
internal static class TrackedIndexCache
{
    internal const long MaxIndexBytes = 1L << 30;
    internal const string Refused = "tracked-index-refused: ";

    private static readonly ConcurrentDictionary<string, Loaded> Cache = new(StringComparer.Ordinal);
    [ThreadStatic] private static long _loads;

    /// <summary>Loads (each an open and a parse) made on the calling thread: a lookup loads on its caller's thread, so a
    /// test counts its own reuse with it, whatever runs beside it.</summary>
    internal static long Loads => _loads;

    private static bool Fold => OperatingSystem.IsWindows();

    private sealed record Loaded(
        string GitDir, FileStamp DotGit, FileStamp Index, FileStamp Config, FileStamp WorktreeConfig,
        string Common, string[] Keys, bool Reusable)
    {
        public long LastUsed;
    }

    /// <summary>Checkouts kept at most; past it the least recently used is dropped (it reloads if asked again).</summary>
    internal const int Capacity = 64;
    private static long _clock;

    /// <summary>
    /// Null with <paramref name="tracked"/> set when answered, else the refusal ("tracked-index-refused: &lt;why&gt;").
    /// <paramref name="owner"/> is the checkout root as the caller spells it (the cache key); <paramref name="relatives"/>
    /// are '/'-separated paths inside it, "" for the root itself.
    /// </summary>
    internal static string? Lookup(string owner, IReadOnlyCollection<string> relatives, IReadOnlyCollection<string> exact, out bool tracked)
    {
        tracked = false;
        string[] keys;
        if (Cache.TryGetValue(owner, out var cached) && cached.Reusable && Current(owner, cached))
        {
            Volatile.Write(ref cached.LastUsed, Interlocked.Increment(ref _clock));
            keys = cached.Keys;
        }
        else
        {
            var loaded = Load(owner, out var refusal);
            if (loaded is null)
            {
                Cache.TryRemove(owner, out _);
                return Refused + refusal;
            }
            loaded.LastUsed = Interlocked.Increment(ref _clock);
            Cache[owner] = loaded;
            Evict();
            keys = loaded.Keys;
        }
        tracked = Contains(keys, relatives) || ContainsExactly(keys, exact);
        return null;
    }

    /// <summary>
    /// Whether a load of an index with this stamp, started at <paramref name="started"/>, may be reused: a file id that
    /// cannot repeat (local NTFS), or else a change time that the filesystem really keeps (above zero and not before the
    /// last write; FAT and exFAT report zero, a statx without STATX_CTIME leaves it zero) lying over two seconds before
    /// the load. Anything else is reloaded on every lookup.
    /// </summary>
    internal static bool Reusable(FileStamp index, DateTime started) =>
        index.Exists && index.HasId
        && (index.UniqueId
            || index.Changed > 0 && index.Changed >= index.Modified
               && started - DateTime.FromFileTimeUtc(index.Changed) > TimeSpan.FromSeconds(2));

    // Drops the least recently used entries past Capacity. A lookup racing it at worst reloads.
    private static void Evict()
    {
        while (Cache.Count > Capacity)
        {
            var oldest = Cache.MinBy(pair => Volatile.Read(ref pair.Value.LastUsed));
            if (oldest.Key is null || !Cache.TryRemove(oldest)) return;
        }
    }

    /// <summary>Checkouts held now (tests check the bound).</summary>
    internal static int Count => Cache.Count;

    private static bool Current(string owner, Loaded cached) =>
        FileStamp.Of(Path.Combine(owner, ".git"), identityOnlyForDirectory: true) == cached.DotGit
        && FileStamp.Of(Path.Combine(cached.GitDir, "index")) == cached.Index
        && FileStamp.Of(Path.Combine(cached.Common, "config")) == cached.Config
        && FileStamp.Of(Path.Combine(cached.GitDir, "config.worktree")) == cached.WorktreeConfig
        && !SharedIndexBeside(cached.GitDir);

    private static Loaded? Load(string owner, out string? refusal)
    {
        _loads++;
        refusal = null;
        try
        {
            var started = DateTime.UtcNow;
            var dotGit = FileStamp.Of(Path.Combine(owner, ".git"), identityOnlyForDirectory: true);
            string gitDir, common;
            bool workTreeMatches;
            using (var repo = new Repository(owner))
            {
                if (repo.Info.IsBare || repo.Info.WorkingDirectory is null) { refusal = "bare"; return null; }
                workTreeMatches = GitText.PathsEqual(repo.Info.WorkingDirectory.TrimEnd('\\', '/'), owner.TrimEnd('\\', '/'))
                    || InProcessGitStatus.MovedLinkedWorktree(repo, owner);
                gitDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo.Info.Path));
            }
            // A .git file may only name a linked worktree's git directory (it has a commondir file). One naming another
            // checkout's own git directory borrows that checkout's index for this tree: libgit2 and git both accept it,
            // custody does not (a submodule's git directory is refused for its core.worktree below).
            if (File.Exists(Path.Combine(owner, ".git")) && !File.Exists(Path.Combine(gitDir, "commondir"))) workTreeMatches = false;
            if (InProcessGitReads.CommonDirectory(gitDir) is not { } commonDir) { refusal = "commondir"; return null; }
            common = Path.TrimEndingDirectorySeparator(commonDir);
            var indexPath = Path.Combine(gitDir, "index");
            var index = FileStamp.Of(indexPath);
            var config = FileStamp.Of(Path.Combine(common, "config"));
            var worktreeConfig = FileStamp.Of(Path.Combine(gitDir, "config.worktree"));
            // A stamp that could not be read (anything but a missing name) is a refusal, never "no index".
            foreach (var (name, stamp) in new[] { (".git", dotGit), ("index", index), ("config", config), ("config.worktree", worktreeConfig) })
                if (stamp.Failed != 0) { refusal = "stamp " + name + " error " + stamp.Failed; return null; }
            if (Directory.Exists(Path.Combine(common, "reftable"))) { refusal = "reftable"; return null; }
            if (ConfigRefusal(Path.Combine(common, "config"), Path.Combine(gitDir, "config.worktree")) is { } configured)
            {
                refusal = configured;
                return null;
            }
            // After the config: a core.worktree also moves libgit2's work tree, and is named as itself.
            if (!workTreeMatches) { refusal = "work-tree-mismatch"; return null; }
            if (SharedIndexBeside(gitDir)) { refusal = "split-index"; return null; }
            string[] keys;
            if (!index.Exists)
            {
                // No index yet (nothing was ever added): git lists nothing. A directory there is not an index.
                if (Directory.Exists(indexPath)) { refusal = "index-not-a-file"; return null; }
                keys = [];
            }
            else
            {
                // The stamp identifies the link itself. Git can replace its target without changing that stamp.
                if ((File.GetAttributes(indexPath) & FileAttributes.ReparsePoint) != 0)
                {
                    refusal = "index-reparse-point";
                    return null;
                }
                if (index.Size <= 0 || index.Size > MaxIndexBytes) { refusal = "index-size"; return null; }
                byte[] bytes;
                using (var stream = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.Length <= 0 || stream.Length > MaxIndexBytes) { refusal = "index-size"; return null; }
                    bytes = new byte[stream.Length];
                    stream.ReadExactly(bytes);
                }
                if (ParsePaths(bytes, out refusal) is not { } paths) return null;
                keys = new string[paths.Count];
                for (var i = 0; i < keys.Length; i++) keys[i] = Fold ? AsciiLower(paths[i]) : paths[i];
                Array.Sort(keys, StringComparer.Ordinal);
            }
            // Reused only when a rewrite must show: an NTFS file id (with its sequence number), or, on any other filesystem
            // (Linux inodes can be reused at once), an index whose last change (ctime / ChangeTime, which the system
            // sets and a writer cannot put back) is over two seconds before the load.
            return new Loaded(gitDir, dotGit, index, config, worktreeConfig, common, keys, Reusable(index, started));
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or OperationCanceledException))
        {
            var message = ex.Message.ReplaceLineEndings(" ");
            refusal = "open " + ex.GetType().Name + ": " + (message.Length > 200 ? message[..200] : message);
            return null;
        }
    }

    // The keys that move the index, the work tree or the object format, from the repository's own config files
    // (BuildFrom also reads the global, XDG and system levels: a value there refuses too, only ever stricter).
    private static string? ConfigRefusal(string commonConfig, string worktreeConfig)
    {
        foreach (var file in new[] { commonConfig, worktreeConfig })
        {
            if (!File.Exists(file)) continue;
            using var config = Configuration.BuildFrom(file);
            if (config.Get<bool>("core.bare")?.Value == true) return "bare";
            if (config.Get<string>("core.worktree") is not null) return "core-worktree";
            if (config.Get<string>("extensions.objectformat")?.Value is { } format
                && !string.Equals(format, "sha1", StringComparison.OrdinalIgnoreCase)) return "object-format " + format;
            if (config.Get<string>("extensions.refstorage")?.Value is { } refs
                && !string.Equals(refs, "files", StringComparison.OrdinalIgnoreCase)) return "reftable";
        }
        return null;
    }

    private static bool SharedIndexBeside(string gitDir) =>
        Directory.Exists(gitDir) && Directory.EnumerateFiles(gitDir, "sharedindex.*").Any();

    internal static string AsciiLower(string value)
    {
        var at = 0;
        while (at < value.Length && value[at] is not (>= 'A' and <= 'Z')) at++;
        if (at == value.Length) return value;
        return string.Create(value.Length, value, static (span, source) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = source[i] is >= 'A' and <= 'Z' ? (char)(source[i] + 32) : source[i];
        });
    }

    /// <summary>Whether a sorted key set holds an entry equal to a relative path or under it ("" names any entry).</summary>
    internal static bool Contains(string[] keys, IReadOnlyCollection<string> relatives)
    {
        foreach (var raw in relatives)
        {
            if (raw.Length == 0)
            {
                if (keys.Length > 0) return true;
                continue;
            }
            var relative = Fold ? AsciiLower(raw) : raw;
            var at = LowerBound(keys, relative);
            if (at < keys.Length && string.Equals(keys[at], relative, StringComparison.Ordinal)) return true;
            var prefix = relative + "/";
            at = LowerBound(keys, prefix);
            if (at < keys.Length && keys[at].StartsWith(prefix, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>Whether a sorted key set holds an entry equal to one of the relative paths (never "", the root).</summary>
    internal static bool ContainsExactly(string[] keys, IReadOnlyCollection<string> relatives)
    {
        foreach (var raw in relatives)
        {
            if (raw.Length == 0) continue;
            var relative = Fold ? AsciiLower(raw) : raw;
            var at = LowerBound(keys, relative);
            if (at < keys.Length && string.Equals(keys[at], relative, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static int LowerBound(string[] keys, string value)
    {
        int low = 0, high = keys.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (string.CompareOrdinal(keys[middle], value) < 0) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Every entry path of a version 2, 3 or 4 SHA-1 index (all stages, every mode but a sparse directory), in file
    /// order, or null with the refusal. See the class summary for what is refused.
    /// </summary>
    internal static List<string>? ParsePaths(ReadOnlySpan<byte> data, out string? refusal)
    {
        const int Header = 12, Hash = 20, Fixed = 62;
        refusal = null;
        if (data.Length < Header + Hash || !data[..4].SequenceEqual("DIRC"u8)) { refusal = "index-format"; return null; }
        var version = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        if (version is not (2 or 3 or 4)) { refusal = "index-version " + version; return null; }
        var body = data.Length - Hash;
        var trailer = data[body..];
        if (trailer.IndexOfAnyExcept((byte)0) >= 0
            && !System.Security.Cryptography.SHA1.HashData(data[..body]).AsSpan().SequenceEqual(trailer))
        {
            refusal = "index-checksum";
            return null;
        }
        var count = BinaryPrimitives.ReadUInt32BigEndian(data[8..]);
        var paths = new List<string>((int)Math.Min(count, 1u << 20));
        var previous = Array.Empty<byte>();
        var at = Header;
        for (var i = 0u; i < count; i++)
        {
            if (at + Fixed > body) { refusal = "index-format"; return null; }
            var mode = BinaryPrimitives.ReadUInt32BigEndian(data[(at + 24)..]);
            var flags = BinaryPrimitives.ReadUInt16BigEndian(data[(at + 60)..]);
            var nameStart = at + Fixed;
            if ((flags & 0x4000) != 0)
            {
                if (version < 3 || nameStart + 2 > body) { refusal = "index-flags"; return null; }
                var extended = BinaryPrimitives.ReadUInt16BigEndian(data[nameStart..]);
                // 0x4000 skip-worktree, 0x2000 intent-to-add; anything else is unknown to git as well.
                if ((extended & ~0x6000) != 0) { refusal = "index-flags"; return null; }
                nameStart += 2;
            }
            if ((mode & 0xF000) == 0x4000) { refusal = "sparse-index"; return null; }
            byte[] name;
            if (version == 4)
            {
                // A varint (git's offset encoding): how many bytes to drop from the previous name, then the rest.
                var p = nameStart;
                if (p >= body) { refusal = "index-format"; return null; }
                int c = data[p++];
                long strip = c & 127;
                while ((c & 128) != 0)
                {
                    if (p >= body || strip > int.MaxValue >> 8) { refusal = "index-format"; return null; }
                    c = data[p++];
                    strip = ((strip + 1) << 7) + (c & 127);
                }
                var nul = data[p..body].IndexOf((byte)0);
                if (nul < 0 || strip > previous.Length) { refusal = "index-format"; return null; }
                var kept = previous.Length - (int)strip;
                name = new byte[kept + nul];
                previous.AsSpan(0, kept).CopyTo(name);
                data.Slice(p, nul).CopyTo(name.AsSpan(kept));
                at = p + nul + 1;
            }
            else
            {
                int nameLength = flags & 0xFFF;
                if (nameLength == 0xFFF)
                {
                    var nul = data[nameStart..body].IndexOf((byte)0);
                    if (nul < 0) { refusal = "index-format"; return null; }
                    nameLength = nul;
                }
                if (nameStart + nameLength >= body || data[nameStart + nameLength] != 0) { refusal = "index-format"; return null; }
                name = data.Slice(nameStart, nameLength).ToArray();
                // Entries are padded with 1-8 NULs to a multiple of eight bytes from the entry start.
                at += (nameStart - at + nameLength + 8) & ~7;
            }
            if (ValidName(name) is not { } path) { refusal = "index-name"; return null; }
            paths.Add(OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path);
            previous = name;
        }
        while (at < body)
        {
            if (at + 8 > body) { refusal = "index-format"; return null; }
            var signature = data.Slice(at, 4);
            var size = BinaryPrimitives.ReadUInt32BigEndian(data[(at + 4)..]);
            if (size > (uint)(body - at - 8)) { refusal = "index-format"; return null; }
            if (signature[0] is < (byte)'A' or > (byte)'Z')
            {
                refusal = signature.SequenceEqual("link"u8) ? "split-index"
                    : signature.SequenceEqual("sdir"u8) ? "sparse-index"
                    : "index-extension";
                return null;
            }
            at += 8 + (int)size;
        }
        return paths;
    }

    private static string? ValidName(byte[] name)
    {
        if (name.Length == 0 || name[0] == (byte)'/' || name[^1] == (byte)'/') return null;
        foreach (var b in name)
            if (b < 0x20 || b == 0x7f) return null;
        string path;
        try { path = StrictUtf8.GetString(name); }
        catch (DecoderFallbackException) { return null; }
        foreach (var part in path.Split('/'))
            if (part is "" or "." or "..") return null;
        return path;
    }

    /// <summary>
    /// A file's identity and change stamp without reading it: size, last-write and change times (FILETIME ticks) and
    /// the file id. Absent (<see cref="Exists"/> false) only when the name does not exist (Windows ERROR_FILE_NOT_FOUND
    /// or ERROR_PATH_NOT_FOUND, Linux ENOENT or ENOTDIR); any other failure (access denied, delete pending, a path the
    /// call cannot take) is <see cref="Failed"/> with the error code, and the caller refuses: a stamp that cannot be
    /// read never reads as "no index". <see cref="HasId"/>: a file id was read (Windows volume serial and file index,
    /// Linux device and inode). <see cref="UniqueId"/>: that id cannot repeat for a rewritten file (NTFS only, whose
    /// 64-bit id carries a sequence number); false on Linux (an inode is reused at once) and on any other Windows
    /// filesystem (ReFS, whose real ids are 128-bit, FAT, network filesystems).
    /// </summary>
    internal readonly record struct FileStamp(bool Exists, long Size, long Modified, long Changed, ulong Volume, ulong Id,
        bool HasId, bool UniqueId = false, int Failed = 0)
    {
        internal static FileStamp Of(string path, bool identityOnlyForDirectory = false)
        {
            if (OperatingSystem.IsWindows()) return Windows(path, identityOnlyForDirectory);
            if (OperatingSystem.IsLinux()) return Linux(path, identityOnlyForDirectory);
            try
            {
                var attributes = File.GetAttributes(path);
                var info = new FileInfo(path);
                return (attributes & FileAttributes.Directory) != 0 && identityOnlyForDirectory
                    ? new(true, 0, 0, 0, 0, 0, false)
                    : new(true, info.Length, info.LastWriteTimeUtc.ToFileTimeUtc(), info.LastWriteTimeUtc.ToFileTimeUtc(), 0, 0, false);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return default; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(false, 0, 0, 0, 0, 0, false, false, -1); }
        }

        // \\?\ takes the path as is, past MAX_PATH even with long paths disabled (the paths here are full and normalised).
        internal static string Extended(string path) =>
            path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
            : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..]
            : @"\\?\" + path;

        // Per volume (serial and mount root): local NTFS, whose file id alone shows a rewrite. A share reporting NTFS
        // (Samba, a Windows server) is not trusted: its ids are whatever the server maps.
        private static readonly ConcurrentDictionary<(uint Serial, string Root), bool> LocalNtfsVolumes = new();

        private static FileStamp Windows(string path, bool identityOnlyForDirectory)
        {
            // FILE_READ_ATTRIBUTES, every share mode, OPEN_EXISTING, backup semantics (directories) and no reparse follow.
            using var handle = CreateFile(Extended(path), 0x80, 7, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                return error is 2 or 3 ? default : new(false, 0, 0, 0, 0, 0, false, false, error);
            }
            if (!GetFileInformationByHandle(handle, out var info))
                return new(false, 0, 0, 0, 0, 0, false, false, Marshal.GetLastWin32Error());
            var id = ((ulong)info.IndexHigh << 32) | info.IndexLow;
            var unique = LocalNtfs(path, info.VolumeSerial, handle);
            if (identityOnlyForDirectory && (info.Attributes & 0x10) != 0)
                return new(true, 0, 0, 0, info.VolumeSerial, id, true, unique);
            // ChangeTime (FILE_BASIC_INFO): set by the system on every change, rename included; the creation time is not
            // (file tunnelling hands a renamed-over name its predecessor's creation time).
            if (!GetFileInformationByHandleEx(handle, 0, out BasicInformation basic, Marshal.SizeOf<BasicInformation>()))
                return new(false, 0, 0, 0, 0, 0, false, false, Marshal.GetLastWin32Error());
            return new(true, ((long)info.SizeHigh << 32) | info.SizeLow, info.LastWrite, basic.Change, info.VolumeSerial, id, true, unique);
        }

        // Decided once per (volume serial, path root): not a UNC path, not on a DRIVE_REMOTE root, the opened file has no
        // remote protocol (a symbolic link into a share), and the filesystem is NTFS.
        private static bool LocalNtfs(string path, uint serial, SafeFileHandle handle)
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || Path.GetPathRoot(path) is not { Length: > 0 } root)
                return false;
            return LocalNtfsVolumes.GetOrAdd((serial, root), key =>
                GetDriveType(key.Root) != 4
                && !GetFileInformationByHandleEx(handle, 13, out RemoteProtocolInformation _, Marshal.SizeOf<RemoteProtocolInformation>())
                && FileSystemName(handle) == "NTFS");
        }

        // FILE_REMOTE_PROTOCOL_INFO (FileRemoteProtocolInfo, class 13): filled only for a file on a remote filesystem.
        [StructLayout(LayoutKind.Sequential)]
        private struct RemoteProtocolInformation
        {
            public ushort StructureVersion, StructureSize;
            public uint Protocol;
            public ushort ProtocolMajorVersion, ProtocolMinorVersion, ProtocolRevision, Reserved;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public uint[] GenericReserved;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public uint[] ProtocolSpecific;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out RemoteProtocolInformation info, int size);

        // DRIVE_REMOTE is 4.
        [DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", CharSet = CharSet.Unicode)]
        private static extern uint GetDriveType(string root);

        private static string? FileSystemName(SafeFileHandle handle)
        {
            var name = new StringBuilder(64);
            return GetVolumeInformationByHandle(handle, null, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, name, name.Capacity)
                ? name.ToString() : null;
        }

        private static FileStamp Linux(string path, bool identityOnlyForDirectory)
        {
            // statx's 256-byte layout is the same on x64 and arm64. AT_FDCWD, AT_SYMLINK_NOFOLLOW, STATX_BASIC_STATS.
            Span<byte> buffer = stackalloc byte[256];
            if (Statx(-100, path, 0x100, 0x7FF, ref MemoryMarshal.GetReference(buffer)) != 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                return errno is 2 or 20 ? default : new(false, 0, 0, 0, 0, 0, false, false, errno);
            }
            // stx_mask: what the filesystem filled in. No inode, no id; no ctime, Changed 0 (never aged, never reused).
            var mask = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
            var hasId = (mask & 0x100) != 0;
            var mode = BinaryPrimitives.ReadUInt16LittleEndian(buffer[28..]);
            var inode = BinaryPrimitives.ReadUInt64LittleEndian(buffer[32..]);
            var device = ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(buffer[136..]) << 32) | BinaryPrimitives.ReadUInt32LittleEndian(buffer[140..]);
            if (identityOnlyForDirectory && (mode & 0xF000) == 0x4000) return new(true, 0, 0, 0, device, inode, hasId);
            var size = (long)BinaryPrimitives.ReadUInt64LittleEndian(buffer[40..]);
            var changed = (mask & 0x80) != 0 ? FileTime(buffer[96..]) : 0;
            return new(true, size, FileTime(buffer[112..]), changed, device, inode, hasId);
        }

        // A statx timestamp (seconds, nanoseconds) as a FILETIME, as Windows reports times (100 ns ticks since 1601).
        private static long FileTime(ReadOnlySpan<byte> timestamp) =>
            DateTime.UnixEpoch.AddTicks(BinaryPrimitives.ReadInt64LittleEndian(timestamp) * TimeSpan.TicksPerSecond
                + BinaryPrimitives.ReadUInt32LittleEndian(timestamp[8..]) / 100).ToFileTimeUtc();

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct ByHandleInformation
        {
            public uint Attributes;
            public long Creation, LastAccess, LastWrite;
            public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicInformation
        {
            public long Creation, LastAccess, LastWrite, Change;
            public uint Attributes;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out BasicInformation info, int size);

        [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumeInformationByHandle(SafeFileHandle handle, StringBuilder? volumeName, int volumeNameSize,
            IntPtr serial, IntPtr maximumComponentLength, IntPtr flags, StringBuilder fileSystemName, int fileSystemNameSize);

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleInformation info);

        [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
        private static extern int Statx(int fd, string path, int flags, uint mask, ref byte buffer);
    }
}
