using Antiphon.Checkpoints;
using Antiphon.GitInProcess;

namespace Antiphon.HostCleanup.Checkpoints;

public sealed class CheckpointCleanupContext
{
    public CheckpointCleanupContext(ICheckpointCleanupIo io, ICheckpointGitRunner git, TimeProvider? time = null,
        ICheckpointTrackedPaths? trackedPaths = null)
    {
        Io = io;
        Git = git;
        Time = time ?? TimeProvider.System;
        Registry = new CheckpointCreationRegistry(io.Platform == CheckpointPlatform.Windows);
        TrackedPaths = trackedPaths
            ?? (git is CheckpointNativeGitRunner { RunsRealGit: true } && io.ReadsRealFileSystem && InProcessGitReads.Enabled
                ? CheckpointTrackedIndex.Instance : null);
    }

    public ICheckpointCleanupIo Io { get; }
    public ICheckpointGitRunner Git { get; }
    public TimeProvider Time { get; }
    public CheckpointCreationRegistry Registry { get; }
    /// <summary>
    /// Who answers custody's tracked-path question. A supplied answerer (a test's InMemoryCheckpointGit) always
    /// answers, except for a caller that names its own git executable. Unsupplied: the real index cache
    /// (<see cref="CheckpointTrackedIndex"/>) when this context runs the real git on the real filesystem; null
    /// otherwise (a test's git runner or modelled filesystem, or ANTIPHON_GIT_INPROCESS=off), and then the hardened
    /// git child answers, as it does for a custom executable.
    /// </summary>
    public ICheckpointTrackedPaths? TrackedPaths { get; }
    public StringComparison PathComparison => Io.Platform == CheckpointPlatform.Windows
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public bool IsStrictlyInside(string root, string path)
    {
        try
        {
            var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full.StartsWith(fullRoot + Path.DirectorySeparatorChar, PathComparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public void Delay(TimeSpan delay) => Task.Delay(delay, Time).GetAwaiter().GetResult();
}
