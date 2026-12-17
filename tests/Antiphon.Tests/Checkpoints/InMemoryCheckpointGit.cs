using System.Text;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.Tests.TestHelpers;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// An in-memory <see cref="ICheckpointGit"/> for checkpoint logic tests (group-110 round 14, the git seam), now a thin
/// adapter over the shared <see cref="InMemoryGitRepository"/> model (round 15): the model holds HEAD (branch, detached
/// or unborn) and its committed tree, the index with its assume-unchanged and skip-worktree flags, the blobs and the
/// ignore rules; this class maps ICheckpointGit's questions onto it. The work tree is the real disk under
/// <see cref="Root"/>, so content stamps, the scripted build and disk shapes stay real; status is computed by hashing
/// the disk files against the index with git's blob id (<c>blob &lt;length&gt;\0</c> SHA-1), so index ids match a
/// real repository's. No <c>.git</c> directory is written (a test root holds none, so HostCleanup's write vetoes see
/// no repository). Mutators stand in for the fixture's <c>git add / restore / update-index / commit</c> children.
/// <para>
/// Modelled: <c>.gitignore</c> files at any depth (see <see cref="InMemoryGitRepository.IgnoreRule"/>; a <c>!</c>
/// re-include throws), regular files, the executable bit off Windows (core.filemode), symbolic links (mode 120000).
/// Not modelled, left to the contract tests (CheckpointGitFidelityTests) and the real-git classes: see the model's
/// list, plus linked worktrees for this adapter (one work tree, <see cref="Root"/>) and which reader (libgit2 or git)
/// answered.
/// </para>
/// <para>
/// Fault injection: <see cref="Fail"/> makes one operation refuse with a code (a <see cref="GitAnswer{T}"/> error, or
/// a <see cref="SourceReadException"/> for the source readings); <see cref="BeforeRead"/> runs before every answer, so
/// a test can change the checkout between two reads.
/// </para>
/// <para>
/// It is also checkpoint custody's tracked-path answerer (<see cref="ICheckpointTrackedPaths"/>, group-110 round 36):
/// give it to a <see cref="CheckpointCleanupContext"/> and SafeDelete, SafeWrite and the output ledger ask it instead of
/// the real index cache. It answers from the model's index for its own <see cref="Root"/> only (an entry equal to a path
/// or under it, every stage, ASCII case folded on Windows: CheckpointTrackedIndex's rules, held to it by
/// CheckpointGitFidelityTests). Safe default: a checkout it does not model (any other owner) is refused
/// (<c>tracked-index-refused: unmodelled-checkout</c>), never called untracked; an empty model index for its own root is
/// a known answer (nothing tracked). <see cref="TrackedAnswer"/> pins one answer for every question, and
/// <see cref="Fail"/>("Tracked", reason) refuses the next ones. Custody finds an owner by a <c>.git</c> entry on disk,
/// so a custody test makes an empty <c>.git</c> directory at the root to be asked at all.
/// </para>
/// </summary>
internal sealed class InMemoryCheckpointGit : ICheckpointGit, ICheckpointTrackedPaths
{
    public const string RegularMode = InMemoryGitRepository.RegularMode;
    public const string ExecutableMode = InMemoryGitRepository.ExecutableMode;
    public const string LinkMode = InMemoryGitRepository.LinkMode;

    private readonly object _gate = new();
    private readonly Dictionary<string, string> _failures = new(StringComparer.Ordinal);

    /// <param name="root">The work tree.</param>
    /// <param name="branch">The branch HEAD names (unborn until the first <see cref="Commit"/>).</param>
    /// <param name="repository">A model to share with another adapter; a new one by default.</param>
    public InMemoryCheckpointGit(string root, string branch = "main", InMemoryGitRepository? repository = null)
    {
        Root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        Repository = repository ?? new InMemoryGitRepository();
        Repository.Attach(Root, branch);
    }

    /// <summary>The shared repository model this adapter answers from (its worktree is <see cref="Root"/>).</summary>
    public InMemoryGitRepository Repository { get; }

    /// <summary>The work tree, as a full path with this platform's separators.</summary>
    public string Root { get; }

    /// <summary>The toplevel as git prints it (forward slashes).</summary>
    public string TopLevelText => Root.Replace('\\', '/');

    /// <summary>The HEAD commit id, or null while HEAD is unborn.</summary>
    public string? HeadCommit { get { lock (_gate) return Repository.HeadCommit(Root); } }

    /// <summary>Runs before every answer with the operation name (a test's "change between reads").</summary>
    public Action<string>? BeforeRead { get; set; }

