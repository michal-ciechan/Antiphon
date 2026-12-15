using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Checkpoints;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// An in-memory <see cref="ICheckpointGit"/> for checkpoint logic tests (group-110 round 14, the git seam). Only the
/// <c>.git</c> answers are faked: HEAD (branch, detached or unborn) and its committed tree, the index with its
/// assume-unchanged and skip-worktree flags, and the ignore rules. The work tree is the real disk under
/// <see cref="Root"/>, so content stamps, the scripted build and disk shapes stay real; status is computed by hashing
/// the disk files against the index with git's blob id (<c>blob &lt;length&gt;\0</c> SHA-1), so index ids match a
/// real repository's. No <c>.git</c> directory is written (a test root holds none, so HostCleanup's write vetoes see
/// no repository). Mutators stand in for the fixture's <c>git add / restore / update-index / commit</c> children.
/// <para>
/// Modelled: <c>.gitignore</c> files at any depth (blank and <c>#</c> lines, a trailing <c>/</c>, a leading or inner
/// <c>/</c> anchoring, <c>*</c>, <c>?</c>, <c>**</c>, <c>[...]</c>; a <c>!</c> re-include throws), regular files, the executable bit off
/// Windows (core.filemode), symbolic links (mode 120000). Not modelled, left to the contract tests
/// (CheckpointGitFidelityTests) and the real-git classes: rename detection, submodules and gitlinks, CRLF, filters and
/// attributes, racy-git stat rules (the fake always hashes), index versions, linked worktrees, the Windows case fold,
/// merges and conflict stages, global and system excludes, and which reader (libgit2 or git) answered.
/// </para>
/// <para>
/// Fault injection: <see cref="Fail"/> makes one operation refuse with a code (a <see cref="GitAnswer{T}"/> error, or
/// a <see cref="SourceReadException"/> for the source readings); <see cref="BeforeRead"/> runs before every answer, so
/// a test can change the checkout between two reads.
/// </para>
/// </summary>
internal sealed class InMemoryCheckpointGit : ICheckpointGit
{
    public const string RegularMode = "100644";
    public const string ExecutableMode = "100755";
    public const string LinkMode = "120000";

    private readonly object _gate = new();
    private readonly Dictionary<string, IndexEntry> _index = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, TreeEntry>> _commits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _objects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _failures = new(StringComparer.Ordinal);
    private Dictionary<string, TreeEntry> _headTree = new(StringComparer.Ordinal);
    private string? _head;
    private string? _branch;
    private int _commitCount;

    public InMemoryCheckpointGit(string root, string branch = "main")
    {
        Root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _branch = branch;
    }

    /// <summary>The work tree, as a full path with this platform's separators.</summary>
    public string Root { get; }

    /// <summary>The toplevel as git prints it (forward slashes).</summary>
    public string TopLevelText => Root.Replace('\\', '/');

    /// <summary>The HEAD commit id, or null while HEAD is unborn.</summary>
    public string? HeadCommit { get { lock (_gate) return _head; } }

    /// <summary>Runs before every answer with the operation name (a test's "change between reads").</summary>
    public Action<string>? BeforeRead { get; set; }

    /// <summary>Every answered operation, in order (tests assert what the code under test asked).</summary>
    public List<string> Reads { get; } = [];

    // ---- Mutators (the fixture's git children) ----

    /// <summary><c>git add -A</c>: stages every non-ignored file and every tracked change, removes deleted entries.</summary>
    public void AddAll() => Add("", force: false);

