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
        _suppliedTrackedPaths = trackedPaths;
        _realTrackedPaths = trackedPaths is null
            && git is CheckpointNativeGitRunner { RunsRealGit: true } && io.ReadsRealFileSystem && InProcessGitReads.Enabled;
    }

    private readonly ICheckpointTrackedPaths? _suppliedTrackedPaths;
    private readonly bool _realTrackedPaths;

    // Tests only (internal, InternalsVisibleTo): the answerer this async flow's real-index contexts use instead of the
    // real cache. Never set by production code; unset, every context answers as before.
    private static readonly AsyncLocal<ICheckpointTrackedPaths?> FlowTrackedPaths = new();

    /// <summary>
    /// Tests only: until disposed, every context in this async flow (and the tasks and threads it starts) that would
    /// answer from the real index cache (<see cref="CheckpointTrackedIndex"/>) asks <paramref name="answerer"/>
    /// instead: the process default (<see cref="CheckpointCleanupDefaults.Context"/>) behind the static facades, and
    /// any context a test or a tool run builds on the real git and filesystem. Only the tracked-path question moves:
    /// the filesystem, the git runner, the registry and every context that answers through git (a custom git runner,
    /// a modelled filesystem, ANTIPHON_GIT_INPROCESS=off, a caller's own git executable) are unchanged, and a context
    /// built with its own answerer keeps it. Set it from a synchronous method (an async method's change ends with it).
    /// </summary>
    internal static IDisposable AnswerTrackedPathsInThisFlow(ICheckpointTrackedPaths answerer)
    {
        ArgumentNullException.ThrowIfNull(answerer);
        var prior = FlowTrackedPaths.Value;
        FlowTrackedPaths.Value = answerer;
        return new FlowRestore(answerer, prior);
    }

    // Restores the prior answerer only where this scope's answerer is still the flow's: a dispose from another flow
    // (a test's After hook) or out of order (an inner scope still open) changes nothing.
    private sealed class FlowRestore(ICheckpointTrackedPaths answerer, ICheckpointTrackedPaths? prior) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (ReferenceEquals(FlowTrackedPaths.Value, answerer))
                FlowTrackedPaths.Value = prior;
        }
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
    /// git child answers, as it does for a custom executable. A test may move the real cache's questions to a fake for
    /// its own async flow (<see cref="AnswerTrackedPathsInThisFlow"/>).
    /// </summary>
    public ICheckpointTrackedPaths? TrackedPaths => _suppliedTrackedPaths
        ?? (_realTrackedPaths ? FlowTrackedPaths.Value ?? CheckpointTrackedIndex.Instance : null);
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
