namespace Antiphon.Checkpoints;

/// <summary>
/// The real <see cref="ICheckpointGit"/>: libgit2 in process first, a hardened git child for anything libgit2
/// declines or cannot load for. The routing and fallbacks are the code the tool ran before the seam
/// (<see cref="ConfinementGitReads"/>, <see cref="SourceGitReads"/>, <see cref="GitSnapshot"/>), moved unchanged:
/// the same commands, outputs and refusals. Stateless; one shared instance.
/// </summary>
public sealed class CheckpointGitAdapter : ICheckpointGit
{
    public static CheckpointGitAdapter Instance { get; } = new();

    private CheckpointGitAdapter() { }

    public IDisposable ReadBatch() => CheckpointProcessRunner.DriverSettingsScope();

    public GitAnswer<string> TopLevel(string directory) => ConfinementGitReads.TopLevel(directory);

    public GitAnswer<string> Head(string repository) => ConfinementGitReads.Head(repository);

    public GitAnswer<IReadOnlyDictionary<string, string>> IndexEntries(string repository) => ConfinementGitReads.IndexEntries(repository);

    public GitAnswer<IReadOnlyList<string>> OtherPaths(string repository, bool ignored) => ConfinementGitReads.OtherPaths(repository, ignored);

    public GitAnswer<IReadOnlyList<string>> DirtyTrackedPaths(string repository) => ConfinementGitReads.DirtyTrackedPaths(repository);

    public SourceRead ReadSource(string repository) => SourceGitReads.ReadWithLibGit2(repository);

    public (HeadReading First, HeadReading Second) ReadHeadTwice(string repository) => SourceGitReads.ReadHeadTwice(repository);

    public string DescribeHead(string worktree) => GitSnapshot.Head(worktree);

    public string DescribeBranch(string worktree) => GitSnapshot.Branch(worktree);

    public string DiagnosticSnapshot(string worktree, bool trackedOnly) => GitSnapshot.Capture(worktree, trackedOnly);

    public byte[] ReadCommittedFile(string repository, string commit, string path)
    {
        var revision = commit + ":" + path;
        var start = new ProcessStartInfo("git") { WorkingDirectory = repository };
        foreach (var argument in new[] { "show", revision })
            start.ArgumentList.Add(argument);
        var result = CheckpointProcessRunner.RunBytes(start, 30_000, git: true, Antiphon.GitInProcess.GitExecutable.Current);
        if (result.TimedOut || result.Exit != 0) throw new IOException("git show " + revision + " failed");
        return result.Stdout;
    }
}
