using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.Checkpoints;

internal sealed class CleanRowCheckout
{
    private readonly string _repository;
    private readonly string? _git;
    private readonly string _parent;
    private readonly FilesystemIdentity _parentIdentity;
    private FilesystemIdentity _checkoutIdentity;

    public CleanRowCheckout(string repository, string? git)
    {
        _repository = repository;
        _git = git;
        _parent = Directory.CreateTempSubdirectory("antiphon-clean-source-").FullName;
        Path = System.IO.Path.Combine(_parent, "source");
        _parentIdentity = Identity(_parent);
    }

    public string Path { get; }

    public string? Add(string sha, CancellationToken cancellationToken)
    {
        if (!ParentMatches())
            return "temporary parent custody could not be verified: " + _parent;
        var added = Run(GitWorktree.Add(_repository, Path, sha), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (added is not null)
            return added;
        _checkoutIdentity = Identity(Path);
        return _checkoutIdentity.IsBound && ContainedCleanup.SafeAncestors(Path)
            ? null : "detached checkout custody could not be verified: " + Path;
    }

    // Git owns the exact worktree registration. Keep residue if ownership or removal is uncertain.
    public string? Remove()
    {
        string Refused(string detail) => "refused: clean_source_cleanup_failed; " + Path + ": " + detail;

        if (!ParentMatches())
            return Refused("temporary parent custody changed");
        if (Directory.Exists(Path) || File.Exists(Path) || new DirectoryInfo(Path).LinkTarget is not null)
        {
            if (!ContainedCleanup.SafeAncestors(Path) ||
                _checkoutIdentity.IsBound && !_checkoutIdentity.SameAs(Identity(Path)))
                return Refused("detached checkout custody changed");
        }

        try
        {
            var removed = Run(GitWorktree.Remove(_repository, Path), CancellationToken.None);
            if (removed is not null && (_checkoutIdentity.IsBound || Directory.Exists(Path)))
                return Refused(removed);
            Directory.Delete(_parent, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Refused(ex.Message); }
        return null;
    }

    private bool ParentMatches() =>
        ContainedCleanup.SafeAncestors(_parent) && _parentIdentity.SameAs(Identity(_parent));

    private static FilesystemIdentity Identity(string path) =>
        FilesystemIdentityReader.Read(CheckpointCleanupDefaults.Context.Io, path);

    private string? Run(DriverRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var start = new ProcessStartInfo(_git ?? request.FileName) { WorkingDirectory = request.WorkingDirectory };
            start.Environment.Remove("GIT_COMMON_DIR");
            start.Environment.Remove("GIT_OBJECT_DIRECTORY");
            start.Environment.Remove("GIT_ALTERNATE_OBJECT_DIRECTORIES");
            foreach (var argument in request.Arguments)
                start.ArgumentList.Add(argument);
            var result = CheckpointProcessRunner.Run(start, 120_000, git: true, cancellationToken);
            if (result.TimedOut) return "git worktree command timed out";
            if (result.Exit == 0) return null;
            return string.IsNullOrWhiteSpace(result.Stderr) ? "git worktree exit " + result.Exit : result.Stderr.Trim();
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        { return ex.Message; }
    }
}
