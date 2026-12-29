using System.Globalization;
using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.Checkpoints;

// Launch policy for new work only. The detached executor continues the already admitted run.
internal static class TaskStorageAdmission
{
    internal const string Worktree = Antiphon.Build.BuildChildEnvironment.CheckpointWorktree;
    internal const string Hold = Antiphon.Build.BuildChildEnvironment.CheckpointHold;

    internal static string? Refusal(CheckpointApp.Runtime runtime, string repo, IEnumerable<string> projects,
        string resultsRoot, string? taskId, string? rowName = null, string? baseline = null)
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
        if (!string.IsNullOrWhiteSpace(baseline))
            return "checkpoint_baseline_refused: use a separate verification task at the baseline commit";

        var checkpoints = Path.Combine(root, ".antiphon", "checkpoints");
        if (!Under(checkpoints, resultsRoot) || rowName != null && !OutputCleanup.IsPathSegment(rowName))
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
        if (!(Guid.TryParseExact(taskId, "D", out var task) || Guid.TryParseExact(taskId, "N", out task))
            || task == Guid.Empty || Directory.GetParent(root) is not { Name: "worktrees", Parent: { } work })
            return "checkpoint_binding_invalid";

        try
        {
            return EvidenceRefusal(runtime, task, work.FullName, root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            return $"task_evidence_unknown task={task:D}";
        }
    }

    private const long Budget = 1L << 30;

    private static string? EvidenceRefusal(CheckpointApp.Runtime runtime, Guid task, string work, string root)
    {
        var io = runtime.CleanupContext.Io;
        var token = runtime.CancellationToken;
        var requested = EvidenceContentPolicy.PackLimit(runtime.EnvironmentLookup);
        var remaining = runtime.EvidenceEntries;
        var totals = new Dictionary<string, long>();
        var total = 0L;
        var id = task.ToString("N");
        string[] ids = [id, task.ToString("D"), id[..8]];

        bool Present(string directory) => io.Stat(directory).Kind switch
        {
            "directory" => true,
            "absent" => false,
            _ => throw new IOException(),
        };

        // Probe only the task's exact leaves. Never enumerate the enclosing workspace or other tasks.
        IEnumerable<(string Category, string Path, bool File)> Locations()
        {
            var local = Path.Combine(root, ".antiphon");
            if (Present(local))
            {
                yield return ("checkpoints", Path.Combine(local, "checkpoints"), false);
                yield return ("reports", Path.Combine(local, "reports"), false);
                foreach (var key in ids)
                    yield return ("reports", Path.Combine(local, $"task-{key}.md"), true);
            }

            foreach (var category in new[] { "evidence", "review-evidence", "code-evidence",
                "merge-evidence", "test-evidence", "debug-evidence" })
            {
                var parent = Path.Combine(work, category);
                if (!Present(parent)) continue;
                foreach (var key in ids)
                {
                    yield return (category, Path.Combine(parent, key), false);
                    yield return (category, Path.Combine(parent, "task-" + key), false);
                }
            }
            var retained = Path.Combine(work, "retained");
            if (Present(retained)) yield return ("retained", Path.Combine(retained, id), false);
        }

        IEnumerable<long> Sizes(string path, bool file)
        {
            var stat = io.Stat(path);
            if (stat.Kind == "absent") yield break;
            if (file)
            {
                if (stat.Kind != "file") throw new IOException();
                yield return stat.Size;
                yield break;
            }
            if (stat.Kind != "directory") throw new IOException();
            var pending = new Stack<string>();
            pending.Push(path);
            while (pending.TryPop(out var directory))
            {
                token.ThrowIfCancellationRequested();
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var child in io.EnumerateAnchored(directory))
                {
                    token.ThrowIfCancellationRequested();
                    if (--remaining < 0 || !names.Add(child.Name)
                        || !AnchoredDelete.IncludeListedName(io.Platform == CheckpointPlatform.Windows, child.Name))
                        throw new IOException();
                    if (child.Kind == "directory")
                        pending.Push(Path.Combine(directory, child.Name));
                    else if (child.Kind == "file")
                        yield return child.Size;
                    else throw new IOException();
                }
            }
        }

        string Exceeded() => $"task_evidence_budget_exceeded task={task:D} requested={requested} allowed={Budget} "
            + $"observed={total} lowerBounds=true " + string.Join(" ", totals.Select(pair => $"{pair.Key}={pair.Value}"));

        if (requested > Budget) return Exceeded();
        foreach (var (category, path, file) in Locations())
        {
            token.ThrowIfCancellationRequested();
            foreach (var bytes in Sizes(path, file))
            {
                if (bytes < 0) throw new IOException();
                // A single oversized file is already conclusive even if its sum cannot fit a long.
                var charged = Math.Min(bytes, Budget + 1);
                total = checked(total + charged);
                totals[category] = checked(totals.GetValueOrDefault(category) + charged);
                if (total > Budget - requested) return Exceeded();
            }
        }
        token.ThrowIfCancellationRequested();
        return null;
    }

    private static bool Under(string root, string path) =>
        path == root || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
}
