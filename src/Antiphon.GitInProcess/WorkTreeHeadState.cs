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
/// git's clean conversion is the identity, so an entry that is not a regular file, holds <c>$Id</c> (ident), or whose
/// stat moves while it is read, declines; so does a different blob (git would list it). An entry holding CR, as every
/// text file a Windows checkout has just written, is compared without its CRs, and only where the checkout would write
/// these very bytes (<see cref="CheckedOutAs"/>); line-ending settings as in <see cref="GitStatusConfigAgreement.LibGit2LineEndings"/>. The index must be the same file, by length, mtime and bytes, before and after the listing.
/// </para>
/// </summary>
internal static class WorkTreeHeadState
{
    /// <summary>
    /// git's outputs, without their trailing newlines for the two rev-parse lines; <see cref="TrackedStatus"/> is null
    /// when <see cref="IndexFlags"/> hides a path (a lower-case or <c>S</c> tag: the caller refuses on the flags).
    /// </summary>
    internal sealed record Reading(string TopLevel, string Commit, string IndexFlags, string? TrackedStatus);

    /// <summary>The status form answered.</summary>
    internal static readonly string[] Form = ["status", "--porcelain=v1", "-z", "--untracked-files=no", "--ignore-submodules=none"];

    /// <summary>
    /// Tests only: called with a stage name (<c>head-read</c> after HEAD and the flags are read, <c>status-read</c>
    /// after the status is listed, before the index is checked again) so a test can move the checkout mid-read.
    /// </summary>
    internal static readonly AsyncLocal<Action<string>?> Probe = new();

    /// <summary>Tests only: reads as if the in-process switch were off (<c>ANTIPHON_GIT_INPROCESS=off</c>).</summary>
    internal static readonly AsyncLocal<bool> SwitchedOff = new();

