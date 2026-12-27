using System.Text;
using Antiphon.GitApi;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Domain;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Infrastructure.Git;

/// <summary>
/// CARD-0695: a restart during preparation can leave a task's branch without its worktree directory. The same task is
/// prepared again only on evidence; a fact that cannot be read is not evidence. Nothing here deletes or moves a branch,
/// a registration or a creation record: a branch without a registration is attached again as it is, and a registration
/// without a directory gets its directory back from its own index.
/// </summary>
public sealed partial class WorktreeManager
{
    // State git keeps in a worktree's own admin directory while an operation is unfinished.
    private static readonly string[] UnfinishedOperationMarkers =
        ["MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "BISECT_LOG", "rebase-merge", "rebase-apply", "sequencer", "AUTO_MERGE"];

    private const string Retry = "then retry the task.";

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

    /// <summary>What an operator runs when the branch is kept and nothing is registered at the path.</summary>
    private static string AttachByHand(string repoPath, string worktreePath, string branch) =>
        $"To keep the branch's commits, run: git -C \"{repoPath}\" worktree add \"{worktreePath}\" \"{branch}\", {Retry} "
        + $"To start over and keep the old commits aside, run: git -C \"{repoPath}\" branch -m \"{branch}\" \"kept/{branch}\", {Retry}";

    /// <summary>What an operator runs when a registration is left without a usable directory.</summary>
    private static string ReplaceRegistrationByHand(
        string repoPath, string worktreePath, string branch, string? admin, bool locked) =>
        (Directory.Exists(worktreePath)
            ? $"Save anything needed from {worktreePath} and move it away. Then "
            : "If the disk that held the folder is only detached, attach it, " + Retry + " Otherwise ")
        + (admin is null ? "" : $"look for staged work with: git --git-dir=\"{admin}\" diff --cached --stat HEAD, and when none of it is needed ")
        + "run: " + (locked ? $"git -C \"{repoPath}\" worktree unlock \"{worktreePath}\" and " : "")
        + $"git -C \"{repoPath}\" worktree add --force \"{worktreePath}\" \"{branch}\" (this drops the old registration and its index), {Retry}";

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

    /// <summary>The unique admin directory for messages, or null: a message never fails the refusal it belongs to.</summary>
    private async Task<string?> TryFindAdminAsync(string repoPath, string worktreePath, CancellationToken ct)
    {
        try
        {
            var common = CanonicalGitPath(await Open(repoPath).CommonDirectoryAsync(ct));
            return FindAdminDirectories(common, worktreePath) is [var only] ? only : null;
        }
        catch (Exception ex) when (ex is GitCommandException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"its registration {admin} could not be read ({ex.Message})";
        }
    }

    /// <summary>
    /// The branch exists, and neither a registration nor a directory does (a restart between the two steps of
    /// <c>git worktree add -b</c>, or a registration removed later). Returns the creation record when it proves that
    /// this creation made the branch, that no other checkout or half-made registration holds work of it, and that
    /// origin's last known tip has nothing the branch lacks. The caller then attaches the branch where it is.
    /// </summary>
    private async Task<WorktreeMetadata> RequireReattachableAsync(string repoPath, string worktreeRoot, string worktreePath,
        string cardId, string branch, string baseRef, CancellationToken ct)
    {
        var refName = "refs/heads/" + branch;
        ConflictException Refuse(string reason, string? wayOut = null) =>
            RefuseRecovery($"Worktree branch already exists: {branch}, and {reason}", wayOut ?? AttachByHand(repoPath, worktreePath, branch));

        // The record lives under the worktree root, so reading it also proves the volume that held the folder is there.
        var record = await FindMetadataByPathAsync(worktreeRoot, worktreePath, ct);
        if (record is not { SchemaVersion: 2, CreationId: not null } || !GitObjectId.IsFull(record.InitialSha))
            throw Refuse($"no creation record under {worktreeRoot} proves which task made it (if the disk that held the folder is detached, attach it and retry)");
        if (record.CardId != cardId || record.Branch != branch || !PathsEqual(record.RepoPath, repoPath))
            throw Refuse($"the creation record names branch {record.Branch} of {record.CardId} in {record.RepoPath}");
        var initial = record.InitialSha!;
        if (GitObjectId.IsFull(baseRef) && !string.Equals(baseRef, initial, StringComparison.OrdinalIgnoreCase))
            throw Refuse($"the task must start at {baseRef} but the branch was started at {initial}");

        try
        {
            var repository = Open(repoPath);
            var registrations = await repository.WorktreesAsync(ct);
            if (registrations.FirstOrDefault(entry => entry.Branch == refName) is { } holder)
                throw Refuse($"it is checked out in {holder.Path}",
                    $"Finish or commit the work there, run: git -C \"{repoPath}\" worktree remove \"{holder.Path}\", {Retry}");
            if (registrations.Any(entry => PathsEqual(entry.Path, worktreePath)))
                throw Refuse($"{worktreePath} is still registered");

            // A complete record names its admin directory; an interrupted add used git's default name for it.
            var common = CanonicalGitPath(await repository.CommonDirectoryAsync(ct));
            var admin = record.GitDirectory ?? Path.Combine(common, "worktrees", Path.GetFileName(worktreePath));
            if (Directory.Exists(admin)
                && (record.GitDirectory is not null
                    || !File.Exists(Path.Combine(admin, "gitdir")) && File.Exists(Path.Combine(admin, "index"))))
                throw Refuse($"its registration {admin} still exists but does not point at {worktreePath}",
                    $"Run: git -C \"{repoPath}\" worktree repair \"<the folder's present path>\" if the folder was moved, or look for staged work with: "
                    + $"git --git-dir=\"{admin}\" diff --cached --stat {initial} and move that directory out of {Path.Combine(common, "worktrees")}, {Retry}");

            if (await repository.ResolveCommitAsync(refName, ct) is not { } tip)
                throw Refuse("it does not resolve to a commit");
            if (!await repository.IsAncestorAsync(initial, tip, ct))
                throw Refuse($"its tip {tip} does not descend from {initial}, where the task started it");
            // Local knowledge only: this runs inside the dispatch claim, which never uses the network. The later push
            // is not forced, so an origin that moved since is refused there.
            var remoteRef = "refs/remotes/origin/" + branch;
            if (await repository.ResolveCommitAsync(remoteRef, ct) is { } published
                && !await repository.IsAncestorAsync(published, tip, ct))
                throw Refuse($"origin has it at {published}, with commits this repository's branch does not have (local tip {tip})",
                    $"If the published commits continue the local ones, run: git -C \"{repoPath}\" fetch origin \"{branch}:{branch}\", {Retry} "
                    + AttachByHand(repoPath, worktreePath, branch));

            _logger.LogWarning(
                "Attaching kept branch {Branch} at {Tip} (started at {InitialSha}) to {Path} again: its creation {CreationId} left no registration and no directory",
                branch, tip, initial, worktreePath, record.CreationId);
            return record with { AttachedSha = tip };
        }
        catch (Exception ex) when (ex is GitCommandException or IOException or UnauthorizedAccessException)
        {
            throw Refuse($"its state could not be read ({FirstLine(ex.Message)})");
        }
    }

    /// <summary>
    /// Puts a registration's directory back from its own index, so staged work survives. The files are written beside
    /// the target and the finished folder is renamed into place: a restart in between leaves no partial checkout for
    /// the next dispatch to adopt, where the missing files would read as deletions. The caller holds the path's
    /// creation lock, so an unfinished copy found under this name is an earlier interrupted rebuild.
    /// </summary>
    private async Task RebuildDirectoryAsync(
        string repoPath, string worktreeRoot, string worktreePath, string admin, CancellationToken ct)
    {
        var staging = Path.Combine(worktreeRoot, ".r-" + HashPath(worktreePath)[..12]);
        if (Directory.Exists(staging))
            Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);
        try
        {
            // The admin directory is named explicitly: through a .git file git could re-point its gitdir at staging.
            await RunGitAsync(repoPath, ["checkout-index", "--all"], ct, gitDirectory: admin, workTree: staging);
            using (var marker = new FileStream(Path.Combine(staging, ".git"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await marker.WriteAsync(Encoding.UTF8.GetBytes("gitdir: " + admin + "\n"), ct);
                marker.Flush(true);
            }
            Directory.Move(staging, worktreePath);
        }
        catch
        {
            // Only this call's own copy of indexed content.
            try { Directory.Delete(staging, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not remove the unfinished rebuild {Path}", staging);
            }
            throw;
        }
    }
}
