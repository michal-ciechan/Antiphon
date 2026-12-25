using Antiphon.GitApi;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0688 D-2/D-4/D-7: builds one schema-3 operation. The source is the branch ref plus the reviewed SHA;
/// the task worktree is read once, for its git directory. The rebase base is the observed remote target, and
/// local target must be an ancestor of it, except when it is exactly the reviewed source and
/// the observed remote is its ancestor (unpushed unrelated local commits belong to the operator).
/// </summary>
internal static class LandOperationFactory
{
    internal sealed record Outcome(AgentTaskLanding? Operation, string? Reason, LandInspectionDiagnostic? Diagnostic = null, string? Detail = null);

    public static async Task<Outcome> CreateAsync(ILandingGit git, ILandWorkspace workspace, DateTime now,
        AgentTask task, AgentTaskLandRequest request, LandSourceCoordinates coordinates, string common,
        AgentTaskLanding? previous, CancellationToken ct)
    {
        var expected = request.ExpectedSourceSha!;
        var local = await ReadBranchAsync(git, coordinates.RepositoryPath, coordinates.SourceFullRef, ct);
        if (local.Reason is not null) return new(null, local.Reason);
        if (local.Sha != request.LocalBeforeSha) return new(null, "source_changed");
        var derivation = IsLegacyDerivation(previous, local.Sha!, expected);
        // Revalidate even after a saved Resolved checkpoint: a schema-3 preparation never moves the
        // source branch and therefore cannot authorize a different input through predecessor lineage.
        if (local.Sha != expected && !derivation
            && !(request.SourceRelationship == LandSourceRelationship.Behind && request.RemoteSourceSha == expected))
            return new(null, "reviewed_source_mismatch");

        LandingDestination destination;
        try { destination = await git.DestinationAsync(coordinates.RepositoryPath, coordinates.TargetFullRef, ct); }
        catch (IOException ex) { return new(null, "landing_io_error", LandFailureDiagnostic.FromIo(ex)); }

        var targetArgs = new[] { "rev-parse", "--verify", coordinates.TargetFullRef + "^{commit}" };
        var targetLookup = await git.RunAsync(coordinates.RepositoryPath, targetArgs, ct);
        var localTarget = targetLookup.Output.Trim();
        if (!targetLookup.Succeeded || !GitObjectId.IsFull(localTarget))
            return new(null, "commit_lookup_failed", LandFailureDiagnostic.FromCommand(["rev-parse", "--verify"], targetLookup.ExitCode));

        var id = Guid.NewGuid();
        var prefix = $"refs/antiphon/land/{task.Id:N}/{id:N}";
        var remote = await git.ObserveAsync(coordinates.RepositoryPath, destination, expected, prefix + "/remote-observed", ct);
        if (remote.Reason is not null || remote.Sha is null) return new(null, remote.Reason ?? "remote_unknown");
        if (localTarget != remote.Sha)
        {
            var repository = git.Open(coordinates.RepositoryPath);
            bool ancestry;
            try { ancestry = await repository.IsAncestorAsync(localTarget, remote.Sha, ct); }
            catch (GitCommandException) { return new(null, "ancestry_error"); }
            if (!ancestry)
            {
                // The reviewed commit can already be in the canonical checkout while the remote
                // target still needs publication. This exception never admits a later local tip.
                var reviewedOnly = false;
                if (localTarget == expected)
                {
                    try { reviewedOnly = await repository.IsAncestorAsync(remote.Sha, expected, ct); }
                    catch (GitCommandException) { return new(null, "ancestry_error"); }
                }
                if (!reviewedOnly)
                    return new(null, "target_local_ahead", Detail: TargetAheadDetail(
                        coordinates.TargetFullRef, localTarget, remote.Sha, destination.RemoteName));
            }
        }

        string worktreePath;
        string? gitDirectory;
        if (coordinates.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
        {
            if (coordinates.TaskRefWorkspaceBindingId is null) return new(null, "ref_only_binding_required");
            worktreePath = coordinates.WorktreePath;
            gitDirectory = null;
        }
        else if (WindowsSlotCheckout.IsReleased(coordinates.WorktreePath))
        {
            // CARD-2140 S3a: a direct slot task lands from its branch; it has no source checkout to read.
            worktreePath = coordinates.WorktreePath;
            gitDirectory = null;
        }
        else if (Directory.Exists(coordinates.WorktreePath))
        {
            worktreePath = await git.CanonicalDirectoryAsync(coordinates.WorktreePath, ct);
            var admin = await git.RunAsync(worktreePath, ["rev-parse", "--absolute-git-dir"], ct);
            if (!admin.Succeeded || admin.Output.Trim().Length == 0)
                return new(null, "source_git_directory_unreadable", LandFailureDiagnostic.FromCommand(["rev-parse", "--absolute-git-dir"], admin.ExitCode));
            gitDirectory = await git.CanonicalDirectoryAsync(admin.Output.Trim(), ct);
        }
        else
        {
            // Cleanup compares the git directory only while the worktree directory exists.
            worktreePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(coordinates.WorktreePath));
            gitDirectory = Path.Combine(common, "worktrees", Path.GetFileName(worktreePath));
        }

        // CARD-1485: the approval is one tuple. Only an identical ordinary approval (same reviewed SHA and the same
        // Review evidence, including none) keeps the predecessor's original request; any other replacement binds
        // this request's evidence and identity together, never an obsolete Review a superseded request carried.
        var sameApproval = request.RecoveryMode == LandRecoveryMode.None
            && previous is { RecoveryMode: LandRecoveryMode.None, OriginalSourceSha: { } prev } && prev == expected
            && previous.ReviewEvidenceId == request.ReviewEvidenceId;
        var op = new AgentTaskLanding
        {
            Id = id, TaskId = task.Id, SchemaVersion = 3, Phase = LandPhase.Inspected,
            CreatedAt = now, UpdatedAt = now, RepositoryPath = coordinates.RepositoryPath,
            WorktreePath = worktreePath, CommonDirectory = common, GitDirectory = gitDirectory,
            SourceDesktopWorkspaceKind = coordinates.DesktopWorkspaceKind,
            SourceTaskRefWorkspaceBindingId = coordinates.TaskRefWorkspaceBindingId,
            SourceFullRef = coordinates.SourceFullRef, SourceLocalSha = local.Sha,
            OriginalSourceSha = expected, ReviewedSourceSha = expected,
            PreparationInputSha = derivation ? previous!.RebasedSourceSha : expected,
            PreviousPreparationOperationId = derivation ? previous!.Id : null,
            ApprovalLandRequestId = sameApproval ? previous!.ApprovalLandRequestId ?? request.Id : request.Id,
            ReviewEvidenceId = request.ReviewEvidenceId,
            RecoveryMode = request.RecoveryMode,
            RecoveryOwnerStatus = request.RecoveryOwnerStatus,
            RecoverySourceTaskId = request.RecoverySourceTaskId,
            RecoverySourceFullRef = request.RecoverySourceFullRef,
            RecoveryStartBaseSha = request.RecoveryStartBaseSha,
            RecoveryLocalBeforeSha = request.RecoveryLocalBeforeSha,
            RecoveryOwnerRemoteBeforeSha = request.RecoveryOwnerRemoteBeforeSha,
            RecoveryOwnerRemoteAfterSha = request.RecoveryOwnerRemoteAfterSha,
            RecoveryRelationship = request.RecoveryRelationship,
            RecoveryPatchesContained = request.RecoveryPatchesContained,
            RecoveryUncontainedPatches = request.RecoveryUncontainedPatches,
            SupersedesRequestId = request.SupersedesRequestId,
            ApprovalKind = request.ApprovalKind,
            ApprovedAt = request.ApprovedAt ?? request.RequestedAt,
            SourceRemoteSha = request.RemoteSourceSha, SourceRemoteRef = request.RemoteSourceRef,
            SourceRemoteFingerprint = request.RemoteSourceFingerprint,
            SourceRemoteObservedAt = request.SourceObservedAt,
            TargetFullRef = coordinates.TargetFullRef, TargetBeforeSha = remote.Sha, RemoteBeforeSha = remote.Sha,
            LocalTargetBeforeSha = localTarget,
            RemoteName = destination.RemoteName, DestinationFullRef = destination.FullRef,
            RemoteFingerprint = destination.Fingerprint, VerificationFilter = request.VerifyFilter ?? task.LandVerifyFilter,
            LandWorktreePath = workspace.PathFor(common),
            TargetCheckoutRecorded = false, TargetCheckoutPath = null,
            RecoveryRefPrefix = prefix,
        };
        return new(op, null);
    }

