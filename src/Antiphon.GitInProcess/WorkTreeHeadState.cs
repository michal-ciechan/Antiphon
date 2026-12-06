using System.Buffers.Binary;
using System.Security.Cryptography;
using LibGit2Sharp;

namespace Antiphon.GitInProcess;

/// <summary>
/// libgit2 reading of a checkout for the checkpoint tool's head source mode (the strict mode's counterpart is
/// <see cref="WorkTreeIdentity"/>): the facts the tool's git reading takes from <c>rev-parse --show-toplevel</c>,
/// <c>rev-parse --verify HEAD^{commit}</c>, <c>ls-files -v -z</c> and <c>status --porcelain=v1 -z
/// --untracked-files=no</c>, each as git prints it, read in process so a capture starts no git child. Anything
/// libgit2 cannot answer exactly is declined (<see cref="WorkTreeIdentityDeclinedException"/>) and the caller reads
/// the whole checkout through git instead: the in-process switch off, a child environment that moves the repository,
/// a path that is not a checkout root (a subdirectory: git's discovery), an unborn or unusual HEAD, and every layout
/// the answers below leave to git, so the caller's verdict (refusal code, dirty count, fingerprint) is the same either
/// way (<c>CheckpointHeadSourceInProcessTests</c>). Read errors (libgit2, I/O) decline too: these are the same
/// answers git runners take from <see cref="InProcessGitReads"/> and <see cref="InProcessGitStatus"/>, which read
/// any failure as "ask git".
/// <para>
/// The answers: toplevel and HEAD are <see cref="InProcessGitReads.TryAnswer"/>'s, the index flags
/// <see cref="InProcessGitStatus.TryAnswer"/>'s <c>ls-files -v -z</c> (a version 3 index, where skip-worktree and
/// intent-to-add live, declines), and the tracked status <see cref="InProcessGitStatus.TryAnswer"/>'s listing, all
/// pinned byte for byte against the CLI by <c>LibGit2VsGitWorkingTreeVerdictTests</c> (declining a version 3/4 or
/// split index, sparse checkout, gitlinks, a conflict, a pairable rename, a work-tree conversion libgit2 lacks, config
/// the git child reads differently), judged against the git child's environment and command-level config. The status
/// is asked in the <c>--ignore-submodules=none</c> form without <c>--no-renames</c>: with gitlinks and pairable
/// renames declined, its bytes are the tool's form's. The status is not read when an index flag hides a path (the
/// caller refuses on the flags alone).
/// </para>
/// <para>
/// Racy entries, the one divergence that status verdict accepts and a proof cannot: git re-reads an entry whose mtime
/// is not before the index file's at second precision (no USE_NSEC: Git for Windows and the usual Linux builds),
/// libgit2 only one not before it at nanosecond precision. So for an entry in the index's own second but earlier by
/// nanoseconds whose stat still matches, git compares the content and libgit2 trusts the stat: a same-size edit with
/// its mtime put back is dirty to git and clean to libgit2. Here every entry whose mtime second is not before the
/// index's (git's racy set at either precision) whose work-tree column libgit2 left blank is checked the way git
/// would: its work-tree bytes hashed as a blob and compared with the index id. That is git's comparison only where
/// git's clean conversion is the identity, so an entry that is not a regular file, holds a CR byte (autocrlf,
/// text/eol) or <c>$Id</c> (ident), or whose stat moves while it is read, declines; so does a different blob (git
/// would list it). The index must be the same file, by length, mtime and bytes, before and after the listing.
/// </para>
/// </summary>
internal static class WorkTreeHeadState
{
    /// <summary>
    /// git's outputs, without their trailing newlines for the two rev-parse lines; <see cref="TrackedStatus"/> is null
    /// when <see cref="IndexFlags"/> carries a tag other than <c>H</c> (an index flag the caller refuses).
    /// </summary>
    internal sealed record Reading(string TopLevel, string Commit, string IndexFlags, string? TrackedStatus);

    /// <summary>The status form answered.</summary>
    internal static readonly string[] Form = ["status", "--porcelain=v1", "-z", "--untracked-files=no", "--ignore-submodules=none"];