    /// <summary>
    /// <c>git add [-f] -- &lt;path&gt;</c> (since git 2.0 the same as <c>-A</c> for the pathspec): a file is staged, a
    /// directory's files are staged (ignored ones only with <paramref name="force"/>) and its deleted entries removed,
    /// a deleted tracked path is removed from the index. An ignored path without force throws, as git refuses it.
    /// </summary>
    public void Add(string path, bool force = false)
    {
        lock (_gate)
        {
            var relative = Normalize(path);
            var full = Full(relative);
            if (relative.Length > 0 && Disk(relative) is { } file)
            {
                if (!_index.ContainsKey(relative) && !force && IsIgnored(relative, isDirectory: false))
                    throw new InvalidOperationException("The following paths are ignored by one of your .gitignore files: " + relative);
                Stage(relative, file);
                return;
            }
            if (relative.Length == 0 || IsDirectory(full))
            {
                var prefix = relative.Length == 0 ? "" : relative + "/";
                var walk = Walk();
                foreach (var candidate in walk.Untracked.Where(p => p.StartsWith(prefix, StringComparison.Ordinal)))
                    Stage(candidate, Disk(candidate)!.Value);
                if (force)
                    foreach (var candidate in walk.Ignored.Where(p => p.StartsWith(prefix, StringComparison.Ordinal)))
                        Stage(candidate, Disk(candidate)!.Value);
                foreach (var tracked in _index.Keys.Where(p => p.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                {
                    if (Disk(tracked) is { } current) Stage(tracked, current);
                    else _index.Remove(tracked);
                }
                return;
            }
            if (!_index.Remove(relative))
                throw new InvalidOperationException("pathspec '" + relative + "' did not match any files");
        }
    }

    /// <summary><c>git restore --staged -- &lt;path&gt;</c>: the index entry (or every entry under a directory) back to HEAD's.</summary>
    public void Unstage(string path)
    {
        lock (_gate)
        {
            var relative = Normalize(path);
            var prefix = relative + "/";
            var paths = _index.Keys.Concat(_headTree.Keys)
                .Where(p => p == relative || p.StartsWith(prefix, StringComparison.Ordinal)).Distinct().ToList();
            foreach (var candidate in paths)
            {
                if (_headTree.TryGetValue(candidate, out var head)) _index[candidate] = new IndexEntry(head.Mode, head.Oid);
                else _index.Remove(candidate);
            }
        }
    }

    /// <summary><c>git rm --cached -- &lt;path&gt;</c>: the entry leaves the index; the file stays on disk.</summary>
    public void RemoveCached(string path)
    {
        lock (_gate)
            if (!_index.Remove(Normalize(path))) throw new InvalidOperationException("pathspec did not match");
    }

    /// <summary><c>git update-index --[no-]assume-unchanged</c>.</summary>
    public void SetAssumeUnchanged(string path, bool value = true) => Flag(path, entry => entry with { AssumeUnchanged = value });

    /// <summary><c>git update-index --[no-]skip-worktree</c>.</summary>
    public void SetSkipWorktree(string path, bool value = true) => Flag(path, entry => entry with { SkipWorktree = value });

    /// <summary>
    /// <c>git commit</c>: HEAD's tree becomes the index. <paramref name="id"/> pins the commit id (a contract test
    /// passes the real repository's); otherwise a stable 40-hex id is made up.
    /// </summary>
    public string Commit(string? id = null)
    {
        lock (_gate)
        {
            var tree = _index.Where(pair => pair.Value.Stage == 0)
                .ToDictionary(pair => pair.Key, pair => new TreeEntry(pair.Value.Mode, pair.Value.Oid), StringComparer.Ordinal);
            if (id is null)
            {
                var text = new StringBuilder("commit ").Append(++_commitCount).Append('\n').Append(_head ?? "").Append('\n');
                foreach (var pair in tree.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    text.Append(pair.Value.Mode).Append(' ').Append(pair.Value.Oid).Append('\t').Append(pair.Key).Append('\n');
                id = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(text.ToString())));
            }
            _commits[id] = tree;
            _headTree = new Dictionary<string, TreeEntry>(tree, StringComparer.Ordinal);
            _head = id;
            return id;
        }
    }

    /// <summary><c>git checkout --detach</c>: HEAD stays at its commit, with no branch.</summary>
    public void Detach()
    {
        lock (_gate) _branch = null;
    }

    /// <summary>The next <paramref name="operation"/> (a method name such as "TopLevel" or "ReadSource") refuses with <paramref name="code"/>; null clears it.</summary>
    public void Fail(string operation, string? code)
    {
        lock (_gate)
        {
            if (code is null) _failures.Remove(operation);
            else _failures[operation] = code;
        }
    }

    /// <summary>The index as <c>git ls-files -s</c> prints it, one "mode oid stage\tpath" line per entry.</summary>
    public string IndexListing()
    {
        lock (_gate)
            return string.Concat(_index.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => pair.Value.Mode + " " + pair.Value.Oid + " " + pair.Value.Stage + "\t" + pair.Key + "\n"));
    }

