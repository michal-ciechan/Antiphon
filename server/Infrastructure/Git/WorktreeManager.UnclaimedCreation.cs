using System.Text.Json;
using Antiphon.GitApi;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Infrastructure.Git;

/// <summary>
/// CARD-2829: removes what a creation left that was cut off and that no task can claim any more. Nothing is deleted
/// here: a checkout that git itself still marks as unfinished is first finished, and then the guarded removal decides
/// about it as about any other worktree.
/// </summary>
public sealed partial class WorktreeManager
{
    public async Task<WorktreeCreationRecord?> ReadCreationAsync(string path, CancellationToken ct)
    {
        var root = ResolveWorktreeRoot(create: false);
        if (!IsPathUnderRoot(path, root)) return null;
        var file = GetMetadataFilePath(GetMetadataDirectory(root), path);
        WorktreeMetadata? record;
        try { record = JsonSerializer.Deserialize<WorktreeMetadata>(await File.ReadAllTextAsync(file, ct), JsonOptions); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
        return record is { SchemaVersion: 2, CreationId: Guid id } && GitObjectId.IsFull(record.InitialSha)
            && !string.IsNullOrWhiteSpace(record.RepoPath) && !string.IsNullOrWhiteSpace(record.Branch)
            && !string.IsNullOrWhiteSpace(record.Path) && PathsEqual(record.Path, path)
            ? new(id, record.RepoPath, record.Path, record.Branch, record.InitialSha!, record.GitDirectory, record.LastTouchedAt)
            : null;
    }

    private async Task<WorktreeRemoval> RemoveUnclaimedCreationAsync(WorktreeRemovalRequest request, CancellationToken ct)
    {
        static WorktreeRemoval Hold(string reason, string? detail = null) => new(false, false, false, reason) { Detail = detail };
        if (_guardedRemoval is null) return Hold("removal_evidence_reader_required");
        if (request is not { CreationId: not null, LiveAuthorization: not null, RegistrationSettledBefore: not null }) return Hold("creation_receipt_required");
        var root = ResolveWorktreeRoot(create: false);
        var path = request.Source.WorktreePath;
        FileStream creationLock;
        try { creationLock = LockCreation(root, path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Hold("creation_running", FirstLine(ex.Message)); }
        using (creationLock)
        {
            string? reason, detail, admin;
            try
            {
                var common = CanonicalGitPath(await Open(request.Source.RepositoryPath).CommonDirectoryAsync(ct));
                if (!PathsEqual(common, request.CommonDirectory) || !_creationLeases.Owns(request.Lease, common))
                    return Hold("repository_lease_required");
                (reason, detail, admin) = await PrepareUnclaimedCreationAsync(request, root, common, ct);
            }
            catch (Exception ex) when (ex is InvalidOperationException || IsUnreadable(ex))
            {
                return Hold("creation_check_failed", FirstLine(ex.Message));
            }
            if (reason is not null) return Hold(reason, detail);
            var removed = await _guardedRemoval.RemoveAsync(request with { ManagedRoot = root, GitDirectory = admin ?? request.GitDirectory }, ct);
            if (removed.IsClean) await DeleteMetadataForPathAsync(root, path, ct);
            return removed;
        }
    }

    /// <summary>
    /// Null when the guarded removal may decide, else why the folder and the branch stay. Git's own answers only; a
    /// question without an answer throws. The caller holds the repository lease, so no creation runs, and none that an
    /// ended server started: its journaled git keeps the lease away while it lives.
    /// </summary>
    private async Task<(string? Reason, string? Detail, string? Admin)> PrepareUnclaimedCreationAsync(
        WorktreeRemovalRequest request, string root, string common, CancellationToken ct)
    {
        var (repo, path, refName, start) =
            (request.Source.RepositoryPath, request.Source.WorktreePath, request.Source.SourceFullRef, request.ExpectedSourceSha);
        static (string?, string?, string?) Hold(string reason, string? detail = null) => (reason, detail, null);

        // An earlier removal was stopped after its checks: its own receipt says how to go on.
        if (WorktreeSetAside.Read(common, path) is { } pending) return (null, null, pending.GitDirectory);
        if (DescribeUnusablePath(path) is { } unusable) return Hold("creation_folder_foreign", unusable);

        if (await Open(repo).ResolveCommitAsync(refName, ct) != start) return Hold("creation_branch_moved");
        if (await DescribeLogAsync(Path.Combine(common, "logs", refName), start, ct) is { } moved) return Hold("creation_has_work", moved);
        if (await GuardedWorktreeRemoval.StartOnlyHereAsync(_creationGit, repo, refName["refs/heads/".Length..], start, ct) is { } alone)
            return Hold(alone);
        var here = (await Open(repo).WorktreesAsync(ct)).Where(entry => PathsEqual(entry.Path, path)).ToArray();
        var present = Directory.Exists(path);
        if (here.Length == 0)
            // The add made the branch and got no further. A folder that git does not know can be anything.
            return present ? Hold("unregistered_directory")
                : Directory.Exists(request.GitDirectory) ? Hold("creation_registration_unclear", request.GitDirectory)
                : (null, null, null);
        if (!present) return Hold("creation_folder_missing");
        if (here.Length != 1 || FindAdminDirectories(common, path) is not [var admin]) return Hold("creation_registration_unclear");
        // The creation is long over. Who unlocked the worktree or added it again since then did it by hand and works in it.
        if (new DirectoryInfo(admin).EnumerateFileSystemInfos().Append(new DirectoryInfo(admin))
            .Any(entry => entry.LastWriteTimeUtc > request.RegistrationSettledBefore!.Value.UtcDateTime)) return Hold("creation_registration_recent");
        if (DescribeForeignFolder(path, admin) is { } foreign) return Hold("creation_folder_foreign", foreign);
        if (!PathsEqual(await _creationGit.CanonicalDirectoryAsync(path, ct), path)
            || !PathsEqual(await _creationGit.CanonicalDirectoryAsync(root, ct), root)) return Hold("worktree_confinement_changed");
        if (!File.Exists(Path.Combine(admin, "HEAD"))) return Hold("creation_before_head");
        if (here[0].Branch != refName || here[0].Head != start) return Hold("creation_branch_moved");
        if (await DescribeAdminWorkAsync(repo, admin, start, ct) is { } work) return Hold("creation_has_work", work);
        if (!File.Exists(Path.Combine(admin, "locked"))) return (null, null, admin);

        // Git takes this mark away when the checkout is complete, so nobody was ever given a folder that has it.
        var record = await FindMetadataByPathAsync(root, path, ct);
        if (ReadLockReason(admin) != "initializing" || record is not { CreationComplete: false }) return Hold("registration_locked");
        if (await request.LiveAuthorization!(ct) is { } claimed) return Hold(claimed);
        return await FinishCheckoutAsync(request, admin, ct) is { } unfinished ? Hold(unfinished) : (null, null, admin);
    }

    /// <summary>
    /// Finishes the checkout of a killed <c>git worktree add</c>, so that its folder can be judged by its content. A
    /// file that is missing is git's own unfinished work here and is written. Every file that is there must be the
    /// commit's, byte for byte in git's terms: one that is cut short, changed, added or ignored keeps the folder as it
    /// is, because it cannot be told from a person's. Null when the checkout is complete and unlocked.
    /// </summary>
    private async Task<string?> FinishCheckoutAsync(WorktreeRemovalRequest request, string admin, CancellationToken ct)
    {
        var path = request.Source.WorktreePath;
        // The guarded removal asks this too, but only once the missing files are written: into a volume mounted here.
        WorktreeNoFollowDelete.RejectUndeletable(path);
        var index = Path.Combine(admin, "index");
        // An index of our own until the folder has proved itself: a held folder keeps its registration as it was.
        var own = File.Exists(index) ? null : index + ".antiphon";
        try
        {
            if (own is not null)
            {
                File.Delete(own);
                await RunGitAsync(path, ["read-tree", request.ExpectedSourceSha], ct, gitDirectory: admin, workTree: path, indexFile: own);
            }
            async Task<string[]> StatusAsync() => (await RunGitAsync(path,
                    ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignored", "--ignore-submodules=none"], ct,
                    useInProcess: false, gitDirectory: admin, workTree: path, indexFile: own)).Stdout
                .Split('\0', StringSplitOptions.RemoveEmptyEntries);
            var changes = await StatusAsync();
            if (changes.Any(change => !change.StartsWith(" D ", StringComparison.Ordinal))) return "creation_files_changed";
            if (changes.Length != 0)
            {
                await RunGitAsync(path, ["checkout-index", "--all"], ct, gitDirectory: admin, workTree: path, indexFile: own);
                if ((await StatusAsync()).Length != 0) return "creation_files_changed";
            }
            if (await request.LiveAuthorization!(ct) is { } claimed) return claimed;
            if (own is not null)
            {
                // The killed git's lock of the index. Nothing that lives can hold it while the lease is ours.
                if (File.Exists(index + ".lock")) File.Move(index + ".lock", index + ".lock." + KeptSuffix());
                File.Move(own, index);
            }
        }
        finally
        {
            if (own is not null) File.Delete(own);
        }
        await RunGitAsync(request.Source.RepositoryPath, ["worktree", "unlock", path], ct);
        _logger.LogWarning("Finished the interrupted checkout of creation {CreationId} at {Path} to remove it", request.CreationId, path);
        return null;
    }

    /// <summary>The first commit besides <paramref name="start"/> that a reflog names, or null.</summary>
    private static async Task<string?> DescribeLogAsync(string log, string start, CancellationToken ct)
    {
        if (!File.Exists(log)) return null;
        foreach (var line in await File.ReadAllLinesAsync(log, ct))
            if (line.Split(' ', 3) is not [_, var named, ..] || named != start)
                return $"{log} names a commit besides {start}";
        return null;
    }
}
