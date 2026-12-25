using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// The one in-memory git repository model the git fakes share (group-110 round 15). It holds what a repository's
/// <c>.git</c> knows, not how any interface asks for it: the commit graph (parents, committer times, trees and blobs),
/// local and remote refs, worktrees (each path's HEAD, symbolic ref or detached state, and common directory), a
/// per-worktree index with its hidden flags, and <c>.gitignore</c> rules. Adapters translate an interface onto it:
/// <c>InMemoryCheckpointGit</c> (ICheckpointGit, over a real work tree on disk), <c>FakeTaskProgressGit</c>
/// (ITaskProgressGit, a pure commit graph) and <c>FakeRepoToplevel</c> (which checkout a directory is in). The real-git
/// fidelity contracts (CheckpointGitFidelityTests, TaskProgressGitFidelityTests, RepoToplevelFidelityTests) hold the
/// model to git through those adapters.
/// <para>
/// The state is plain collections so a test can shape a world directly; the methods are the git rules over them.
/// Object ids compare case-insensitively (git reads hex either way), ref names and index paths ordinally, worktree
/// paths case-insensitively (the fakes' long-standing Windows-style keys). Not thread-safe: an adapter that is read
/// concurrently locks around it.
/// </para>
/// <para>
/// Not modelled: rename detection, submodules and gitlinks, CRLF, filters and attributes, racy-git stat rules, index
/// versions, the Windows case fold of index paths, merges and conflict stages, packed refs, reflogs, tags, global and
/// system excludes, and <c>!</c> re-includes in ignore files (libgit2 and git disagreed on one, so the model refuses
/// to guess and throws).
/// </para>
/// </summary>
internal sealed class InMemoryGitRepository
{
    public const string RegularMode = "100644";
    public const string ExecutableMode = "100755";
    public const string LinkMode = "120000";

    /// <summary>The key a world uses for "the" checkout's HEAD in <see cref="LocalRefs"/> and <see cref="SymbolicHeads"/>.</summary>
    public const string Head = "HEAD";

    private static readonly IReadOnlyDictionary<string, TreeEntry> EmptyTree =
        new Dictionary<string, TreeEntry>(StringComparer.Ordinal);

    private int _generatedCommits;

    // ---- The commit graph ----

