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
/// are taken before the read, so a rewrite during a load is seen by the next lookup. On Linux an inode can be reused
/// at once, so an index whose last write lies within two seconds of the load is not reused (reloaded on each lookup
/// until it ages); on other platforms without a file id nothing is reused.
/// </para>
/// <para>
/// Known limitations, refused (custody leaves the path in place) rather than answered, and documented in
/// docs/testing-and-build.md (Tracked-path check): a split index (a <c>link</c> extension or any <c>sharedindex.*</c>);
/// a sparse index (an <c>sdir</c> extension or a directory entry); any other required (lower-case) index extension; an
/// index version other than 2, 3 or 4; a checksum that does not match (an all-zero checksum, written with
/// index.skipHash, is accepted as git and libgit2 accept it); an index of 0 bytes or over 1 GiB, or a directory there;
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
    private static long _loads;

    /// <summary>Loads made by this process (each an open and a parse). Tests count reuse with it.</summary>
    internal static long Loads => Interlocked.Read(ref _loads);

    private static bool Fold => OperatingSystem.IsWindows();

    private sealed record Loaded(
        string GitDir, FileStamp DotGit, FileStamp Index, FileStamp Config, FileStamp WorktreeConfig,
        string Common, string[] Keys, bool Reusable);

    /// <summary>
    /// Null with <paramref name="tracked"/> set when answered, else the refusal ("tracked-index-refused: &lt;why&gt;").
    /// <paramref name="owner"/> is the checkout root as the caller spells it (the cache key); <paramref name="relatives"/>
    /// are '/'-separated paths inside it, "" for the root itself.
    /// </summary>
    internal static string? Lookup(string owner, IReadOnlyCollection<string> relatives, out bool tracked)
    {
        tracked = false;
        string[] keys;
        if (Cache.TryGetValue(owner, out var cached) && cached.Reusable && Current(owner, cached))
            keys = cached.Keys;
        else
        {
            var loaded = Load(owner, out var refusal);
            if (loaded is null)
            {
                Cache.TryRemove(owner, out _);
                return Refused + refusal;
            }
            Cache[owner] = loaded;
            keys = loaded.Keys;
        }
        tracked = Contains(keys, relatives);
        return null;
    }

    private static bool Current(string owner, Loaded cached) =>
        FileStamp.Of(Path.Combine(owner, ".git"), identityOnlyForDirectory: true) == cached.DotGit
        && FileStamp.Of(Path.Combine(cached.GitDir, "index")) == cached.Index
        && FileStamp.Of(Path.Combine(cached.Common, "config")) == cached.Config
        && FileStamp.Of(Path.Combine(cached.GitDir, "config.worktree")) == cached.WorktreeConfig
        && !SharedIndexBeside(cached.GitDir);

    private static Loaded? Load(string owner, out string? refusal)
    {
        Interlocked.Increment(ref _loads);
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
            var reusable = index.HasId && (OperatingSystem.IsWindows() || !index.Exists
                || started - DateTime.FromFileTimeUtc(index.Modified) > TimeSpan.FromSeconds(2));
            return new Loaded(gitDir, dotGit, index, config, worktreeConfig, common, keys, reusable);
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
    /// A file's identity and change stamp without reading it: size, last-write and change times and the file id.
    /// <see cref="HasId"/> is false where the platform gives no file id (then nothing stamped by it is reused).
    /// </summary>
    internal readonly record struct FileStamp(bool Exists, long Size, long Modified, long Changed, ulong Volume, ulong Id, bool HasId)
    {
        internal static FileStamp Of(string path, bool identityOnlyForDirectory = false)
        {
            if (OperatingSystem.IsWindows()) return Windows(path, identityOnlyForDirectory);
            if (OperatingSystem.IsLinux()) return Linux(path, identityOnlyForDirectory);
            var info = new FileInfo(path);
            return info.Exists ? new(true, info.Length, info.LastWriteTimeUtc.ToFileTimeUtc(), 0, 0, 0, false) : default;
        }

        private static FileStamp Windows(string path, bool identityOnlyForDirectory)
        {
            // FILE_READ_ATTRIBUTES, every share mode, OPEN_EXISTING, backup semantics (directories) and no reparse follow.
            using var handle = CreateFile(path, 0x80, 7, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
            if (handle.IsInvalid) return default;
            if (!GetFileInformationByHandle(handle, out var info)) return default;
            var id = ((ulong)info.IndexHigh << 32) | info.IndexLow;
            if (identityOnlyForDirectory && (info.Attributes & 0x10) != 0)
                return new(true, 0, 0, 0, info.VolumeSerial, id, true);
            return new(true, ((long)info.SizeHigh << 32) | info.SizeLow, info.LastWrite, info.Creation, info.VolumeSerial, id, true);
        }

        private static FileStamp Linux(string path, bool identityOnlyForDirectory)
        {
            // statx's 256-byte layout is the same on x64 and arm64. AT_FDCWD, AT_SYMLINK_NOFOLLOW, STATX_BASIC_STATS.
            Span<byte> buffer = stackalloc byte[256];
            if (Statx(-100, path, 0x100, 0x7FF, ref MemoryMarshal.GetReference(buffer)) != 0) return default;
            var mode = BinaryPrimitives.ReadUInt16LittleEndian(buffer[28..]);
            var inode = BinaryPrimitives.ReadUInt64LittleEndian(buffer[32..]);
            var device = ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(buffer[136..]) << 32) | BinaryPrimitives.ReadUInt32LittleEndian(buffer[140..]);
            if (identityOnlyForDirectory && (mode & 0xF000) == 0x4000) return new(true, 0, 0, 0, device, inode, true);
            var size = (long)BinaryPrimitives.ReadUInt64LittleEndian(buffer[40..]);
            var changed = BinaryPrimitives.ReadInt64LittleEndian(buffer[96..]) * 1_000_000_000 + BinaryPrimitives.ReadUInt32LittleEndian(buffer[104..]);
            var modifiedSeconds = BinaryPrimitives.ReadInt64LittleEndian(buffer[112..]);
            var modifiedNanos = BinaryPrimitives.ReadUInt32LittleEndian(buffer[120..]);
            // Last write as a FILETIME, as Windows reports it (100 ns ticks since 1601), for the reuse age check.
            var modified = DateTime.UnixEpoch.AddTicks(modifiedSeconds * TimeSpan.TicksPerSecond + modifiedNanos / 100).ToFileTimeUtc();
            return new(true, size, modified, changed, device, inode, true);
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct ByHandleInformation
        {
            public uint Attributes;
            public long Creation, LastAccess, LastWrite;
            public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleInformation info);

        [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
        private static extern int Statx(int fd, string path, int flags, uint mask, ref byte buffer);
    }
}
