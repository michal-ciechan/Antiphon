using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Infrastructure.Git;

/// <summary>
/// CARD-2696: deletes the old, git-ignored build output of one finished worktree whose owner the caller has already
/// ruled out. A candidate is a wholly ignored <c>bin</c>, <c>obj</c>, <c>bin-*</c> or <c>node_modules</c> folder; git
/// never collapses a folder that holds a tracked file, so such a folder is never listed. Each folder is walked once,
/// renamed aside (Windows refuses that while a process holds anything below it) and deleted without following a link.
/// </summary>
public sealed class WorktreeBuildOutputPrune(WorktreeIgnoredContentClassifier classifier, ILandingGit git, TimeProvider clock)
{
    public const string Pruned = "pruned";
    public const string WouldPrune = "would_prune";
    private const string AsidePrefix = "bin-antiphon-prune-";

    /// <summary>One folder's answer: <see cref="Pruned"/>, <see cref="WouldPrune"/> or the reason it was kept.</summary>
    /// <param name="Detail">The walk's refusal with its path, such as a mount below the folder.</param>
    public sealed record Folder(string Path, string Reason, long Bytes = 0, string? Detail = null)
    {
        public bool Taken => Reason is Pruned or WouldPrune;

        /// <summary>A kept folder whose reason cannot pass with time.</summary>
        public bool Permanent => Reason is "folder_link" or "folder_protected" or "nested_repository";
    }

    public sealed record Result(IReadOnlyList<Folder> Folders, string? Stopped = null);

    /// <param name="stop">Re-read before each folder's rename; a reason ends the pass with nothing more deleted.</param>
    public async Task<Result> RunAsync(string worktree, Guid runId, TimeSpan minAge, bool execute, Func<string?> stop, CancellationToken ct)
    {
        var listed = await ListAsync(worktree, ct);
        if (listed is null) return new([new("", "listing_untrusted")]);
        var cutoff = clock.GetUtcNow().UtcDateTime - minAge;
        var folders = new List<Folder>();
        foreach (var path in listed)
        {
            ct.ThrowIfCancellationRequested();
            var folder = Inspect(worktree, path, cutoff);
            if (stop() is { } stopped) return new(folders, stopped);
            folders.Add(folder.Taken && execute ? Delete(worktree, folder, runId) : folder);
        }
        return new(folders);
    }

    private async Task<List<string>?> ListAsync(string worktree, CancellationToken ct)
    {
        // Through a link, or without a linked worktree's .git file, git would list some other checkout.
        if (File.GetAttributes(worktree).HasFlag(FileAttributes.ReparsePoint) || !File.Exists(Path.Combine(worktree, ".git")))
            return null;
        // Git exits 0 and only warns about a directory it could not read, so a warning voids the listing.
        var listed = await git.StatusWithStandardErrorAsync(worktree,
            ["-c", "core.longpaths=true", "ls-files", "-z", "--others", "--ignored", "--exclude-standard", "--directory"], ct);
        return !listed.Succeeded || listed.WroteStandardError ? null
            : listed.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Where(p => p.EndsWith('/')).Select(p => p.TrimEnd('/')).Where(IsBuildOutput).ToList();
    }

    private static bool IsBuildOutput(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        return !WorktreeIgnoredContentClassifier.NamesAntiphon(path)
            && (name.Equals("bin", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase)
                || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("bin-", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The one read of the folder: links, nested repositories, newest write, protected names and bytes.</summary>
    private Folder Inspect(string worktree, string path, DateTime cutoff)
    {
        try
        {
            if (WorktreeIgnoredContentGate.ReparsePoints(worktree, new([path], [], [])).Length != 0)
                return new(path, "folder_link");
            var root = new DirectoryInfo(FullPath(worktree, path));
            var newest = root.LastWriteTimeUtc;
            var files = new List<string>();
            long bytes = 0;
            var pending = new Stack<DirectoryInfo>([root]);
            while (pending.TryPop(out var directory))
                foreach (var entry in directory.EnumerateFileSystemInfos("*", ListAll))
                {
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) return new(path, "folder_link");
                    // The markers guarded removal preserves (WorktreeNestedRepositories): a checkout or a bare repository.
                    if (entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase)
                        || entry.Name.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
                        return new(path, "nested_repository");
                    if (entry.LastWriteTimeUtc > newest) newest = entry.LastWriteTimeUtc;
                    if (entry is DirectoryInfo child) pending.Push(child);
                    else
                    {
                        files.Add(path + entry.FullName[root.FullName.Length..].Replace('\\', '/'));
                        bytes += ((FileInfo)entry).Length;
                    }
                }
            if (newest > cutoff) return new(path, "folder_young");
            return classifier.Classify([.. files]).Disposable.Length == files.Count
                ? new(path, WouldPrune, bytes) : new(path, "folder_protected");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(path, "inspection_error");
        }
    }

    private static Folder Delete(string worktree, Folder folder, Guid runId)
    {
        var full = FullPath(worktree, folder.Path);
        var leaf = Path.GetFileName(full);
        // A folder an earlier run could not finish keeps its first name, so names never grow.
        if (leaf.StartsWith(AsidePrefix, StringComparison.Ordinal) && leaf.Length > AsidePrefix.Length + 9)
            leaf = leaf[(AsidePrefix.Length + 9)..];
        var aside = Path.Combine(Path.GetDirectoryName(full)!, AsidePrefix + runId.ToString("N")[..8] + "-" + leaf);
        try { WorktreeNoFollowDelete.MoveAside(full, aside); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return new(folder.Path, "folder_held", Detail: WorktreeNoFollowDelete.RefusalOf(ex)); }
        try { WorktreeNoFollowDelete.DeleteSettled(aside, preserveNestedRepositories: false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return new(folder.Path, "delete_incomplete", Detail: WorktreeNoFollowDelete.RefusalOf(ex)); }
        return Directory.Exists(aside) ? new(folder.Path, "delete_incomplete") : folder with { Reason = Pruned };
    }

    /// <summary>The extended-length form on Windows, so the walk, the rename and the delete all reach a path past MAX_PATH.</summary>
    private static string FullPath(string worktree, string path) =>
        WorktreePathLimit.ExtendedWindowsPath(Path.GetFullPath(Path.Combine(worktree, path)));

    private static readonly EnumerationOptions ListAll = new() { AttributesToSkip = 0, IgnoreInaccessible = false };
}