    /// <summary>git's blob id for <paramref name="bytes"/>: SHA-1 over <c>blob &lt;length&gt;\0</c> and the bytes.</summary>
    public static string BlobOid(byte[] bytes)
    {
        var header = Encoding.ASCII.GetBytes("blob " + bytes.Length + "\0");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha.AppendData(header);
        sha.AppendData(bytes);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    // ---- ICheckpointGit ----

    public IDisposable ReadBatch() => NoBatch.Instance;

    public GitAnswer<string> TopLevel(string directory)
    {
        lock (_gate)
        {
            if (Begin(nameof(TopLevel)) is { } failed) return GitAnswer<string>.Refused(failed);
            // git cannot start in a folder that does not exist.
            if (!Directory.Exists(directory)) return GitAnswer<string>.Refused("git-unavailable");
            return Inside(directory) ? GitAnswer<string>.Of(TopLevelText) : GitAnswer<string>.Refused("git-failed");
        }
    }

    public GitAnswer<string> Head(string repository)
    {
        lock (_gate)
        {
            if (Begin(nameof(Head)) is { } failed) return GitAnswer<string>.Refused(failed);
            return Inside(repository) && _head is not null ? GitAnswer<string>.Of(_head) : GitAnswer<string>.Refused("git-failed");
        }
    }

    public GitAnswer<IReadOnlyDictionary<string, string>> IndexEntries(string repository)
    {
        lock (_gate)
        {
            if (Begin(nameof(IndexEntries)) is { } failed) return GitAnswer<IReadOnlyDictionary<string, string>>.Refused(failed);
            if (!Inside(repository)) return GitAnswer<IReadOnlyDictionary<string, string>>.Refused("git-failed");
            return GitAnswer<IReadOnlyDictionary<string, string>>.Of(_index.ToDictionary(
                pair => pair.Key, pair => pair.Value.Mode + " " + pair.Value.Oid + " " + pair.Value.Stage, StringComparer.Ordinal));
        }
    }

    public GitAnswer<IReadOnlyList<string>> OtherPaths(string repository, bool ignored)
    {
        lock (_gate)
        {
            if (Begin(nameof(OtherPaths)) is { } failed) return GitAnswer<IReadOnlyList<string>>.Refused(failed);
            if (!Inside(repository)) return GitAnswer<IReadOnlyList<string>>.Refused("git-failed");
            var walk = Walk();
            return GitAnswer<IReadOnlyList<string>>.Of(ignored ? walk.Ignored : walk.Untracked);
        }
    }

    public GitAnswer<IReadOnlyList<string>> DirtyTrackedPaths(string repository)
    {
        lock (_gate)
        {
            if (Begin(nameof(DirtyTrackedPaths)) is { } failed) return GitAnswer<IReadOnlyList<string>>.Refused(failed);
            if (!Inside(repository)) return GitAnswer<IReadOnlyList<string>>.Refused("git-failed");
            return GitAnswer<IReadOnlyList<string>>.Of(Changes().Select(change => change.Path).ToList());
        }
    }

    public SourceRead ReadSource(string repository)
    {
        lock (_gate)
        {
            if (Begin(nameof(ReadSource)) is { } failed) throw new SourceReadException(failed);
            if (!Inside(repository)) throw new SourceReadException("root_invalid");
            if (_head is null) throw new SourceReadException("head_invalid");
            if (HiddenEntry()) throw new SourceReadException("indexed_path_hidden");
            var entries = new List<SourceReadEntry>();
            foreach (var change in Changes())
                entries.Add(new SourceReadEntry(change.Path, change.Head?.Mode, change.Head?.Oid, change.Index?.Mode, change.Index?.Oid));
            foreach (var untracked in Walk().Untracked)
                entries.Add(new SourceReadEntry(untracked, null, null, null, null));
            return new SourceRead(Root, _head, entries);
        }
    }

    public (HeadReading First, HeadReading Second) ReadHeadTwice(string repository)
    {
        // Two separate readings: a BeforeRead change between them is a capture_changed for the caller.
        var first = ReadHeadOnce(repository);
        var second = ReadHeadOnce(repository);
        return (first, second);
    }

    public string DescribeHead(string worktree)
    {
        lock (_gate)
        {
            if (Begin(nameof(DescribeHead)) is { } failed) return failed;
            return Inside(worktree) && _head is not null ? _head : "git-failed 128";
        }
    }

    public string DescribeBranch(string worktree)
    {
        lock (_gate)
        {
            if (Begin(nameof(DescribeBranch)) is { } failed) return failed;
            if (!Inside(worktree) || _head is null) return "git-failed 128";
            return _branch ?? "HEAD";
        }
    }

    public string DiagnosticSnapshot(string worktree, bool trackedOnly)
    {
        lock (_gate)
        {
            if (Begin(nameof(DiagnosticSnapshot)) is { } failed) return failed;
            // The real snapshot's lines (AppendLine); only HEAD= and branch= are modelled exactly.
            var text = new StringBuilder();
            var known = Inside(worktree) && _head is not null;
            text.AppendLine("HEAD=" + (known ? _head : "git-failed 128"));
            text.AppendLine("branch=" + (known ? _branch ?? "HEAD" : "git-failed 128"));
            text.AppendLine("status:");
            if (Inside(worktree))
            {
                foreach (var change in Changes()) text.AppendLine(change.X + "" + change.Y + " " + change.Path);
                if (!trackedOnly)
                    foreach (var untracked in Walk().Untracked) text.AppendLine("?? " + untracked);
            }
            text.AppendLine("log:");
            text.AppendLine(known ? _head![..7] + " fixture" : "git-failed 128");
            return text.ToString();
        }
    }

    public byte[] ReadCommittedFile(string repository, string commit, string path)
    {
        lock (_gate)
        {
            var revision = commit + ":" + path;
            if (Begin(nameof(ReadCommittedFile)) is not null || !Inside(repository)) throw new IOException("git show " + revision + " failed");
            var id = commit == "HEAD" ? _head : commit;
            if (id is null || !_commits.TryGetValue(id, out var tree) || !tree.TryGetValue(path, out var entry))
                throw new IOException("git show " + revision + " failed");
            return _objects[entry.Oid].ToArray();
        }
    }

    // ---- Internals ----

    private HeadReading ReadHeadOnce(string repository)
    {
        lock (_gate)
        {
            if (Begin(nameof(ReadHeadTwice)) is { } failed) throw new SourceReadException(failed);
            if (!Inside(repository)) throw new SourceReadException("git_exit");
            if (_head is null) throw new SourceReadException("git_exit");
            if (HiddenEntry()) return HeadReading.Hidden(Root, _head, "indexed_path_hidden");
            var status = new List<byte>();
            foreach (var change in Changes())
                status.AddRange(Encoding.UTF8.GetBytes(change.X + "" + change.Y + " " + change.Path + "\0"));
            // diff --quiet is not asked, as the in-process reader does not: an empty tracked status is its exit 0.
            return new HeadReading(Root, _head, null, 0, status.ToArray());
        }
    }

    private string? Begin(string operation)
    {
        Reads.Add(operation);
        BeforeRead?.Invoke(operation);
        return _failures.TryGetValue(operation, out var code) ? code : null;
    }

    private bool HiddenEntry() => _index.Values.Any(entry => entry.AssumeUnchanged || entry.SkipWorktree);

    private void Flag(string path, Func<IndexEntry, IndexEntry> change)
    {
        lock (_gate)
        {
            var relative = Normalize(path);
            if (!_index.TryGetValue(relative, out var entry)) throw new InvalidOperationException("not in the index: " + relative);
            _index[relative] = change(entry);
        }
    }

    private void Stage(string relative, DiskEntry file)
    {
        _objects[file.Oid] = file.Bytes;
        var flags = _index.TryGetValue(relative, out var old) ? old : null;
        _index[relative] = new IndexEntry(file.Mode, file.Oid)
        {
            AssumeUnchanged = flags?.AssumeUnchanged ?? false,
            SkipWorktree = flags?.SkipWorktree ?? false,
        };
    }

    /// <summary>The tracked changes git status lists (no renames), with porcelain v1's X (index vs HEAD) and Y (work tree vs index).</summary>
    private List<Change> Changes()
    {
        var changes = new List<Change>();
        foreach (var path in _headTree.Keys.Union(_index.Keys, StringComparer.Ordinal).OrderBy(p => p, Utf8Order.Instance))
        {
            _headTree.TryGetValue(path, out var head);
            _index.TryGetValue(path, out var index);
            var x = head is null ? (index is null ? ' ' : 'A')
                : index is null ? 'D'
                : head.Mode == index.Mode && head.Oid == index.Oid ? ' '
                : IsLink(head.Mode) != IsLink(index.Mode) ? 'T' : 'M';
            var y = ' ';
            if (index is not null && !index.AssumeUnchanged && !index.SkipWorktree)
            {
                var disk = Disk(path);
                y = disk is not { } file ? 'D'
                    : file.Oid == index.Oid && file.Mode == index.Mode ? ' '
                    : IsLink(file.Mode) != IsLink(index.Mode) ? 'T' : 'M';
            }
            if (x != ' ' || y != ' ')
                changes.Add(new Change(path, x, y, head, index is null ? null : new TreeEntry(index.Mode, index.Oid)));
        }
        return changes;
    }

    private static bool IsLink(string mode) => mode == LinkMode;

    /// <summary>The untracked files (not in the index) under the root, split into listed and ignored, in git's byte order.</summary>
    private (List<string> Untracked, List<string> Ignored) Walk()
    {
        var untracked = new List<string>();
        var ignored = new List<string>();
        WalkDirectory("", [], false, untracked, ignored);
        untracked.Sort(Utf8Order.Instance);
        ignored.Sort(Utf8Order.Instance);
        return (untracked, ignored);
    }

    private void WalkDirectory(string relativeDirectory, List<IgnoreRule> inherited, bool directoryIgnored,
        List<string> untracked, List<string> ignored)
    {
        var full = Full(relativeDirectory);
        var rules = inherited;
        var ignoreFile = Path.Combine(full, ".gitignore");
        if (!directoryIgnored && File.Exists(ignoreFile) && new FileInfo(ignoreFile).LinkTarget is null)
            rules = [.. inherited, .. IgnoreRule.Parse(File.ReadAllText(ignoreFile), relativeDirectory)];
        foreach (var entry in new DirectoryInfo(full).EnumerateFileSystemInfos())
        {
            if (entry.Name == ".git") continue;
            var relative = relativeDirectory + entry.Name;
            var link = entry.LinkTarget is not null || entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
            if (!link && entry is DirectoryInfo)
            {
                WalkDirectory(relative + "/", rules, directoryIgnored || IgnoreRule.Matches(rules, relative, isDirectory: true),
                    untracked, ignored);
                continue;
            }
            if (_index.ContainsKey(relative)) continue;
            (directoryIgnored || IgnoreRule.Matches(rules, relative, isDirectory: false) ? ignored : untracked).Add(relative);
        }
    }

    /// <summary>Whether <paramref name="relative"/> is ignored: an ignored parent directory, or its own last matching rule.</summary>
    private bool IsIgnored(string relative, bool isDirectory)
    {
        var parts = relative.Split('/');
        var rules = new List<IgnoreRule>();
        var directory = "";
        for (var i = 0; i < parts.Length; i++)
        {
            var ignoreFile = Path.Combine(Full(directory), ".gitignore");
            if (File.Exists(ignoreFile)) rules.AddRange(IgnoreRule.Parse(File.ReadAllText(ignoreFile), directory));
            var current = directory + parts[i];
            var last = i == parts.Length - 1;
            if (IgnoreRule.Matches(rules, current, isDirectory: !last || isDirectory)) return true;
            directory = current + "/";
        }
        return false;
    }

    private DiskEntry? Disk(string relative)
    {
        var full = Full(relative);
        var info = new FileInfo(full);
        if (info.LinkTarget is { } target)
        {
            var bytes = Encoding.UTF8.GetBytes(target);
            return new DiskEntry(LinkMode, BlobOid(bytes), bytes);
        }
        if (Directory.Exists(full) || !info.Exists) return null;
        var content = File.ReadAllBytes(full);
        var mode = !OperatingSystem.IsWindows() && (info.UnixFileMode & UnixFileMode.UserExecute) != 0 ? ExecutableMode : RegularMode;
        return new DiskEntry(mode, BlobOid(content), content);
    }

    private static bool IsDirectory(string full) => Directory.Exists(full) && new DirectoryInfo(full).LinkTarget is null;

    private string Full(string relative) =>
        relative.Length == 0 ? Root : Path.Combine(Root, relative.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar));

