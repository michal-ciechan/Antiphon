namespace Antiphon.Checkpoints;

/// <summary>
/// Every git read the checkpoint tool makes, asked as an intent. The real adapter (CheckpointGitAdapter in
/// tools/Antiphon.Checkpoints.GitOperations) answers each in process with libgit2 where the layout allows it, else through a
/// hardened git child, and never says which; tests answer from an in-memory fake (InMemoryCheckpointGit) over a real
/// work tree on disk. Synchronous, as every call site is. Only tracked-file facts are read: untracked and ignored
/// files are never listed or read (operator, 2026-12-21).
/// <para>
/// Refusals keep the codes the tool reported before the seam: <see cref="SourceReadException"/> codes for the
/// source readings (root_invalid, head_invalid, git_exit, git_timeout, git_start, indexed_path_hidden,
/// index_flags_invalid, libgit2_failed, ...). Absent is an answer.
/// </para>
/// </summary>
public interface ICheckpointGit
{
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

/// <summary>A checkout the reader refuses, with the refusal code reported as the observation's error.</summary>
public sealed class SourceReadException(string code) : Exception(code)
{
    public string Code { get; } = code;
}
