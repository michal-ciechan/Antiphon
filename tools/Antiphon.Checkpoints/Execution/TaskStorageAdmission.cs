using System.Globalization;

namespace Antiphon.Checkpoints;

// Launch policy for new work only. The detached executor continues the already admitted run.
internal static class TaskStorageAdmission
{
    internal const string Worktree = "ANTIPHON_CHECKPOINT_WORKTREE";
    internal const string Hold = "ANTIPHON_CHECKPOINT_HOLD_GIB";

    internal static string? Refusal(CheckpointApp.Runtime runtime, string repo, IEnumerable<string> projects,
        string resultsRoot, string? rowName = null)
    {
        var assigned = runtime.EnvironmentLookup(Worktree);
        var hold = runtime.EnvironmentLookup(Hold);
        if (assigned is null && hold is null) return null;
        if (string.IsNullOrWhiteSpace(assigned) || !Path.IsPathFullyQualified(assigned)
            || !int.TryParse(hold, NumberStyles.None, CultureInfo.InvariantCulture, out var gib))
            return "checkpoint_binding_invalid";

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(assigned));
        if (root != Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo)))
            return $"checkpoint_wrong_worktree assigned={root} selected={repo}";

        var checkpoints = Path.Combine(root, ".antiphon", "checkpoints");
        if (!Under(checkpoints, resultsRoot) || rowName != null && Path.GetFileName(rowName) != rowName)
            return "checkpoint_results_refused";

        foreach (var project in projects)
        {
            var directory = ProjectWriteRoots.DirectoryOf(Path.GetFullPath(project, root));
            if (!Under(root, directory) || Under(Path.Combine(root, ".antiphon"), directory))
                return "checkpoint_project_refused";
            for (var path = directory; path != root; path = Path.GetDirectoryName(path)!)
                if (runtime.CleanupContext.Io.Stat(Path.Combine(path, ".git")).Kind != "absent")
                    return "checkpoint_project_refused";
        }

        if (gib > 0)
        {
            long available;
            try { available = runtime.AvailableBytes(root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return $"checkpoint_disk_unknown path={root}";
            }
            var required = (long)gib << 30;
            if (available < required)
                return $"checkpoint_disk_low path={root} available={available} required={required}";
        }
        return null;
    }

    private static bool Under(string root, string path) =>
        path == root || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
}
