using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Antiphon.GitApi;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Domain;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Infrastructure.Git;

/// <summary>
/// CARD-0695: a restart during preparation can leave a task's branch without its worktree directory. The same task is
/// prepared again only on evidence; a fact that cannot be read is not evidence. A branch without a registration is attached
/// again as it is, and a registration without a directory gets its directory back from its own index. Deleted is only
/// what an interrupted add left behind while its branch was still at the commit it started from.
/// </summary>
public sealed partial class WorktreeManager
{
    // State git keeps in a worktree's own admin directory while an operation is unfinished.
    private static readonly string[] UnfinishedOperationMarkers =
        ["MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "BISECT_LOG", "rebase-merge", "rebase-apply", "sequencer", "AUTO_MERGE"];

    private const string Retry = "then retry the task.";

    /// <summary>The renames of the recovery and the heal; a test injects one that fails the way Windows does.</summary>
    internal WorktreeRenames Renames { get; set; } = WorktreeRenames.System;

    private static bool IsUnreadable(Exception ex) =>
        ex is GitCommandException or GitCommandTimeoutException or IOException or UnauthorizedAccessException;

    private static ConflictException RefuseRecovery(string reason, string wayOut) =>
        new($"{reason}; nothing removed. {wayOut}");

    /// <summary>
    /// Why <paramref name="path"/> can be neither used nor taken for a deleted folder: something other than a directory
    /// is there, or it could not be read. Null when it is a directory or is proven absent. <c>Directory.Exists</c>
    /// answers false for all of those.
    /// </summary>
    internal static string? DescribeUnusablePath(string path)
    {
        try
        {
            return WorktreeNoFollowDelete.ReadPathAttributes(path) is null || Directory.Exists(path)
                ? null
                : $"{path} exists and is not a directory";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{path} could not be read ({ex.Message}), so it is not proven to be missing";
        }
    }

    // The commands of a refusal are for bash and PowerShell alike, one to a line. They rename, attach or detach and never
    // delete, and a name with the time in it is free the second time too.
    private static string Run(string purpose, params IEnumerable<string?> commands) =>
        $"{purpose}, run:\n{string.Join('\n', commands.OfType<string>())}\n{Retry}";

    private string KeptSuffix() => "kept-" + _timeProvider.GetUtcNow().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

    private string MoveFolderAway(string worktreePath) => $"mv \"{worktreePath}\" \"{worktreePath}.{KeptSuffix()}\"";

    private static string FreeBranch(string holder) =>
        Run("Commit anything needed there. To free the branch without touching its files", $"git -C \"{holder}\" switch --detach");

    /// <summary>
    /// What an operator runs when the branch is kept and nothing is registered at the path. A record that contradicts
    /// the branch is moved away as well: the next dispatch then adopts the checkout as git describes it.
    /// </summary>
    private string AttachByHand(string repoPath, string worktreeRoot, string worktreePath, string branch, bool published)
    {
        var record = GetMetadataFilePath(GetMetadataDirectory(worktreeRoot), worktreePath);
        return Run("To keep the branch's commits",
                File.Exists(record) ? $"mv \"{record}\" \"{record}.{KeptSuffix()}\"" : null,
                $"git -C \"{repoPath}\" worktree add \"{worktreePath}\" \"{branch}\"")
            + "\n" + (published
                ? "origin has this branch too, so a later push of a new branch with the same name is rejected: to start over, dispatch the work as a new task."
                : Run("To start over and keep the old commits aside",
                    $"git -C \"{repoPath}\" branch -m \"{branch}\" \"kept/{branch}-{KeptSuffix()}\""));
    }

    /// <summary>
    /// What an operator runs when a registration is in the way: name the commits only it holds, then move it, with its
    /// index, out of git's sight. The branch is then attached again, or refused for a reason of its own.
    /// </summary>
    private async Task<string> SetRegistrationAsideAsync(
        string repoPath, string worktreePath, string branch, CancellationToken ct, string? admin = null)
    {
        try
        {
            var common = CanonicalGitPath(await Open(repoPath).CommonDirectoryAsync(ct));
            var admins = admin is null ? FindAdminDirectories(common, worktreePath) : [admin];
            var folder = Directory.Exists(worktreePath);
            var commits = new List<string>();
            foreach (var each in admins)
                commits.AddRange(await FindCommitsOnlyInAsync(repoPath, each, ct));
            return (folder ? "" : $"If the disk that held the folder is only detached, attach it, {Retry}\n")
                + Run(folder ? "To move the folder and its registration away" : "To move the registration away",
                    [
                        .. commits.Distinct().Select(commit => $"git -C \"{repoPath}\" branch \"kept/{branch}-{commit[..12]}\" {commit}"),
                        folder ? MoveFolderAway(worktreePath) : null,
                        .. admins.Select(each => $"mv \"{each}\" \"{Path.Combine(common, "kept-worktree-" + Path.GetFileName(each))}.{KeptSuffix()}\""),
                    ]);
        }
        catch (Exception ex) when (ex is InvalidOperationException || IsUnreadable(ex))
        {
            return $"The registrations of {repoPath}, or the commits they name, could not be read ({FirstLine(ex.Message)}): correct that, {Retry}";
        }
    }

    /// <summary>The commits <paramref name="admin"/> names in any of its files that no branch, tag or remote branch reaches.</summary>
    private async Task<IReadOnlyList<string>> FindCommitsOnlyInAsync(string repoPath, string admin, CancellationToken ct)
    {
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(admin, "*", SearchOption.AllDirectories))
            if (!Path.GetFileName(file).StartsWith("index", StringComparison.Ordinal))
                foreach (Match match in ObjectIdPattern().Matches(await File.ReadAllTextAsync(file, ct)))
                    if (match.Value.Trim('0').Length > 0)
                        named.Add(match.Value);
        if (named.Count == 0)
            return [];
        // By stdin: a long history does not fit on a command line. A commit that is no other's parent here keeps them all.
        var only = (await RunGitAsync(repoPath,
                ["rev-list", "--ignore-missing", "--parents", "--stdin", "--not", "--branches", "--tags", "--remotes"], ct,
                useInProcess: false, input: string.Join('\n', named) + "\n")).Stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ')).ToArray();
        return only.Select(line => line[0]).Except(only.SelectMany(line => line.Skip(1))).ToArray();
    }