    /// <summary>
    /// The head reading of <paramref name="repository"/> (a checkout root) as the git child would read it: with the
    /// command-level <paramref name="commandConfig"/> (<c>-c key=value</c> pairs as arguments) in
    /// <paramref name="childEnvironment"/> (its whole environment).
    /// </summary>
    internal static Reading Read(string repository, IReadOnlyList<string> commandConfig,
        IReadOnlyDictionary<string, string?> childEnvironment)
    {
        if (!InProcessGitReads.Enabled) throw new WorkTreeIdentityDeclinedException("disabled");
        foreach (var name in InProcessGitReads.RepositoryRedirects)
            if (InProcessGitReads.Redirects(name, childEnvironment.TryGetValue(name, out var value) ? value : null))
                throw new WorkTreeIdentityDeclinedException("environment " + name);
        try
        {
            var topLevel = Answer(InProcessGitReads.TryAnswer(repository, ["rev-parse", "--show-toplevel"]), "toplevel");
            if (!topLevel.EndsWith('\n')) throw new WorkTreeIdentityDeclinedException("toplevel");
            var root = topLevel[..^1];
            var commit = Answer(InProcessGitReads.TryAnswer(root, ["rev-parse", "--verify", "HEAD^{commit}"]), "head");
            if (!commit.EndsWith('\n')) throw new WorkTreeIdentityDeclinedException("head");
            var flags = Answer(InProcessGitStatus.TryAnswer(root, ["ls-files", "-v", "-z"], childEnvironment), "index-flags");
            var hidden = flags.Split('\0', StringSplitOptions.RemoveEmptyEntries).Any(record => !record.StartsWith("H ", StringComparison.Ordinal));
            var status = hidden ? null : TrackedStatus(root, commandConfig, childEnvironment)
                ?? throw new WorkTreeIdentityDeclinedException("status");
            return new Reading(root, commit[..^1], flags, status);
        }
        catch (Exception ex) when (ex is LibGit2SharpException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new WorkTreeIdentityDeclinedException("read: " + ex.GetType().Name);
        }
    }

    /// <summary>An exact answer's stdout; declined for no answer, a failure, or a path libgit2 named lossily.</summary>
    private static string Answer(Antiphon.Server.Application.Dtos.LandingGitResult? result, string what) =>
        // libgit2 names a path that is not UTF-8 with U+FFFD in it (CARD-1608): git's strict decode decides.
        result is { ExitCode: 0 } && !result.Output.Contains('�') ? result.Output
            : throw new WorkTreeIdentityDeclinedException(what);

