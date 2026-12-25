using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.Checkpoints;

public sealed class CleanResult
{
    public List<string> Deleted { get; init; } = [];
    public List<string> Refusals { get; init; } = [];
}

public sealed class CheckpointOutputCleanup(CheckpointCleanupContext context)
{
    private IEnumerable<string> Directories(string path) => context.Io.Enumerate(path).Where(context.Io.DirectoryExists);

    // Run folders under the results root are never one of these names.
    private readonly string[] PruneNames = ["bin", "obj", "workspace", ".git", "node_modules", ".antiphon"];

    public bool IsPathSegment(string value) => CheckpointOutputNames.IsPathSegment(value);
    public bool IsIsolatedOutputId(string value) => CheckpointOutputNames.IsIsolatedOutputId(value);

    public bool IsStrictlyInside(string root, string candidate)
    {
        try
        {
            var comparison = context.PathComparison;
            var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var full = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full.StartsWith(fullRoot + Path.DirectorySeparatorChar, comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public CleanResult RemoveOlderRuns(string resultsRoot, TimeSpan olderThan, bool dryRun)
    {
        var deleted = new List<string>();
        var refusals = new List<string>();
        if (!context.Io.DirectoryExists(resultsRoot))
            return new CleanResult { Deleted = deleted, Refusals = refusals };
        var cutoff = context.Time.GetUtcNow().UtcDateTime - olderThan;
        foreach (var dir in Directories(resultsRoot))
        {
            var name = Path.GetFileName(dir);
            if (PruneNames.Contains(name) || name.StartsWith("bin", StringComparison.Ordinal))
                continue;
            if (context.Io.LastWriteTimeUtc(dir) >= cutoff)
                continue;
            var ownership = RunOwnershipStore.Read(dir, context);
            if (ownership is null || !ContainedCleanup.SafeTree(dir, 10000, context))
                continue;
            var observed = ownership.Phase == "preparing"
                ? new ProcessIdentityProbe(context).Observe(ownership.Starter)
                : new ToolCopyCleanup(context: context).ObserveExecutor(dir);
            if (observed.Verdict != ProcessVerdict.Dead)
                continue;
            var removed = new CheckpointDelete(context).Apply(dir, new DeleteOwnership
            {
                IsolatedRoot = resultsRoot,
                CreatedPaths = [dir],
                RequireBinName = false,
                AllowOutsideRepository = true,
                DryRun = dryRun,
            });
            if (removed.Disposition == DeleteDisposition.DryRun
                || removed.Disposition == DeleteDisposition.Deleted && !context.Io.DirectoryExists(dir) && !context.Io.FileExists(dir))
                deleted.Add(dir);
            else if (removed.Disposition == DeleteDisposition.Refused || context.Io.DirectoryExists(dir) || context.Io.FileExists(dir))
                refusals.Add(string.IsNullOrWhiteSpace(removed.Reason) ? "still-present" : removed.Reason);
        }

        return new CleanResult { Deleted = deleted, Refusals = refusals };
    }

    public string DeletedLine(bool dryRun, string path) =>
        (dryRun ? "would delete " : "deleted ") + path;
}

public static class OutputCleanup
{
    public static bool IsPathSegment(string value) =>
        CheckpointOutputNames.IsPathSegment(value);
    public static bool IsIsolatedOutputId(string value) =>
        CheckpointOutputNames.IsIsolatedOutputId(value);
    public static bool IsStrictlyInside(string root, string candidate) =>
        new CheckpointOutputCleanup(CheckpointCleanupDefaults.Context).IsStrictlyInside(root, candidate);
    public static CleanResult RemoveOlderRuns(string resultsRoot, TimeSpan olderThan, bool dryRun) =>
        new CheckpointOutputCleanup(CheckpointCleanupDefaults.Context).RemoveOlderRuns(resultsRoot, olderThan, dryRun);
    public static string DeletedLine(bool dryRun, string path) =>
        new CheckpointOutputCleanup(CheckpointCleanupDefaults.Context).DeletedLine(dryRun, path);
}