    /// <summary>The reason code stays <c>target_local_ahead</c>. This sentence is the event detail only.</summary>
    private static string TargetAheadDetail(string targetRef, string local, string remote, string remoteName) =>
        $"local `{targetRef}` `{local}` is ahead of `{remoteName}` `{remote}`; in the main checkout run "
        + "`git fetch origin && git reset --hard origin/master` (after committing or stashing any operator work), "
        + "then run `land` again; rebasing a fetched origin carries the stray commit forward (CARD-0711 request 524311c6)";

    internal static bool IsLegacyDerivation(AgentTaskLanding? previous, string local, string expected) =>
        previous is { SchemaVersion: 2, Active: true, RebasedSourceSha: { } prepared }
        && prepared == local && prepared != expected && previous.OriginalSourceSha == expected;

    /// <summary>One <c>show-ref</c>; on failure a second one tells absence (exit 2) from an error.</summary>
    public static async Task<(string? Sha, string? Reason)> ReadBranchAsync(ILandingGit git, string repository,
        string fullRef, CancellationToken ct)
    {
        var read = await git.RunAsync(repository, ["show-ref", "--verify", "--hash", fullRef], ct);
        var sha = read.Output.Trim();
        if (read.Succeeded && GitObjectId.IsFull(sha)) return (sha, null);
        var exists = await git.RunAsync(repository, ["show-ref", "--exists", fullRef], ct);
        return (null, exists.ExitCode == 2 ? "source_ref_missing" : "source_ref_error");
    }
}
