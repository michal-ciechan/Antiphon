using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>One creation the residue sweep looked at. <see cref="Removal"/> is set only when a removal was tried.</summary>
public sealed record UnclaimedCreationResult(Guid CreationId, Guid? TaskId, WorktreeResidueCandidateOutcome Outcome,
    string Reason, WorktreeRemoval? Removal = null);

/// <summary>
/// CARD-2829: a folder or branch whose creation was cut off belongs to no recorded worktree, so neither the retirement
/// nor the publication lane sees it. Its creation record says who made it and at which commit. This only asks: the
/// evidence decides whether anyone can still claim it, and the guarded removal whether it holds anything.
/// </summary>
public sealed class UnclaimedWorktreeCreationCleanup(IWorktreeManager worktrees, IWorktreeRemovalEvidence evidence,
    IRepositoryMutationLease leases, ILandingGit git, IOptions<GitSettings> settings,
    IOptions<WorktreeResidueSettings> residue, TimeProvider clock, ILogger<UnclaimedWorktreeCreationCleanup> logger)
{
    public const string Removable = "creation_unclaimed";

    /// <summary>Null when no creation record describes this path; it then stays as unknown as it was.</summary>
    public async Task<UnclaimedCreationResult?> EvaluateAsync(string path, CancellationToken ct)
    {
        if (await worktrees.ReadCreationAsync(path, ct) is not { } creation) return null;
        var verdict = await evidence.ReadUnclaimedCreationAsync(creation, ct);
        return new(creation.CreationId, verdict.TaskId, WorktreeResidueCandidateOutcome.Held, verdict.Reason ?? Removable);
    }

    /// <summary>Removes one creation that <see cref="EvaluateAsync"/> found removable.</summary>
    public async Task<UnclaimedCreationResult> RemoveAsync(string path, UnclaimedCreationResult found, CancellationToken ct)
    {
        if (found.TaskId is not Guid taskId || await worktrees.ReadCreationAsync(path, ct) is not { } creation
            || creation.CreationId != found.CreationId)
            return found with { Reason = "creation_record_changed" };
        var started = false;
        try
        {
            // The lease is what every creation in this repository holds until its folder is complete, in any server,
            // and what a git that outlived its server keeps from being given out.
            await using var lease = await leases.TryAcquireAsync(creation.RepositoryPath,
                new RepositoryLeaseOwnerTag(taskId, RepositoryLeasePurposes.WorktreeRetirement), ct);
            if (lease is null) return found with { Outcome = WorktreeResidueCandidateOutcome.Deferred, Reason = "repository_busy" };
            var common = await git.CommonDirectoryAsync(creation.RepositoryPath, ct);
            var target = "refs/heads/" + (string.IsNullOrWhiteSpace(settings.Value.DefaultBranch) ? "master" : settings.Value.DefaultBranch);
            var request = new WorktreeRemovalRequest(WorktreeRemovalPurpose.UnclaimedCreation,
                new LandSourceCoordinates(taskId, creation.RepositoryPath, creation.WorktreePath, "refs/heads/" + creation.Branch, target),
                common, creation.GitDirectory ?? Path.Combine(common, "worktrees", Path.GetFileName(creation.WorktreePath)),
                creation.StartSha, creation.StartSha, null, lease,
                LiveAuthorization: async token => (await evidence.ReadUnclaimedCreationAsync(creation, token)).Reason,
                SalvageScope: taskId.ToString("D"), CreationId: creation.CreationId,
                RegistrationSettledBefore: clock.GetUtcNow().AddMinutes(-residue.Value.MinSettledMinutes));
            var folder = Path.Exists(creation.WorktreePath);
            started = true;
            var removal = await worktrees.TryRemoveAsync(request, ct);
            var outcome = removal.IsClean ? WorktreeResidueCandidateOutcome.Removed
                // Without a folder from the start, "gone" is not something this removal did.
                : folder && removal.DirectoryGone || removal.BranchDeleted ? WorktreeResidueCandidateOutcome.Partial
                : WorktreeResidueCandidateOutcome.Refused;
            logger.LogInformation("Unclaimed worktree creation {CreationId} of task {TaskId} at {Path}: {Outcome} {Reason} {Detail}",
                creation.CreationId, taskId, creation.WorktreePath, outcome, removal.Residue, removal.Detail);
            return found with { Outcome = outcome, Reason = removal.Residue ?? "removed", Removal = removal };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Unclaimed worktree creation {CreationId} at {Path} was not removed", creation.CreationId, creation.WorktreePath);
            return found with { Outcome = WorktreeResidueCandidateOutcome.Refused, Reason = started ? "creation_removal_failed" : "creation_check_failed" };
        }
    }
}