    /// <summary>
    /// git's stdout for the tracked status at <paramref name="root"/>, or null (git's): <see cref="InProcessGitStatus"/>'s
    /// listing, with racy entries checked as git checks them (see the class summary).
    /// </summary>
    internal static string? TrackedStatus(string root, IReadOnlyList<string> commandConfig,
        IReadOnlyDictionary<string, string?> childEnvironment)
    {
        string gitDir;
        using (var repo = new Repository(root))
        {
            if (repo.Info.IsBare) return null;
            gitDir = repo.Info.Path;
        }
        var indexFile = Path.Combine(gitDir, "index");
        if (Stamp(indexFile) is not { } before) return null;
        var bytes = File.ReadAllBytes(indexFile);
        if (Entries(bytes) is not { } entries) return null;
        var answer = InProcessGitStatus.TryAnswer(root, [.. commandConfig, .. Form], childEnvironment);
        if (answer is not { ExitCode: 0 } || answer.Output.Contains('�')) return null;
        if (Stamp(indexFile) != before || !File.ReadAllBytes(indexFile).AsSpan().SequenceEqual(bytes)) return null;

        // The work-tree column of each row: libgit2 marks a work-tree change only once it found the content (or the
        // kind of file) different, which git finds too. A row with a blank column (a staged change only) is still
        // checked: git re-reading the racy entry could fill that column.
        var workTreeChanged = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in answer.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (record.Length < 4 || record[2] != ' ') return null;
            if (record[1] != ' ') workTreeChanged.Add(record[3..]);
        }
        var indexSecond = UnixSeconds(before.Written);
        foreach (var entry in entries)
        {
            if (entry.MtimeSeconds < indexSecond || workTreeChanged.Contains(entry.Path)) continue;
            if (!SameBlob(root, entry)) return null;
        }
        return answer.Output;
    }


    internal readonly record struct IndexEntry(string Path, uint Mode, uint MtimeSeconds, uint Size, byte[] Oid);

    /// <summary>
    /// A version 2 SHA-1 index's stage-0 entries (path, mode, mtime second, size, id), or null for anything else:
    /// the same shapes <see cref="InProcessGitStatus.ListIndex"/> refuses (another version, a bad checksum, an
    /// extended flag, a higher stage, a gitlink or unknown mode, a path that is not plain UTF-8, a required extension).
    /// </summary>
    internal static List<IndexEntry>? Entries(ReadOnlySpan<byte> data)
    {
        const int Header = 12, Hash = 20, Fixed = 62;
        if (data.Length < Header + Hash || !data[..4].SequenceEqual("DIRC"u8)
            || BinaryPrimitives.ReadUInt32BigEndian(data[4..]) != 2)
            return null;
        var body = data.Length - Hash;
        if (!SHA1.HashData(data[..body]).AsSpan().SequenceEqual(data[body..])) return null;
        var count = BinaryPrimitives.ReadUInt32BigEndian(data[8..]);
        var entries = new List<IndexEntry>();
        var at = Header;
        var utf8 = new System.Text.UTF8Encoding(false, true);
        for (var i = 0u; i < count; i++)
        {
            if (at + Fixed + 1 > body) return null;
            var mtime = BinaryPrimitives.ReadUInt32BigEndian(data[(at + 8)..]);
            var mode = BinaryPrimitives.ReadUInt32BigEndian(data[(at + 24)..]);
            var size = BinaryPrimitives.ReadUInt32BigEndian(data[(at + 36)..]);
            var flags = BinaryPrimitives.ReadUInt16BigEndian(data[(at + 60)..]);
            if ((flags & 0x7000) != 0) return null;
            if (mode is not (0x81A4 or 0x81ED or 0xA000)) return null;
            var nameStart = at + Fixed;
            int nameLength = flags & 0xFFF;
            if (nameLength == 0xFFF)
            {
                var nul = data[nameStart..body].IndexOf((byte)0);
                if (nul < 0) return null;
                nameLength = nul;
            }
            if (nameLength == 0 || nameStart + nameLength >= body || data[nameStart + nameLength] != 0) return null;
            var name = data.Slice(nameStart, nameLength);
            foreach (var b in name)
                if (b < 0x20 || b == 0x7f) return null;
            string path;
            try { path = utf8.GetString(name); }
            catch (System.Text.DecoderFallbackException) { return null; }
            entries.Add(new IndexEntry(path, mode, mtime, size, data.Slice(at + 40, Hash).ToArray()));
            at += (Fixed + nameLength + 8) & ~7;
        }
        while (at < body)
        {
            if (at + 8 > body) return null;
            var signature = data[at];
            var size = BinaryPrimitives.ReadUInt32BigEndian(data[(at + 4)..]);
            if (signature is < (byte)'A' or > (byte)'Z' || size > (uint)(body - at - 8)) return null;
            at += 8 + (int)size;
        }
        return entries;
    }

    /// <summary>
    /// Whether git, re-reading this racy entry, finds the blob the index records: a regular file of the recorded
    /// size whose raw bytes (git's clean conversion is the identity without CR or <c>$Id</c>) hash to the index id.
    /// False (the caller declines) for anything else, including a file that changes while it is read.
    /// </summary>
    private static bool SameBlob(string root, IndexEntry entry)
    {
        if (entry.Mode is not (0x81A4 or 0x81ED)) return false;
        var full = Path.Combine(root, entry.Path.Replace('/', Path.DirectorySeparatorChar));
        var info = new FileInfo(full);
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        if (info.Length > int.MaxValue / 2 || (uint)info.Length != entry.Size) return false;
        var length = info.Length;
        var written = info.LastWriteTimeUtc;
        byte[] content;
        using (var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (stream.Length != length) return false;
            content = new byte[length];
            stream.ReadExactly(content);
        }
        info.Refresh();
        if (!info.Exists || info.Length != length || info.LastWriteTimeUtc != written) return false;
        if (content.AsSpan().IndexOf((byte)'\r') >= 0 || content.AsSpan().IndexOf("$Id"u8) >= 0) return false;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha.AppendData(System.Text.Encoding.ASCII.GetBytes("blob " + length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\0"));
        sha.AppendData(content);
        return sha.GetHashAndReset().AsSpan().SequenceEqual(entry.Oid);
    }

    private static (long Length, DateTime Written)? Stamp(string file)
    {
        var info = new FileInfo(file);
        return info.Exists && (info.Attributes & FileAttributes.ReparsePoint) == 0 ? (info.Length, info.LastWriteTimeUtc) : null;
    }

    private static long UnixSeconds(DateTime utc) => (utc.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerSecond;
}