    /// <summary>Every answered operation, in order (tests assert what the code under test asked).</summary>
    public List<string> Reads { get; } = [];

    private InMemoryGitRepository.GitIndex Index => Repository.IndexOf(Root);

    private string? HeadId => Repository.HeadCommit(Root);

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
            var index = Index.Entries;
            var relative = Normalize(path);
            var full = Full(relative);
            if (relative.Length > 0 && Disk(relative) is { } file)
            {
                if (!index.ContainsKey(relative) && !force && IsIgnored(relative, isDirectory: false))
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
                foreach (var tracked in index.Keys.Where(p => p.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                {
                    if (Disk(tracked) is { } current) Stage(tracked, current);
                    else index.Remove(tracked);
                }
                return;
            }
            if (!index.Remove(relative))
                throw new InvalidOperationException("pathspec '" + relative + "' did not match any files");
        }
    }

    /// <summary><c>git restore --staged -- &lt;path&gt;</c>: the index entry (or every entry under a directory) back to HEAD's.</summary>
    public void Unstage(string path)
    {
        lock (_gate)
        {
            var index = Index.Entries;
            var headTree = Repository.HeadTree(Root);
            var relative = Normalize(path);
            var prefix = relative + "/";
            var paths = index.Keys.Concat(headTree.Keys)
                .Where(p => p == relative || p.StartsWith(prefix, StringComparison.Ordinal)).Distinct().ToList();
            foreach (var candidate in paths)
            {
                if (headTree.TryGetValue(candidate, out var head)) index[candidate] = new InMemoryGitRepository.IndexEntry(head.Mode, head.Oid);
                else index.Remove(candidate);
            }
        }
    }

    /// <summary><c>git rm --cached -- &lt;path&gt;</c>: the entry leaves the index; the file stays on disk.</summary>
    public void RemoveCached(string path)
    {
        lock (_gate)
            if (!Index.Entries.Remove(Normalize(path))) throw new InvalidOperationException("pathspec did not match");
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
        lock (_gate) return Repository.Commit(Root, id);
    }

    /// <summary><c>git checkout --detach</c>: HEAD stays at its commit, with no branch.</summary>
    public void Detach()
    {
        lock (_gate) Repository.Detach(Root);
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
        lock (_gate) return Index.Listing();
    }

    /// <summary>git's blob id for <paramref name="bytes"/>: SHA-1 over <c>blob &lt;length&gt;\0</c> and the bytes.</summary>
    public static string BlobOid(byte[] bytes) => InMemoryGitRepository.BlobId(bytes);

    // ---- ICheckpointTrackedPaths ----

    /// <summary>When set, every tracked-path question gets this answer (the model is not consulted).</summary>
    public CheckpointTrackedAnswer? TrackedAnswer { get; set; }

    /// <summary>Every tracked-path question, in order: the owner, the full paths asked (equal or under) and the exact
    /// paths asked (equal only).</summary>
    public List<(string Owner, string[] Paths, string[] Exact)> TrackedQuestions { get; } = [];