    /// <summary>Every commit the repository has, with its parent ids. A commit is present exactly when it is a key here.</summary>
    public Dictionary<string, HashSet<string>> Parents { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Committer times. A commit with no entry has no readable time: an absent clock never becomes "now", so a fake
    /// cannot manufacture an age.
    /// </summary>
    public Dictionary<string, DateTime> CommitTimes { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Each commit's tree, flattened to path -&gt; (mode, blob id). A graph-only world leaves this empty.</summary>
    public Dictionary<string, IReadOnlyDictionary<string, TreeEntry>> Trees { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Blob contents by id.</summary>
    public Dictionary<string, byte[]> Blobs { get; } = new(StringComparer.OrdinalIgnoreCase);

    // ---- Refs ----

    /// <summary>
    /// Local refs by full name (<c>refs/heads/x</c>, <c>refs/antiphon/...</c>). The <see cref="Head"/> key is the
    /// HEAD of a checkout with no <see cref="HeadsByPath"/> entry.
    /// </summary>
    public Dictionary<string, string> LocalRefs { get; } = new(StringComparer.Ordinal);

    /// <summary>The refs the origin endpoint advertises, by full name.</summary>
    public Dictionary<string, string> RemoteRefs { get; } = new(StringComparer.Ordinal);

    // ---- Worktrees ----

    /// <summary>What each checkout's HEAD resolves to, keyed by path; falls back to <c>LocalRefs["HEAD"]</c>.</summary>
    public Dictionary<string, string> HeadsByPath { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The full ref each checkout's HEAD names (<c>refs/heads/x</c>), keyed by path, or by <see cref="Head"/> for any checkout.</summary>
    public Dictionary<string, string> SymbolicHeads { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Checkouts whose HEAD is detached: no symbolic ref, which is a valid answer, not a failed read.</summary>
    public HashSet<string> DetachedHeads { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Per-path git common directory; falls back to <see cref="CommonDirectory"/>.</summary>
    public Dictionary<string, string> CommonDirectoriesByPath { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The common directory of a checkout with no <see cref="CommonDirectoriesByPath"/> entry.</summary>
    public string CommonDirectory { get; set; } = @"C:\repo";

    /// <summary>Each worktree's index, keyed by path (git keeps one index per worktree).</summary>
    public Dictionary<string, GitIndex> Indexes { get; } = new(StringComparer.OrdinalIgnoreCase);

    // ---- Commit graph rules ----

    public bool HasCommit(string id) => Parents.ContainsKey(id);

    /// <summary>Whether the object store holds <paramref name="id"/> (a commit or a blob).</summary>
    public bool HasObject(string id) => Parents.ContainsKey(id) || Blobs.ContainsKey(id);

    /// <summary>Adds a commit with <paramref name="parents"/>; a parent not yet present becomes a root commit.</summary>
    public void AddCommit(string id, params string[] parents)
    {
        Parents[id] = new HashSet<string>(parents, StringComparer.OrdinalIgnoreCase);
        foreach (var parent in parents)
            Parents.TryAdd(parent, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// <c>merge-base --is-ancestor</c>: a commit is its own ancestor; otherwise walk the parents. Null when either commit
    /// is absent: git cannot answer then (exit 128), and an unknown is never a negative.
    /// </summary>
    public bool? IsAncestor(string ancestor, string descendant)
    {
        if (!HasCommit(ancestor) || !HasCommit(descendant)) return null;
        if (string.Equals(ancestor, descendant, StringComparison.OrdinalIgnoreCase)) return true;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        stack.Push(descendant);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!seen.Add(current)) continue;
            if (string.Equals(current, ancestor, StringComparison.OrdinalIgnoreCase)) return true;
            if (Parents.TryGetValue(current, out var parents))
                foreach (var parent in parents) stack.Push(parent);
        }
        return false;
    }

    // ---- Worktree rules ----

    /// <summary>The commit <paramref name="worktree"/>'s HEAD resolves to, or null while it is unborn.</summary>
    public string? HeadCommit(string worktree) =>
        HeadsByPath.TryGetValue(worktree, out var scoped) ? scoped
        : LocalRefs.TryGetValue(Head, out var shared) ? shared
        : null;

    /// <summary>
    /// The full ref <paramref name="worktree"/>'s HEAD names (an unborn branch included), or null when detached. With
    /// no symbolic head recorded, the first local branch stands in.
    /// </summary>
    public string? SymbolicRef(string worktree)
    {
        if (DetachedHeads.Contains(worktree)) return null;
        if (SymbolicHeads.TryGetValue(worktree, out var full) || SymbolicHeads.TryGetValue(Head, out full)) return full;
        return LocalRefs.Keys.FirstOrDefault(name => name.StartsWith("refs/heads/", StringComparison.Ordinal));
    }

    /// <summary>The short branch name git prints for <paramref name="worktree"/>, or <c>HEAD</c> when detached.</summary>
    public string BranchName(string worktree) =>
        SymbolicRef(worktree) is { } full ? (full.StartsWith("refs/heads/", StringComparison.Ordinal) ? full["refs/heads/".Length..] : full) : Head;

    public string CommonDirectoryOf(string worktree) =>
        CommonDirectoriesByPath.TryGetValue(worktree, out var scoped) ? scoped : CommonDirectory;

    /// <summary>Points <paramref name="worktree"/>'s HEAD at <paramref name="branch"/> (short or full name); a branch not yet in <see cref="LocalRefs"/> is unborn.</summary>
    public void Attach(string worktree, string branch)
    {
        var full = branch.StartsWith("refs/", StringComparison.Ordinal) ? branch : "refs/heads/" + branch;
        SymbolicHeads[worktree] = full;
        DetachedHeads.Remove(worktree);
        if (LocalRefs.TryGetValue(full, out var tip)) HeadsByPath[worktree] = tip;
        else HeadsByPath.Remove(worktree);
    }

    /// <summary><c>git checkout --detach</c>: HEAD stays at its commit, with no branch.</summary>
    public void Detach(string worktree)
    {
        if (HeadCommit(worktree) is { } commit) HeadsByPath[worktree] = commit;
        DetachedHeads.Add(worktree);
    }

    /// <summary>Every checkout path the world names: attached (an unborn branch included), detached or with a known HEAD.</summary>
    public IEnumerable<string> Worktrees =>
        SymbolicHeads.Keys.Concat(HeadsByPath.Keys).Concat(DetachedHeads)
            .Where(path => path != Head)
            .Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>Takes <paramref name="worktree"/>'s checkout out of the world; commits and refs stay.</summary>
    public void RemoveWorktree(string worktree)
    {
        SymbolicHeads.Remove(worktree);
        HeadsByPath.Remove(worktree);
        DetachedHeads.Remove(worktree);
        Indexes.Remove(worktree);
        CommonDirectoriesByPath.Remove(worktree);
    }

    /// <summary>
    /// <c>rev-parse --show-toplevel</c> run in <paramref name="directory"/>: the nearest checkout at or above it, spelled as
    /// the world spells it. Null outside every checkout, and inside a <c>.git</c> directory, where git has no work tree.
    /// Links are not followed (git resolves them first).
    /// </summary>
    public string? Toplevel(string directory)
    {
        for (var at = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)); at is not null; at = Path.GetDirectoryName(at))
        {
            if (Worktrees.FirstOrDefault(path => string.Equals(path, at, StringComparison.OrdinalIgnoreCase)) is { } checkout)
                return checkout;
            if (string.Equals(Path.GetFileName(at), ".git", StringComparison.OrdinalIgnoreCase))
                return null;
        }
        return null;
    }

    /// <summary>The tree of <paramref name="worktree"/>'s HEAD commit (empty while unborn or for a graph-only commit).</summary>
    public IReadOnlyDictionary<string, TreeEntry> HeadTree(string worktree) =>
        HeadCommit(worktree) is { } id && Trees.TryGetValue(id, out var tree) ? tree : EmptyTree;

    public GitIndex IndexOf(string worktree)
    {
        if (!Indexes.TryGetValue(worktree, out var index)) Indexes[worktree] = index = new GitIndex();
        return index;
    }

    /// <summary>
    /// <c>git commit</c> in <paramref name="worktree"/>: the index (stage 0) becomes the new commit's tree, the parent is
    /// HEAD's commit, and the attached branch (or a detached HEAD) moves to it. <paramref name="id"/> pins the id (a
    /// contract test passes the real repository's); otherwise a stable 40-hex id is made up.
    /// </summary>
    public string Commit(string worktree, string? id = null, DateTime? committedAt = null)
    {
        var tree = IndexOf(worktree).Entries.Where(pair => pair.Value.Stage == 0)
            .ToDictionary(pair => pair.Key, pair => new TreeEntry(pair.Value.Mode, pair.Value.Oid), StringComparer.Ordinal);
        var parent = HeadCommit(worktree);
        if (id is null)
        {
            var text = new StringBuilder("commit ").Append(++_generatedCommits).Append('\n').Append(parent ?? "").Append('\n');
            foreach (var pair in tree.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                text.Append(pair.Value.Mode).Append(' ').Append(pair.Value.Oid).Append('\t').Append(pair.Key).Append('\n');
            id = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(text.ToString())));
        }
        if (parent is null) AddCommit(id);
        else AddCommit(id, parent);
        Trees[id] = tree;
        if (committedAt is { } when) CommitTimes[id] = when;
        if (SymbolicRef(worktree) is { } branch) LocalRefs[branch] = id;
        HeadsByPath[worktree] = id;
        return id;
    }

    /// <summary>The contents of <paramref name="path"/> in commit <paramref name="id"/>, or null when either is absent.</summary>
    public byte[]? CommittedFile(string id, string path) =>
        Trees.TryGetValue(id, out var tree) && tree.TryGetValue(path, out var entry) && Blobs.TryGetValue(entry.Oid, out var bytes)
            ? bytes.ToArray()
            : null;

    // ---- Status ----

    /// <summary>
    /// The tracked changes <c>git status</c> lists for <paramref name="worktree"/> (no renames), each with porcelain v1's
    /// X (index against HEAD) and Y (work tree against index), in git's byte order. <paramref name="workFile"/> reads
    /// the work tree (null for a missing file); an assume-unchanged or skip-worktree entry is not compared with it.
    /// </summary>
    public List<Change> TrackedChanges(string worktree, Func<string, WorkFile?> workFile)
    {
        var headTree = HeadTree(worktree);
        var index = IndexOf(worktree).Entries;
        var changes = new List<Change>();
        foreach (var path in headTree.Keys.Union(index.Keys, StringComparer.Ordinal).OrderBy(p => p, PathOrder.Instance))
        {
            headTree.TryGetValue(path, out var head);
            index.TryGetValue(path, out var staged);
            var x = head is null ? (staged is null ? ' ' : 'A')
                : staged is null ? 'D'
                : head.Mode == staged.Mode && head.Oid == staged.Oid ? ' '
                : IsLink(head.Mode) != IsLink(staged.Mode) ? 'T' : 'M';
            var y = ' ';
            if (staged is not null && !staged.Hidden)
            {
                y = workFile(path) is not { } file ? 'D'
                    : file.Oid == staged.Oid && file.Mode == staged.Mode ? ' '
                    : IsLink(file.Mode) != IsLink(staged.Mode) ? 'T' : 'M';
            }
            if (x != ' ' || y != ' ')
                changes.Add(new Change(path, x, y, head, staged is null ? null : new TreeEntry(staged.Mode, staged.Oid)));
        }
        return changes;
    }

    public static bool IsLink(string mode) => mode == LinkMode;

    /// <summary>git's blob id for <paramref name="bytes"/>: SHA-1 over <c>blob &lt;length&gt;\0</c> and the bytes.</summary>
    public static string BlobId(byte[] bytes)
    {
        var header = Encoding.ASCII.GetBytes("blob " + bytes.Length + "\0");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha.AppendData(header);
        sha.AppendData(bytes);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    // ---- Shapes ----

    public sealed record TreeEntry(string Mode, string Oid);

    /// <summary>One index entry. A hidden entry (assume-unchanged or skip-worktree) is never compared with the work tree.</summary>
    public sealed record IndexEntry(string Mode, string Oid, int Stage = 0)
    {
        public bool AssumeUnchanged { get; init; }
        public bool SkipWorktree { get; init; }
        public bool Hidden => AssumeUnchanged || SkipWorktree;
    }

    /// <summary>A work-tree file as git would hash it.</summary>
    public readonly record struct WorkFile(string Mode, string Oid, byte[] Bytes);

    public sealed record Change(string Path, char X, char Y, TreeEntry? Head, TreeEntry? Index);

    /// <summary>One worktree's index: path -&gt; entry, ordinal paths.</summary>
    public sealed class GitIndex
    {
        public Dictionary<string, IndexEntry> Entries { get; } = new(StringComparer.Ordinal);

        public bool HasHiddenEntry => Entries.Values.Any(entry => entry.Hidden);

        /// <summary>Stages a blob at <paramref name="path"/>, keeping the entry's hidden flags (git does).</summary>
        public void Stage(string path, string mode, string oid)
        {
            Entries.TryGetValue(path, out var old);
            Entries[path] = new IndexEntry(mode, oid)
            {
                AssumeUnchanged = old?.AssumeUnchanged ?? false,
                SkipWorktree = old?.SkipWorktree ?? false,
            };
        }

        /// <summary><c>git ls-files -s</c>: one "mode oid stage\tpath" line per entry, in ordinal path order.</summary>
        public string Listing() =>
            string.Concat(Entries.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => pair.Value.Mode + " " + pair.Value.Oid + " " + pair.Value.Stage + "\t" + pair.Key + "\n"));
    }

    /// <summary>git's path order: the UTF-8 bytes, compared unsigned.</summary>
    public sealed class PathOrder : IComparer<string>
    {
        public static readonly PathOrder Instance = new();
        public int Compare(string? left, string? right) =>
            ((ReadOnlySpan<byte>)Encoding.UTF8.GetBytes(left ?? "")).SequenceCompareTo(Encoding.UTF8.GetBytes(right ?? ""));
    }

    /// <summary>
    /// One <c>.gitignore</c> line, relative to the directory holding the file: blank and <c>#</c> lines, a trailing
    /// <c>/</c>, a leading or inner <c>/</c> anchoring, <c>*</c>, <c>?</c>, <c>**</c>, <c>[...]</c>, a backslash escape.
    /// A <c>!</c> re-include throws.
    /// </summary>
    public sealed record IgnoreRule(string BaseDirectory, Regex Pattern, bool DirectoryOnly, bool Negated, bool Anchored)
    {
        /// <summary>The rules of one ignore file whose directory is <paramref name="baseDirectory"/> (<c>""</c> or <c>a/b/</c>).</summary>
        public static IEnumerable<IgnoreRule> Parse(string text, string baseDirectory)
        {
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.TrimEnd('\r').TrimEnd(' ');
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var negated = line.StartsWith('!');
                // libgit2 (the adapter's in-process reader) and git disagreed on a nested re-include in the contract
                // scenario, so the model does not guess: a test that needs one uses real git.
                if (negated) throw new NotSupportedException("InMemoryGitRepository does not model '!' re-includes: " + raw);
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

        /// <summary>
        /// Whether <paramref name="relative"/> is ignored: an ignored parent directory, or its own last matching rule.
        /// <paramref name="ignoreFile"/> gives the text of the ignore file in a directory (<c>""</c> or <c>a/b/</c>), or null.
        /// </summary>
        public static bool IsIgnored(string relative, bool isDirectory, Func<string, string?> ignoreFile)
        {
            var parts = relative.Split('/');
            var rules = new List<IgnoreRule>();
            var directory = "";
            for (var i = 0; i < parts.Length; i++)
            {
                if (ignoreFile(directory) is { } text) rules.AddRange(Parse(text, directory));
                var current = directory + parts[i];
                var last = i == parts.Length - 1;
                if (Matches(rules, current, isDirectory: !last || isDirectory)) return true;
                directory = current + "/";
            }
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