    /// <summary>
    /// The head reading of <paramref name="repository"/> (a checkout root) as the git child would read it: with the
    /// command-level <paramref name="commandConfig"/> (<c>-c key=value</c> pairs as arguments) in
    /// <paramref name="childEnvironment"/> (its whole environment). HEAD, the index flags and the status are read again
    /// after the status, through a second handle: the old git reading compared the work tree with the commit it had read (<c>diff --quiet &lt;commit&gt;</c>),
    /// and the status compares with whatever HEAD is then, so a HEAD that moved in between declines. Any failure
    /// declines (the reason says which); only cancellation and fatal runtime errors pass.
    /// </summary>
    internal static Reading Read(string repository, IReadOnlyList<string> commandConfig,
        IReadOnlyDictionary<string, string?> childEnvironment)
    {
        if (!InProcessGitReads.Enabled || SwitchedOff.Value) throw new WorkTreeIdentityDeclinedException("disabled");
        foreach (var name in InProcessGitReads.RepositoryRedirects)
            if (InProcessGitReads.Redirects(name, childEnvironment.TryGetValue(name, out var value) ? value : null))
                throw new WorkTreeIdentityDeclinedException("environment " + name);
        try
        {
            using var session = new Session(repository);
            var root = session.Root;
            var commit = Head(root, session.Repository);
            var flags = Flags(root, childEnvironment, session.Repository);
            var tags = flags.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(record => record[0]).ToList();
            // A lower-case (assume-unchanged) or S (skip-worktree) tag hides a path: the caller refuses on the flags.
            if (tags.Any(tag => tag == 'S' || tag is >= 'a' and <= 'z'))
                return new Reading(root, commit, flags, null);
            if (tags.FirstOrDefault(tag => tag != 'H') is var other and not '\0')
                throw new WorkTreeIdentityDeclinedException("index-tag " + other);
            Probe.Value?.Invoke("head-read");
            if (session.IndexStamp is null) throw new WorkTreeIdentityDeclinedException("index-missing");
            var status = TrackedStatus(session.Repository, root, commandConfig, childEnvironment);
            Probe.Value?.Invoke("status-read");
            // The second pass, not through the session: a handle opened now shares nothing libgit2 kept from the first
            // (config, attributes, index). It asks everything again, the status included: a tracked file edited after the
            // first pass looked at it, or a changed conversion rule, shows as a different listing.
            using var after = new Repository(root);
            if (Head(root, after) != commit) throw new WorkTreeIdentityDeclinedException("head-moved");
            if (!session.IndexHolds()) throw new WorkTreeIdentityDeclinedException("index-changed");
            if (Flags(root, childEnvironment, after) != flags) throw new WorkTreeIdentityDeclinedException("flags-moved");
            if (TrackedStatus(after, root, commandConfig, childEnvironment) != status) throw new WorkTreeIdentityDeclinedException("status-moved");
            CheckRacyEntries(session, status);
            return new Reading(root, commit, flags, status);
        }
        catch (WorkTreeIdentityDeclinedException) { throw; }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or StackOverflowException))
        {
            throw new WorkTreeIdentityDeclinedException("error " + ex.GetType().Name);
        }
    }

    /// <summary>
    /// The checkout held open for one reading, where each question used to open it again (seven opens a reading, a
    /// third of its cost). libgit2 keeps the index and config it loaded, so the index file's stamp and bytes are taken
    /// before the first question loads it, and the reading declines unless they still hold after the last one
    /// (<see cref="IndexHolds"/>): every answer in between read that one index. HEAD and its ref are read from disk at
    /// each question.
    /// </summary>
    private sealed class Session : IDisposable
    {
        public Repository Repository { get; }
        public string Root { get; }
        public string IndexFile { get; }
        public (long Length, DateTime Written)? IndexStamp { get; }
        public byte[] IndexBytes { get; } = [];

        public Session(string repository)
        {
            // Not a checkout root (a subdirectory: git's discovery), or nothing libgit2 opens.
            try { Repository = new Repository(repository); }
            catch (LibGit2SharpException) { throw new WorkTreeIdentityDeclinedException("toplevel"); }
            try
            {
                var topLevel = Answer(InProcessGitReads.TryAnswer(repository, ["rev-parse", "--show-toplevel"], Repository), "toplevel");
                if (!topLevel.EndsWith('\n')) throw new WorkTreeIdentityDeclinedException("toplevel");
                Root = topLevel[..^1];
                // Named through a link or a subst drive: the questions are asked of the real root, opened as itself.
                if (!GitText.PathsEqual(Root, repository.TrimEnd('\\', '/')))
                {
                    Repository.Dispose();
                    Repository = new Repository(Root);
                }
                IndexFile = Path.Combine(Repository.Info.Path, "index");
                IndexStamp = Stamp(IndexFile);
                if (IndexStamp is not null) IndexBytes = File.ReadAllBytes(IndexFile);
            }
            catch
            {
                Repository.Dispose();
                throw;
            }
        }

        /// <summary>Whether the index file is the one the session started with, by length, mtime and bytes.</summary>
        public bool IndexHolds() =>
            IndexStamp is { } before && Stamp(IndexFile) == before && File.ReadAllBytes(IndexFile).AsSpan().SequenceEqual(IndexBytes);

        public void Dispose() => Repository.Dispose();
    }

    private static string Head(string root, Repository open)
    {
        var commit = Answer(InProcessGitReads.TryAnswer(root, ["rev-parse", "--verify", "HEAD^{commit}"], open), "head");
        return commit.EndsWith('\n') ? commit[..^1] : throw new WorkTreeIdentityDeclinedException("head");
    }

    private static string Flags(string root, IReadOnlyDictionary<string, string?> childEnvironment, Repository open) =>
        Answer(InProcessGitStatus.TryAnswer(root, ["ls-files", "-v", "-z"], childEnvironment, open), "index-flags");

    /// <summary>An exact answer's stdout; declined for no answer, a failure, or a path libgit2 named lossily.</summary>
    private static string Answer(Antiphon.Server.Application.Dtos.LandingGitResult? result, string what) =>
        // libgit2 names a path that is not UTF-8 with U+FFFD in it (CARD-1608): git's strict decode decides.
        result is { ExitCode: 0 } && !result.Output.Contains((char)0xFFFD) ? result.Output
            : throw new WorkTreeIdentityDeclinedException(what);

    /// <summary>
    /// git's stdout for the tracked status of the checkout <paramref name="repo"/> holds open: <see cref="InProcessGitStatus"/>'s listing, with
    /// racy entries still to check (<see cref="CheckRacyEntries"/>); declined (with the reason) otherwise.
    /// </summary>
    private static string TrackedStatus(Repository repo, string root, IReadOnlyList<string> commandConfig,
        IReadOnlyDictionary<string, string?> childEnvironment)
    {
        var overrides = CommandPairs(commandConfig);
        if (repo.Info.IsBare) throw new WorkTreeIdentityDeclinedException("bare");
        if (InProcessGitReads.ConfigOf(repo) is not { } view) throw new WorkTreeIdentityDeclinedException("worktree-config");
        try
        {
            // diff.autoRefreshIndex=false: git diff --quiet calls a stat-only change different, which no status shows.
            if (!AutoRefreshIndex(view.Config, overrides)) throw new WorkTreeIdentityDeclinedException("diff.autoRefreshIndex");
        }
        finally
        {
            if (view.Owned) view.Config.Dispose();
        }
        var answer = InProcessGitStatus.TryAnswer(root, [.. commandConfig, .. Form], childEnvironment, repo);
        if (answer is not { ExitCode: 0 } || answer.Output.Contains((char)0xFFFD))
            throw new WorkTreeIdentityDeclinedException("status " + StatusDecline(root, overrides, childEnvironment));
        return answer.Output;
    }

    /// <summary>
    /// Declines unless every racy entry (see the class summary) whose work-tree column <paramref name="status"/> leaves
    /// blank holds the blob the session's index records.
    /// </summary>
    private static void CheckRacyEntries(Session session, string status)
    {
        if (Entries(session.IndexBytes) is not { } entries) throw new WorkTreeIdentityDeclinedException("index-unreadable");
        // The work-tree column of each row: libgit2 marks a work-tree change only once it found the content (or the
        // kind of file) different, which git finds too. A row with a blank column (a staged change only) is still
        // checked: git re-reading the racy entry could fill that column.
        var workTreeChanged = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in status.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (record.Length < 4 || record[2] != ' ') throw new WorkTreeIdentityDeclinedException("status-record");
            if (record[1] != ' ') workTreeChanged.Add(record[3..]);
        }
        var indexSecond = UnixSeconds(session.IndexStamp!.Value.Written);
        foreach (var entry in entries)
        {
            if (entry.MtimeSeconds < indexSecond || workTreeChanged.Contains(entry.Path)) continue;
            if (!SameBlob(session, entry)) throw new WorkTreeIdentityDeclinedException("racy " + entry.Path);
        }
    }

    /// <summary>The <c>-c key=value</c> pairs of a command's leading config.</summary>
    private static List<KeyValuePair<string, string>> CommandPairs(IReadOnlyList<string> commandConfig)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        for (var at = 0; at + 1 < commandConfig.Count; at += 2)
        {
            var pair = commandConfig[at + 1];
            var equals = pair.IndexOf('=');
            if (commandConfig[at] != "-c" || equals <= 0) throw new WorkTreeIdentityDeclinedException("command-config");
            pairs.Add(new(pair[..equals], pair[(equals + 1)..]));
        }
        return pairs;
    }

    /// <summary>
    /// Whether the child's diff.autoRefreshIndex is true (git's default): the command value, else the repository's
    /// (the hardened child reads no global or system file). A value git would not read as true counts as false.
    /// </summary>
    private static bool AutoRefreshIndex(Configuration config, IReadOnlyList<KeyValuePair<string, string>> overrides)
    {
        const string Key = "diff.autoRefreshIndex";
        string? value;
        var command = overrides.LastOrDefault(pair => string.Equals(pair.Key, Key, StringComparison.OrdinalIgnoreCase));
        if (command.Key is not null) value = command.Value;
        else if (config.Get<string>(Key) is { } entry) value = entry.Value ?? "true"; // a bare key is true
        else return true;
        return value.Trim().ToLowerInvariant() is "true" or "yes" or "on" or "1";
    }

    /// <summary>Why the status listing was git's, for the decline reason only.</summary>
    private static string StatusDecline(string root, IReadOnlyList<KeyValuePair<string, string>> overrides,
        IReadOnlyDictionary<string, string?> childEnvironment)
    {
        try
        {
            using var repo = new Repository(root);
            if (InProcessGitReads.ConfigOf(repo) is not { } view) return "worktree-config";
            try
            {
                return (WorkTreeConversion.GitOnly(repo, view.Config, childEnvironment) is { } conversion ? "conversion: " + conversion : null)
                    ?? (GitStatusConfigAgreement.Disagreement(view.Config, childEnvironment, overrides) is { } config ? "config: " + config : null)
                    ?? "listing";
            }
            finally
            {
                if (view.Owned) view.Config.Dispose();
            }
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or StackOverflowException))
        {
            return "listing";
        }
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
    /// size whose raw bytes (git's clean conversion is the identity without CR or <c>$Id</c>) hash to the index id, or
    /// whose bytes without the CR of each CRLF do and are checked out as the file holds them.
    /// False (the caller declines) for anything else, including a file that changes while it is read.
    /// </summary>
    private static bool SameBlob(Session session, IndexEntry entry)
    {
        if (entry.Mode is not (0x81A4 or 0x81ED)) return false;
        var full = Path.Combine(session.Root, entry.Path.Replace('/', Path.DirectorySeparatorChar));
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
        if (content.AsSpan().IndexOf("$Id"u8) >= 0) return false;
        if (content.AsSpan().IndexOf((byte)'\r') < 0) return BlobId(content).AsSpan().SequenceEqual(entry.Oid);
        return WithoutCrlf(content) is { } stored && BlobId(stored).AsSpan().SequenceEqual(entry.Oid)
            && CheckedOutAs(session.Repository, entry, content);
    }

    private static byte[] BlobId(byte[] content)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha.AppendData(System.Text.Encoding.ASCII.GetBytes("blob " + content.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\0"));
        sha.AppendData(content);
        return sha.GetHashAndReset();
    }

    /// <summary><paramref name="content"/> with every CRLF as LF, or null when a CR stands without its LF.</summary>
    private static byte[]? WithoutCrlf(byte[] content)
    {
        var stored = new byte[content.Length];
        var length = 0;
        for (var i = 0; i < content.Length; i++)
        {
            if (content[i] != (byte)'\r') stored[length++] = content[i];
            else if (i + 1 == content.Length || content[i + 1] != (byte)'\n') return null;
        }
        return stored[..length];
    }

    /// <summary>
    /// Whether a checkout of the entry's blob writes exactly <paramref name="content"/>. The blob holds no CR, so a CR
    /// in what is written means the path is converted text, and git's clean conversion of it takes the CRs out again.
    /// </summary>
    private static bool CheckedOutAs(Repository repo, IndexEntry entry, byte[] content)
    {
        if (repo.Lookup<Blob>(new ObjectId(entry.Oid)) is not { } blob) return false;
        using var written = new MemoryStream(content.Length);
        using (var stream = blob.GetContentStream(new FilteringOptions(entry.Path))) stream.CopyTo(written);
        return written.GetBuffer().AsSpan(0, (int)written.Length).SequenceEqual(content);
    }

    private static (long Length, DateTime Written)? Stamp(string file)
    {
        var info = new FileInfo(file);
        return info.Exists && (info.Attributes & FileAttributes.ReparsePoint) == 0 ? (info.Length, info.LastWriteTimeUtc) : null;
    }

    private static long UnixSeconds(DateTime utc) => (utc.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerSecond;
}
