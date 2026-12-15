namespace Antiphon.Checkpoints;

/// <summary>
/// Every git read the checkpoint tool makes, asked as an intent. The real adapter (CheckpointGitAdapter in
/// tools/Antiphon.Checkpoints.GitOperations) answers each in process with libgit2 where the layout allows it, else through a
/// hardened git child, and never says which; tests answer from an in-memory fake (InMemoryCheckpointGit) over a real
/// work tree on disk. Synchronous, as every call site is. The tool, not git, owns the work-tree bytes: content
/// stamps and work-tree tokens stay in BuildConfinement and SourceSnapshot.
/// <para>
/// Refusals keep the codes the tool reported before the seam: <see cref="GitAnswer{T}.Error"/> for the confinement
/// reads (git-toplevel, git-head, git-ls-files, index-record, git-status, status-record, status-rename,
/// git-unavailable, git-timeout, git-failed, git-encoding, ...), <see cref="SourceReadException"/> codes for the
/// source readings (root_invalid, head_invalid, git_exit, git_timeout, git_start, status_invalid, unmerged_index,
/// submodule_unsupported, indexed_path_hidden, index_flags_invalid, libgit2_failed, ...). Absent is an answer.
/// </para>
/// </summary>
public interface ICheckpointGit
{
    /// <summary>
    /// Groups the reads made until it is disposed. The real adapter asks git for its filter and textconv drivers once
    /// for the whole group instead of before every child (CheckpointProcessRunner.DriverSettingsScope). A group opened
    /// inside another joins it.
    /// </summary>
    IDisposable ReadBatch();

    /// <summary><c>git rev-parse --show-toplevel</c> run in <paramref name="directory"/>, as git prints it.</summary>
    GitAnswer<string> TopLevel(string directory);

    /// <summary><c>git rev-parse HEAD</c>: the commit id.</summary>
    GitAnswer<string> Head(string repository);

    /// <summary>The index (<c>git ls-files -z -s</c>): path to "mode oid stage".</summary>
    GitAnswer<IReadOnlyDictionary<string, string>> IndexEntries(string repository);

    /// <summary>
    /// Untracked paths (<c>git ls-files -z --others --exclude-standard</c>), or with <paramref name="ignored"/> the
    /// ignored untracked paths (<c>--ignored</c>): '/'-separated, repository-relative.
    /// </summary>
    GitAnswer<IReadOnlyList<string>> OtherPaths(string repository, bool ignored);

    /// <summary>The tracked paths <c>git status</c> lists (index or work tree differs), ordinal order.</summary>
    GitAnswer<IReadOnlyList<string>> DirtyTrackedPaths(string repository);

    /// <summary>The strict source reading (fingerprint v2's facts). Throws <see cref="SourceReadException"/>.</summary>
    SourceRead ReadSource(string repository);

    /// <summary>
    /// Two head-mode readings, both from the same reader (a reading that would cross readers is read twice again
    /// from one). Throws <see cref="SourceReadException"/>.
    /// </summary>
    (HeadReading First, HeadReading Second) ReadHeadTwice(string repository);

    /// <summary>The HEAD line of git.txt: the commit id, or git's failure text ("git-failed 128").</summary>
    string DescribeHead(string worktree);

    /// <summary><c>git rev-parse --abbrev-ref HEAD</c>: the branch, HEAD when detached, or git's failure text.</summary>
    string DescribeBranch(string worktree);

    /// <summary>The human-readable git.txt beside a run's evidence. Diagnostic text only.</summary>
    string DiagnosticSnapshot(string worktree, bool trackedOnly);

    /// <summary>A committed file's bytes (<c>git show &lt;commit&gt;:&lt;path&gt;</c>). Throws IOException when git cannot.</summary>
    byte[] ReadCommittedFile(string repository, string commit, string path);
}

/// <summary>One git answer: <see cref="Value"/>, or <see cref="Error"/> with the refusal code the tool reports.</summary>
public readonly record struct GitAnswer<T>(T? Value, string? Error) where T : class
{
    public static GitAnswer<T> Of(T value) => new(value, null);

    public static GitAnswer<T> Refused(string error) => new(null, error);
}

/// <summary>
/// A head-mode reading: the toplevel (full path), the HEAD commit, the hidden-index-flag refusal when an entry is
/// assume-unchanged or skip-worktree (then no status was read), <c>git diff --quiet HEAD --</c>'s exit (0 when the
/// reader did not ask: an empty tracked status already means 0) and the tracked status bytes
/// (<c>status --porcelain=v1 -z --untracked-files=no</c>).
/// </summary>
public sealed record HeadReading(string Root, string Commit, string? IndexError, int DiffExit, byte[] TrackedStatus)
{
    public static HeadReading Hidden(string root, string commit, string indexError) => new(root, commit, indexError, 0, []);
}

/// <summary>
/// One record git status --porcelain=v2 prints (a tracked change, or an untracked file), with its HEAD and index
/// entries. A path can appear twice: `git rm --cached` leaves a staged deletion and an untracked file.
/// </summary>
public sealed record SourceReadEntry(string Path, string? HeadMode, string? HeadOid, string? IndexMode, string? IndexOid);

/// <summary>A reading of a checkout: its root, HEAD commit and the listed paths.</summary>
public sealed record SourceRead(string Root, string Commit, IReadOnlyList<SourceReadEntry> Entries);

/// <summary>A checkout the reader refuses, with the refusal code reported as the observation's error.</summary>
public sealed class SourceReadException(string code) : Exception(code)
{
    public string Code { get; } = code;
}