    private static string Normalize(string path)
    {
        var relative = path.Replace('\\', '/').Trim('/');
        return relative == "." ? "" : relative;
    }

    private bool Inside(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var full = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(full, Root, comparison) || full.StartsWith(Root + Path.DirectorySeparatorChar, comparison);
    }

    private sealed record IndexEntry(string Mode, string Oid, int Stage = 0)
    {
        public bool AssumeUnchanged { get; init; }
        public bool SkipWorktree { get; init; }
    }

    private sealed record TreeEntry(string Mode, string Oid);

    private readonly record struct DiskEntry(string Mode, string Oid, byte[] Bytes);

    private sealed record Change(string Path, char X, char Y, TreeEntry? Head, TreeEntry? Index);

    private sealed class NoBatch : IDisposable
    {
        public static readonly NoBatch Instance = new();
        public void Dispose() { }
    }

    /// <summary>git's path order: the UTF-8 bytes, compared unsigned.</summary>
    private sealed class Utf8Order : IComparer<string>
    {
        public static readonly Utf8Order Instance = new();
        public int Compare(string? left, string? right) =>
            ((ReadOnlySpan<byte>)Encoding.UTF8.GetBytes(left ?? "")).SequenceCompareTo(Encoding.UTF8.GetBytes(right ?? ""));
    }