    public CheckpointTrackedAnswer Tracked(string owner, IReadOnlyCollection<string> fullPaths, IReadOnlyCollection<string>? exactPaths = null)
    {
        lock (_gate)
        {
            TrackedQuestions.Add((owner, fullPaths.ToArray(), exactPaths?.ToArray() ?? []));
            if (Begin(nameof(Tracked)) is { } failed) return CheckpointTrackedAnswer.Refused(failed);
            if (TrackedAnswer is { } pinned) return pinned;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var spelled = Path.TrimEndingDirectorySeparator(Path.GetFullPath(owner));
            if (!string.Equals(spelled, Root, comparison))
                return CheckpointTrackedAnswer.Refused("tracked-index-refused: unmodelled-checkout");
            var asked = fullPaths.Select(full => (full, exact: false)).Concat((exactPaths ?? []).Select(full => (full, exact: true)));
            foreach (var (full, exact) in asked)
            {
                string relative;
                if (string.Equals(full, spelled, StringComparison.Ordinal)) relative = "";
                else if (full.StartsWith(spelled + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    relative = full[(spelled.Length + 1)..].Replace('\\', '/').TrimEnd('/');
                else return CheckpointTrackedAnswer.Refused("tracked-index-refused: outside-checkout");
                if (exact && relative.Length == 0) continue;
                foreach (var entry in Index.Entries.Keys)
                    if (exact ? SameName(entry, relative)
                        : relative.Length == 0 || SameName(entry, relative)
                          || entry.Length > relative.Length && entry[relative.Length] == '/' && SameName(entry[..relative.Length], relative))
                        return CheckpointTrackedAnswer.Yes;
            }
            return CheckpointTrackedAnswer.No;
        }
    }

    // ASCII case folded on Windows only (the real cache's rule); ordinal elsewhere.
    private static bool SameName(string a, string b)
    {
        if (a.Length != b.Length) return false;
        if (!OperatingSystem.IsWindows()) return string.Equals(a, b, StringComparison.Ordinal);
        for (var i = 0; i < a.Length; i++)
        {
            char x = a[i], y = b[i];
            if (x == y) continue;
            if ((uint)((x | 0x20) - 'a') <= 'z' - 'a' && (x | 0x20) == (y | 0x20)) continue;
            return false;
        }
        return true;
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
            return Inside(repository) && HeadId is { } head ? GitAnswer<string>.Of(head) : GitAnswer<string>.Refused("git-failed");
        }
    }

    public GitAnswer<IReadOnlyDictionary<string, string>> IndexEntries(string repository)
    {
        lock (_gate)
        {
            if (Begin(nameof(IndexEntries)) is { } failed) return GitAnswer<IReadOnlyDictionary<string, string>>.Refused(failed);
            if (!Inside(repository)) return GitAnswer<IReadOnlyDictionary<string, string>>.Refused("git-failed");
            return GitAnswer<IReadOnlyDictionary<string, string>>.Of(Index.Entries.ToDictionary(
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
            if (HeadId is not { } head) throw new SourceReadException("head_invalid");
            if (Index.HasHiddenEntry) throw new SourceReadException("indexed_path_hidden");
            var entries = new List<SourceReadEntry>();
            foreach (var change in Changes())
                entries.Add(new SourceReadEntry(change.Path, change.Head?.Mode, change.Head?.Oid, change.Index?.Mode, change.Index?.Oid));
            foreach (var untracked in Walk().Untracked)
                entries.Add(new SourceReadEntry(untracked, null, null, null, null));
            return new SourceRead(Root, head, entries);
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
            return Inside(worktree) && HeadId is { } head ? head : "git-failed 128";
        }
    }

    public string DescribeBranch(string worktree)
    {
        lock (_gate)
        {
            if (Begin(nameof(DescribeBranch)) is { } failed) return failed;
            if (!Inside(worktree) || HeadId is null) return "git-failed 128";
            return Repository.BranchName(Root);
        }
    }

    public string DiagnosticSnapshot(string worktree, bool trackedOnly)
    {
        lock (_gate)
        {
            if (Begin(nameof(DiagnosticSnapshot)) is { } failed) return failed;
            // The real snapshot's lines (AppendLine); only HEAD= and branch= are modelled exactly.
            var text = new StringBuilder();
            var head = Inside(worktree) ? HeadId : null;
            text.AppendLine("HEAD=" + (head ?? "git-failed 128"));
            text.AppendLine("branch=" + (head is not null ? Repository.BranchName(Root) : "git-failed 128"));
            text.AppendLine("status:");
            if (Inside(worktree))
            {
                foreach (var change in Changes()) text.AppendLine(change.X + "" + change.Y + " " + change.Path);
                if (!trackedOnly)
                    foreach (var untracked in Walk().Untracked) text.AppendLine("?? " + untracked);
            }
            text.AppendLine("log:");
            text.AppendLine(head is not null ? head[..7] + " fixture" : "git-failed 128");
            return text.ToString();
        }
    }

    public byte[] ReadCommittedFile(string repository, string commit, string path)
    {
        lock (_gate)
        {
            var revision = commit + ":" + path;
            if (Begin(nameof(ReadCommittedFile)) is not null || !Inside(repository)) throw new IOException("git show " + revision + " failed");
            var id = commit == "HEAD" ? HeadId : commit;
            return (id is null ? null : Repository.CommittedFile(id, path)) ?? throw new IOException("git show " + revision + " failed");
        }
    }

    // ---- Internals ----

    private HeadReading ReadHeadOnce(string repository)
    {
        lock (_gate)
        {
            if (Begin(nameof(ReadHeadTwice)) is { } failed) throw new SourceReadException(failed);
            if (!Inside(repository)) throw new SourceReadException("git_exit");
            if (HeadId is not { } head) throw new SourceReadException("git_exit");
            if (Index.HasHiddenEntry) return HeadReading.Hidden(Root, head, "indexed_path_hidden");
            var status = new List<byte>();
            foreach (var change in Changes())
                status.AddRange(Encoding.UTF8.GetBytes(change.X + "" + change.Y + " " + change.Path + "\0"));
            // diff --quiet is not asked, as the in-process reader does not: an empty tracked status is its exit 0.
            return new HeadReading(Root, head, null, 0, status.ToArray());
        }
    }

    private string? Begin(string operation)
    {
        Reads.Add(operation);
        BeforeRead?.Invoke(operation);
        return _failures.TryGetValue(operation, out var code) ? code : null;
    }

    private void Flag(string path, Func<InMemoryGitRepository.IndexEntry, InMemoryGitRepository.IndexEntry> change)
    {
        lock (_gate)
        {
            var index = Index.Entries;
            var relative = Normalize(path);
            if (!index.TryGetValue(relative, out var entry)) throw new InvalidOperationException("not in the index: " + relative);
            index[relative] = change(entry);
        }
    }

    private void Stage(string relative, InMemoryGitRepository.WorkFile file)
    {
        Repository.Blobs[file.Oid] = file.Bytes;
        Index.Stage(relative, file.Mode, file.Oid);
    }

    /// <summary>The model's tracked changes for <see cref="Root"/>, reading the work tree from disk.</summary>
    private List<InMemoryGitRepository.Change> Changes() => Repository.TrackedChanges(Root, Disk);

    /// <summary>The untracked files (not in the index) under the root, split into listed and ignored, in git's byte order.</summary>
    private (List<string> Untracked, List<string> Ignored) Walk()
    {
        var untracked = new List<string>();
        var ignored = new List<string>();
        WalkDirectory("", [], false, Index.Entries, untracked, ignored);
        untracked.Sort(InMemoryGitRepository.PathOrder.Instance);
        ignored.Sort(InMemoryGitRepository.PathOrder.Instance);
        return (untracked, ignored);
    }

    private void WalkDirectory(string relativeDirectory, List<InMemoryGitRepository.IgnoreRule> inherited, bool directoryIgnored,
        Dictionary<string, InMemoryGitRepository.IndexEntry> index, List<string> untracked, List<string> ignored)
    {
        var full = Full(relativeDirectory);
        var rules = inherited;
        var ignoreFile = Path.Combine(full, ".gitignore");
        if (!directoryIgnored && File.Exists(ignoreFile) && new FileInfo(ignoreFile).LinkTarget is null)
            rules = [.. inherited, .. InMemoryGitRepository.IgnoreRule.Parse(File.ReadAllText(ignoreFile), relativeDirectory)];
        foreach (var entry in new DirectoryInfo(full).EnumerateFileSystemInfos())
        {
            if (entry.Name == ".git") continue;
            var relative = relativeDirectory + entry.Name;
            var link = entry.LinkTarget is not null || entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
            if (!link && entry is DirectoryInfo)
            {
                WalkDirectory(relative + "/", rules,
                    directoryIgnored || InMemoryGitRepository.IgnoreRule.Matches(rules, relative, isDirectory: true),
                    index, untracked, ignored);
                continue;
            }
            if (index.ContainsKey(relative)) continue;
            (directoryIgnored || InMemoryGitRepository.IgnoreRule.Matches(rules, relative, isDirectory: false) ? ignored : untracked)
                .Add(relative);
        }
    }

    /// <summary>Whether <paramref name="relative"/> is ignored by the <c>.gitignore</c> files on disk.</summary>
    private bool IsIgnored(string relative, bool isDirectory) =>
        InMemoryGitRepository.IgnoreRule.IsIgnored(relative, isDirectory, directory =>
        {
            var ignoreFile = Path.Combine(Full(directory), ".gitignore");
            return File.Exists(ignoreFile) ? File.ReadAllText(ignoreFile) : null;
        });

    private InMemoryGitRepository.WorkFile? Disk(string relative)
    {
        var full = Full(relative);
        var info = new FileInfo(full);
        if (info.LinkTarget is { } target)
        {
            var bytes = Encoding.UTF8.GetBytes(target);
            return new InMemoryGitRepository.WorkFile(LinkMode, BlobOid(bytes), bytes);
        }
        if (Directory.Exists(full) || !info.Exists) return null;
        var content = File.ReadAllBytes(full);
        var mode = !OperatingSystem.IsWindows() && (info.UnixFileMode & UnixFileMode.UserExecute) != 0 ? ExecutableMode : RegularMode;
        return new InMemoryGitRepository.WorkFile(mode, BlobOid(content), content);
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

    private sealed class NoBatch : IDisposable
    {
        public static readonly NoBatch Instance = new();
        public void Dispose() { }
    }
}