    [GeneratedRegex("(?<![0-9a-f])(?:[0-9a-f]{64}|[0-9a-f]{40})(?![0-9a-f])")]
    private static partial Regex ObjectIdPattern();

    /// <summary>
    /// A git stopped while it changed the branch leaves the branch's lock file, and no later git can change it. A lock
    /// of a live git looks the same, so the file is only named, before anything is removed.
    /// </summary>
    private async Task<ConflictException?> DescribeBranchLockAsync(string repoPath, string branch, CancellationToken ct)
    {
        var common = CanonicalGitPath(await Open(repoPath).CommonDirectoryAsync(ct));
        var file = Path.GetFullPath(Path.Combine(common, "refs", "heads", branch + ".lock"));
        return File.Exists(file)
            ? RefuseRecovery($"{file} exists: a git process is changing the branch, or was stopped while it did",
                Run("Retry the task first. If the file stays and no git process works in the repository: to move it away",
                    $"mv \"{file}\" \"{Path.Combine(common, Path.GetFileName(file))}.{KeptSuffix()}\""))
            : null;
    }

    /// <summary>
    /// A <c>git worktree add</c> stopped between creating its <c>commondir</c> and writing it stops every worktree
    /// listing of the repository, for all tasks. Writes what git writes there, and only for an add that has neither
    /// HEAD nor index yet. The usual recovery then decides about that creation. False when there was none.
    /// </summary>
    internal async Task<bool> FinishCommondirAsync(string repoPath, CancellationToken ct)
    {
        var worktrees = Path.Combine(CanonicalGitPath(await Open(repoPath).CommonDirectoryAsync(ct)), "worktrees");
        var finished = false;
        foreach (var admin in Directory.Exists(worktrees) ? Directory.EnumerateDirectories(worktrees) : [])
        {
            var commondir = new FileInfo(Path.Combine(admin, "commondir"));
            if (commondir is not { Exists: true, Length: 0 } || !File.Exists(Path.Combine(admin, "locked"))
                || ReadLockReason(admin) != "initializing"
                || Path.Exists(Path.Combine(admin, "HEAD")) || Path.Exists(Path.Combine(admin, "index")))
                continue;
            try
            {
                // Without truncating it: a git that is still alive writes the same bytes to the same place.
                await using var file = new FileStream(commondir.FullName, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                await file.WriteAsync("../..\n"u8.ToArray(), ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw RefuseRecovery($"{commondir.FullName} is empty and stops git from listing worktrees, and it could not be written ({FirstLine(ex.Message)})",
                    $"Make it writable, {Retry}");
            }
            _logger.LogWarning("Finished the empty {Path} of an interrupted git worktree add", commondir.FullName);
            finished = true;
        }
        return finished;
    }

    /// <summary>The admin directories whose <c>gitdir</c> names <paramref name="worktreePath"/>.</summary>
    private static string[] FindAdminDirectories(string commonDirectory, string worktreePath)
    {
        var worktrees = Path.Combine(commonDirectory, "worktrees");
        return Directory.Exists(worktrees)
            ? Directory.EnumerateDirectories(worktrees).Where(admin => AdminNames(admin, worktreePath)).ToArray()
            : [];
    }

    private static bool AdminNames(string admin, string worktreePath)
    {
        var gitdir = Path.Combine(admin, "gitdir");
        // worktree.useRelativePaths writes it relative to the admin directory.
        return File.Exists(gitdir) && File.ReadAllText(gitdir).Trim() is { Length: > 0 } named
            && PathsEqual(Path.GetFullPath(named, admin), Path.Combine(worktreePath, ".git"));
    }

    /// <summary>The unique admin directory, or null.</summary>
    private async Task<string?> TryFindAdminAsync(string repoPath, string worktreePath, CancellationToken ct)
    {
        try
        {
            var common = CanonicalGitPath(await Open(repoPath).CommonDirectoryAsync(ct));
            return FindAdminDirectories(common, worktreePath) is [var only] ? only : null;
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return null;
        }
    }

    /// <summary>The first two names in the folder; none when there is no folder. An unreadable folder counts as used.</summary>
    private static string[] FolderEntries(string worktreePath)
    {
        try
        {
            return Directory.Exists(worktreePath)
                ? Directory.EnumerateFileSystemEntries(worktreePath).Take(2).Select(entry => Path.GetFileName(entry)!).ToArray()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ["(unreadable)"];
        }
    }

    /// <summary>
    /// Deletes what an interrupted <c>git worktree add</c> left, after the caller proved that nothing is lost. A
    /// restart at any point leaves a state the next dispatch recovers: the folder goes by one rename, so no folder
    /// without its <c>.git</c> file is ever left, and the registration loses its content before it loses its name.
    /// </summary>
    private void DeleteInterruptedCreation(string worktreeRoot, string worktreePath, string admin)
    {
        var aside = AsidePath(worktreeRoot, worktreePath);
        DeleteAside(aside, admin);
        if (Directory.Exists(worktreePath))
        {
            WorktreeNoFollowDelete.MoveAside(worktreePath, aside, Renames);
            // Whatever took the path since it was checked is given back.
            if (DescribeForeignFolder(aside, admin) is { } foreign)
            {
                var now = WorktreeNoFollowDelete.Restore(aside, worktreePath) ? worktreePath : aside;
                throw RefuseRecovery($"The folder at {worktreePath} changed during the recovery: {foreign}", Run("To move the folder away", MoveFolderAway(now)));
            }
            DeleteAside(aside, admin);
        }
        string[] last = ["gitdir", "commondir", "locked"];
        foreach (var name in new[] { "index", "HEAD" })
            File.Delete(Path.Combine(admin, name));
        foreach (var entry in Directory.EnumerateFileSystemEntries(admin).Where(entry => !last.Contains(Path.GetFileName(entry))).ToArray())
            if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
            else File.Delete(entry);
        File.Delete(Path.Combine(admin, "gitdir"));
        Directory.Delete(admin, recursive: true);
    }

    /// <summary>
    /// Why the folder is not proven to be the checkout of <paramref name="admin"/>, or null. An absent or empty folder
    /// passes, and one that holds only the empty <c>.git</c> file an add was stopped at.
    /// </summary>
    private static string? DescribeForeignFolder(string folder, string admin)
    {
        const string notOurs = "the .git in it is not this creation's .git file";
        try
        {
            if (WorktreeNoFollowDelete.ReadPathAttributes(folder) is not { } attributes) return null;
            if ((attributes & FileAttributes.ReparsePoint) != 0) return $"{folder} is a link";
            var entries = FolderEntries(folder);
            if (entries.Length == 0) return null;
            var file = Path.Combine(folder, ".git");
            if (WorktreeNoFollowDelete.ReadPathAttributes(file) is not { } git)
                return "the folder holds files but no .git, so they are not proven to be this creation's";
            if ((git & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return notOurs;
            var text = File.ReadAllText(file).Trim();
            if (text.Length == 0) return entries is [".git"] ? null : notOurs;
            const string prefix = "gitdir:";
            return text.StartsWith(prefix, StringComparison.Ordinal)
                && PathsEqual(Path.GetFullPath(text[prefix.Length..].Trim(), folder), admin) ? null : notOurs;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return $"{folder} could not be read ({FirstLine(ex.Message)})";
        }
    }

    // The caller holds the path's creation lock, so what is found under this name should be left from an earlier restart.
    private static string AsidePath(string worktreeRoot, string worktreePath) =>
        Path.Combine(worktreeRoot, ".r-" + HashPath(worktreePath)[..12]);

    /// <summary>Deletes our own copy, its <c>.git</c> file last: the rest of a deletion that is stopped still proves itself.</summary>
    private void DeleteAside(string aside, string admin)
    {
        if (DescribeForeignFolder(aside, admin) is { } foreign)
            throw RefuseRecovery($"{aside} is in the way: {foreign}", Run("To move it away", MoveFolderAway(aside)));
        if (!Directory.Exists(aside)) return;
        // Its entries go one by one, so the check of each is too late for the ones before it.
        WorktreeNoFollowDelete.RejectUndeletable(Path.GetFullPath(aside));
        foreach (var entry in Directory.EnumerateFileSystemEntries(aside).Where(entry => Path.GetFileName(entry) != ".git").ToArray())
            WorktreeNoFollowDelete.DeleteSettled(entry, preserveNestedRepositories: false, Renames);
        WorktreeNoFollowDelete.DeleteSettled(aside, preserveNestedRepositories: false, Renames);
    }

    /// <summary>
    /// What deleting <paramref name="admin"/> would lose, or null when it is proven to hold nothing but a checkout of
    /// <paramref name="expectedSha"/>. A stash is shared by the repository and is not at risk.
    /// </summary>
    private async Task<string?> DescribeAdminWorkAsync(
        string repoPath, string admin, string expectedSha, CancellationToken ct)
    {
        try
        {
            foreach (var marker in UnfinishedOperationMarkers)
                if (Path.Exists(Path.Combine(admin, marker)))
                    return $"its registration {admin} holds an unfinished git operation ({marker})";
            var refs = Path.Combine(admin, "refs");
            if (Directory.Exists(refs) && Directory.EnumerateFiles(refs, "*", SearchOption.AllDirectories).Any())
                return $"its registration {admin} holds private refs";
            var log = Path.Combine(admin, "logs", "HEAD");
            if (File.Exists(log))
            {
                foreach (var line in await File.ReadAllLinesAsync(log, ct))
                {
                    var fields = line.Split(' ', 3);
                    if (fields.Length < 3 || fields[1] != expectedSha)
                        return $"its registration {admin} names commit {(fields.Length < 2 ? "(unreadable)" : fields[1])} besides {expectedSha}";
                }
            }

            if (!File.Exists(Path.Combine(admin, "index")))
                return null;
            var staged = await RunGitAsync(repoPath, ["diff-index", "--cached", "--quiet", expectedSha], ct,
                throwOnError: false, useInProcess: false, gitDirectory: admin);
            return staged.ExitCode switch
            {
                0 => null,
                1 => $"its registration {admin} holds staged content that differs from {expectedSha}",
                _ => $"the index of its registration {admin} could not be compared with {expectedSha} ({FirstLine(staged.Stderr)})",
            };
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return $"its registration {admin} could not be read ({FirstLine(ex.Message)})";
        }
    }

    /// <summary>
    /// The branch exists, and neither a registration nor a directory does (a restart between the two steps of
    /// <c>git worktree add -b</c>, or a registration removed later). Returns the creation record when it proves that
    /// this creation made the branch, that no other checkout or half-made registration holds work of it, and that
    /// origin's last known tip has nothing the branch lacks. The caller then attaches the branch where it is. Null when
    /// the task must now start at another commit and the interrupted creation never got past its own start: that branch
    /// is deleted, as after an interrupted add (CARD-1448), and the caller creates it afresh.
    /// </summary>
    private async Task<WorktreeMetadata?> RequireReattachableAsync(string repoPath, string worktreeRoot, string worktreePath,
        string cardId, string branch, string baseRef, CancellationToken ct)
    {
        var refName = "refs/heads/" + branch;
        var remoteRef = "refs/remotes/origin/" + branch;
        string? published = null;
        ConflictException Refuse(string reason, string? wayOut = null) =>
            RefuseRecovery($"Worktree branch already exists: {branch}, and {reason}",
                wayOut ?? AttachByHand(repoPath, worktreeRoot, worktreePath, branch, published is not null));

        try
        {
            var repository = Open(repoPath);
            published = await repository.ResolveCommitAsync(remoteRef, ct);
            // The record lives under the worktree root, so reading it also proves the volume that held the folder is there.
            var record = await FindMetadataByPathAsync(worktreeRoot, worktreePath, ct);
            if (record is not { SchemaVersion: 2, CreationId: not null } || !GitObjectId.IsFull(record.InitialSha))
                throw Refuse($"no creation record under {worktreeRoot} proves which task made it (if the disk that held the folder is detached, attach it and retry)");
            if (record.CardId != cardId || record.Branch != branch || !PathsEqual(record.RepoPath, repoPath))
                throw Refuse($"the creation record names branch {record.Branch} of {record.CardId} in {record.RepoPath}");
            var initial = record.InitialSha!;

            var holder = (await repository.WorktreesAsync(ct)).FirstOrDefault(entry => entry.Branch == refName);

            // A complete record names its admin directory; an interrupted add used git's default name for it.
            var common = CanonicalGitPath(await repository.CommonDirectoryAsync(ct));
            var admin = record.GitDirectory ?? Path.Combine(common, "worktrees", Path.GetFileName(worktreePath));
            var gitdir = Path.Combine(admin, "gitdir");
            if (Directory.Exists(admin)
                && (record.GitDirectory is not null
                    || !File.Exists(gitdir) && new[] { "index", "HEAD", "logs" }.Any(name => Path.Exists(Path.Combine(admin, name)))))
                throw Refuse($"its registration {admin} still exists but does not point at {worktreePath}",
                    await SetRegistrationAsideAsync(repoPath, worktreePath, branch, ct, admin));
            if (holder is not null)
                throw Refuse($"it is checked out in {holder.Path}", FreeBranch(holder.Path));

            if (await repository.ResolveCommitAsync(refName, ct) is not { } tip)
                throw Refuse("it does not resolve to a commit");
            if (!await repository.IsAncestorAsync(initial, tip, ct))
                throw Refuse($"its tip {tip} does not descend from {initial}, where the task started it");
            // Local knowledge only: this runs inside the dispatch claim, which never uses the network. The later push
            // is not forced, so an origin that moved since is refused there.
            if (published is not null && !await repository.IsAncestorAsync(published, tip, ct))
                throw Refuse($"origin has it at {published}, with commits this repository's branch does not have (local tip {tip})",
                    Run("To continue from origin's commits and keep the local ones aside",
                        $"git -C \"{repoPath}\" branch -m \"{branch}\" \"kept/{branch}-{KeptSuffix()}\"",
                        $"git -C \"{repoPath}\" branch --no-track \"{branch}\" \"{remoteRef}\"")
                    + " To start over, dispatch the work as a new task: a later push of a new branch with this name is rejected.");

            if (GitObjectId.IsFull(baseRef) && !string.Equals(baseRef, initial, StringComparison.OrdinalIgnoreCase))
            {
                if (record is { CreationComplete: false, AttachedSha: null } && tip == initial && published is null
                    && (await RunGitAsync(repoPath, ["update-ref", "--no-deref", "-d", refName, initial], ct, throwOnError: false)).ExitCode == 0)
                {
                    _logger.LogWarning(
                        "Deleted untouched branch {Branch} of interrupted creation {CreationId}: it started at {InitialSha}, the task now starts at {BaseRef}",
                        branch, record.CreationId, initial, baseRef);
                    return null;
                }
                throw Refuse($"the task must start at {baseRef} but the branch was started at {initial}");
            }

            _logger.LogWarning(
                "Attaching kept branch {Branch} at {Tip} (started at {InitialSha}) to {Path} again: its creation {CreationId} left no registration and no directory",
                branch, tip, initial, worktreePath, record.CreationId);
            return record with { AttachedSha = tip };
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            throw Refuse($"its state could not be read ({FirstLine(ex.Message)})");
        }
    }

    /// <summary>
    /// Puts a registration's directory back from its own index, so staged work survives. The files are written beside
    /// the target and the finished folder is renamed into place: a restart in between leaves no partial checkout for
    /// the next dispatch to adopt, where the missing files would read as deletions.
    /// </summary>
    private async Task RebuildDirectoryAsync(
        string repoPath, string worktreeRoot, string worktreePath, string admin, CancellationToken ct)
    {
        var staging = AsidePath(worktreeRoot, worktreePath);
        DeleteAside(staging, admin);
        Directory.CreateDirectory(staging);
        try
        {
            // First, so that a copy left by a restart proves itself.
            using (var marker = new FileStream(Path.Combine(staging, ".git"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await marker.WriteAsync(Encoding.UTF8.GetBytes("gitdir: " + admin + "\n"), ct);
                marker.Flush(true);
            }
            // The admin directory is named explicitly: through the .git file git could re-point its gitdir at staging.
            await RunGitAsync(repoPath, ["checkout-index", "--all"], ct, gitDirectory: admin, workTree: staging);
            WorktreeNoFollowDelete.MoveAside(staging, worktreePath, Renames);
        }
        catch
        {
            // Only this call's own copy of indexed content.
            try { DeleteAside(staging, admin); }
            catch (Exception ex) when (ex is ConflictException or IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not remove the unfinished rebuild {Path}", staging);
            }
            throw;
        }
    }
}