    /// <summary>One <c>.gitignore</c> line, relative to the directory holding the file.</summary>
    private sealed record IgnoreRule(string BaseDirectory, Regex Pattern, bool DirectoryOnly, bool Negated, bool Anchored)
    {
        public static IEnumerable<IgnoreRule> Parse(string text, string baseDirectory)
        {
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.TrimEnd('\r').TrimEnd(' ');
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var negated = line.StartsWith('!');
                // libgit2 (the adapter's in-process reader) and git disagreed on a nested re-include in the contract
                // scenario, so the fake does not guess: a test that needs one uses real git.
                if (negated) throw new NotSupportedException("InMemoryCheckpointGit does not model '!' re-includes: " + raw);
                var directoryOnly = line.EndsWith('/');
                line = line.TrimEnd('/');
                var anchored = line.Contains('/');
                line = line.TrimStart('/');
                if (line.Length == 0) continue;
                yield return new IgnoreRule(baseDirectory, new Regex("^" + Glob(line) + "$", RegexOptions.CultureInvariant),
                    directoryOnly, negated, anchored);
            }
        }

        /// <summary>The last rule matching <paramref name="relative"/> decides; a negated one re-includes.</summary>
        public static bool Matches(IReadOnlyList<IgnoreRule> rules, string relative, bool isDirectory)
        {
            for (var i = rules.Count - 1; i >= 0; i--)
                if (rules[i].Match(relative, isDirectory)) return !rules[i].Negated;
            return false;
        }

        private bool Match(string relative, bool isDirectory)
        {
            if (DirectoryOnly && !isDirectory) return false;
            if (!relative.StartsWith(BaseDirectory, StringComparison.Ordinal)) return false;
            var within = relative[BaseDirectory.Length..];
            return Pattern.IsMatch(Anchored ? within : within[(within.LastIndexOf('/') + 1)..]);
        }

        private static string Glob(string pattern)
        {
            var regex = new StringBuilder();
            for (var i = 0; i < pattern.Length; i++)
            {
                var c = pattern[i];
                if (c == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    var slash = i + 2 < pattern.Length && pattern[i + 2] == '/';
                    regex.Append(slash ? "(?:.*/)?" : ".*");
                    i += slash ? 2 : 1;
                }
                else if (c == '*') regex.Append("[^/]*");
                else if (c == '?') regex.Append("[^/]");
                else if (c == '[' && pattern.IndexOf(']', i + 1) is var close and > 0)
                {
                    var body = pattern[(i + 1)..close];
                    regex.Append('[').Append(body.StartsWith('!') ? "^" + body[1..] : body).Append(']');
                    i = close;
                }
                else if (c == '\\' && i + 1 < pattern.Length) regex.Append(Regex.Escape(pattern[++i].ToString()));
                else regex.Append(Regex.Escape(c.ToString()));
            }
            return regex.ToString();
        }
    }
}
