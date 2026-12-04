using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Application.Services;

internal static class LandApproval
{
    public enum EvidenceIdentity { Owner, RecoveryOwner, AdoptionSource }
    public const string FinalReviewRequiredCode = "final_verification_review_required";
    public const string ScopeIneligibleCode = "review_verification_scope_ineligible";

    public static string ReviewedOwnerRecoveryGuidance(Guid ownerId) =>
        $"If the original owner is Failed or Blocked, commission a Clean Final/Full Review of its current pushed tip " +
        $"with the owner {ownerId:D} as subjectTaskId, then run " +
        $"scripts/antiphon delegate land {ownerId:D} " +
        "--expected-source-sha <full-sha> --review-evidence-id <review-evidence-id> --recover-reviewed-source.";

    public static string RepairSourceOwnerRefusal(Guid ownerId) =>
        $"Repair tasks cannot be landed; commission Land on the original owner {ownerId:D}. " +
        ReviewedOwnerRecoveryGuidance(ownerId);

    /// <summary>
    /// CARD-0544 D-5 recovery gate. A pending or resumed land for a latched owner re-reads the
    /// latch and its persisted approval before any further mutation. Evidence-backed unlatched
    /// owners also recheck the approval; caller-only unlatched owners keep CARD-0488 behavior.
    /// Returns a refusal code, or null when publication may continue.
    /// </summary>
    public static async Task<(string Code, string? Detail)?> RevalidateFinalVerificationAsync(AppDbContext db, Guid ownerId,
        Guid? evidenceId, string? expectedSha, CancellationToken ct)
    {
        var owner = await db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == ownerId, ct);
        if (owner is null)
            return null;
        if (!owner.RequiresFinalVerificationReview && evidenceId is null)
            return null;
        if (evidenceId is not Guid id || !GitObjectId.IsFull(expectedSha))
            return (FinalReviewRequiredCode, null);
        try
        {
            await LoadUsableEvidenceAsync(db, id, expectedSha!, owner, ct);
            return null;
        }
        catch (ConflictException ex)
        {
            return (ex.Code ?? ScopeIneligibleCode, ex.Message);
        }
    }

    public static string? NormalizeExpectedSha(string? value, bool required)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (required)
                throw new ValidationException("expectedSourceSha", "expectedSourceSha is required for a fresh land request.",
                    "expected_source_sha_required");
            return null;
        }

        if (!GitObjectId.TryNormalize(value, out var sha))
            throw new ValidationException("expectedSourceSha",
                "expectedSourceSha must be a full 40- or 64-character object ID.", "expected_source_sha_invalid");
        return sha;
    }

    public static async Task<StageOutcome> LoadUsableEvidenceAsync(AppDbContext db, Guid evidenceId, string expectedSha,
        AgentTask subject, CancellationToken ct, EvidenceIdentity identity = EvidenceIdentity.Owner)
    {
        var row = await db.StageOutcomes.AsNoTracking().SingleOrDefaultAsync(o => o.Id == evidenceId, ct)
            ?? throw new ConflictException("Review evidence was not found.", "review_evidence_missing");
        if (row.Stage != OrchestrationStage.Review || row.Outcome != StageOutcomeKind.Clean
            || string.IsNullOrWhiteSpace(row.ReviewedSourceSha))
            throw new ConflictException("Review evidence is not a usable clean Review approval.", "review_evidence_ineligible");
        if (row.ReviewedSourceClean != true)
            throw new ConflictException("Review evidence does not assert a verified clean source.",
                "review_evidence_source_not_clean");
        // CARD-0544 D-5: an Interim Review is never approval, for any owner. A latched owner needs
        // a Review commissioned Final that completed Full scope.
        if (row.CommissionedRound == VerificationRound.Interim || row.OrdinaryScopeCompleted == VerificationScope.Interim)
            throw new ConflictException("An Interim Review cannot approve a land; commission a Final Review.",
                ScopeIneligibleCode);
        if (subject.RequiresFinalVerificationReview
            && (row.CommissionedRound != VerificationRound.Final || row.OrdinaryScopeCompleted != VerificationScope.Full))
            throw new ConflictException("This owner requires a Clean Final Review that completed Full scope.",
                ScopeIneligibleCode);
        var sourceRef = subject.WorktreeBranch is null ? null
            : subject.WorktreeBranch.StartsWith("refs/", StringComparison.Ordinal)
                ? subject.WorktreeBranch : "refs/heads/" + subject.WorktreeBranch;
        async Task<string> MismatchAsync(string issue)
        {
            var actual = row.SubjectTaskId is Guid actualId
                ? await db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == actualId, ct) : null;
            var actualName = row.SubjectTaskId is Guid id ? id.ToString("N")[..8] : "none";
            var requiredName = subject.Id.ToString("N")[..8];
            var guidance = identity == EvidenceIdentity.AdoptionSource
                ? $"--from-task {requiredName} needs evidence whose subjectTaskId is {requiredName}; commission a fresh same-card Review naming {requiredName} at {expectedSha}."
                : identity == EvidenceIdentity.RecoveryOwner
                    ? $"Commission a fresh same-card Review naming recovery owner {requiredName} at {expectedSha}, then use --recover-reviewed-source. A --repair-source task must be reviewed on its owner's ref."
                    : actual is { CardId: not null } && actual.CardId == subject.CardId
                        ? $"Land {actualName} directly, or adopt it with land {requiredName} --from-task {actualName} when its pushed tip is the reviewed SHA."
                        : $"Commission a fresh same-card Review naming landing owner {requiredName} at {expectedSha}.";
            return $"Review evidence {evidenceId:D} {issue}. Recorded subjectTaskId={actualName}, ref={row.ReviewedSourceRef ?? "none"}, SHA={row.ReviewedSourceSha}; required {identity} subjectTaskId={requiredName}, ref={sourceRef ?? "none"}, expected SHA={expectedSha}. {guidance}";
        }
        if (row.SubjectTaskId != subject.Id)
            throw new ConflictException(await MismatchAsync("subject differs"), "review_evidence_subject_mismatch");
        if (!GitObjectId.IsFull(row.ReviewedSourceSha) || row.ReviewedSourceSha != expectedSha)
            throw new ConflictException(await MismatchAsync("SHA differs"), "review_evidence_sha_mismatch");
        if (!string.Equals(row.ReviewedSourceRef, sourceRef, StringComparison.Ordinal))
            throw new ConflictException(await MismatchAsync("source ref differs"), "review_evidence_ref_mismatch");
        if (!SameRepository(row.ReviewedRepositoryPath, subject.RepoPath))
            throw new ConflictException("Review evidence repository does not match the landing owner.",
                "review_evidence_repository_mismatch");
        var superseded = await db.StageOutcomes.AsNoTracking()
            .AnyAsync(o => o.SupersedesId == row.Id, ct);
        if (superseded)
            throw new ConflictException("Review evidence has been superseded.", "review_evidence_superseded");
        await ReviewEvidenceCorrectionService.ValidateLinkAsync(new ReviewEvidenceCorrectionStore(db), row, ct);
        return row;
    }

    public static async Task<StageOutcome> LoadRecoveryEvidenceAsync(AppDbContext db, Guid evidenceId,
        string expectedSha, AgentTask source, CancellationToken ct,
        EvidenceIdentity identity = EvidenceIdentity.RecoveryOwner)
    {
        var row = await LoadUsableEvidenceAsync(db, evidenceId, expectedSha, source, ct, identity);
        if (row.CommissionedRound != VerificationRound.Final || row.OrdinaryScopeCompleted != VerificationScope.Full)
            throw new ConflictException("Recovery requires a Clean Final Review that completed Full scope.",
                ScopeIneligibleCode);
        return row;
    }

    public static bool RecoveryStatusEligible(AgentTaskStatus status) =>
        status is AgentTaskStatus.Succeeded or AgentTaskStatus.Blocked or AgentTaskStatus.Failed;

    public static bool RecoveryOwnerInUse(AgentTaskStatus status) =>
        status is AgentTaskStatus.Queued or AgentTaskStatus.Dispatched or AgentTaskStatus.Working;

    public static bool RequestStatusEligible(AgentTask task, AgentTaskLandRequest request) =>
        task.Workspace == WorkspaceMode.Worktree &&
        (request.CleanupOnly && request.RecoveryMode != LandRecoveryMode.None
            ? task.Role == AgentTaskRole.Code && request.RecoveryOwnerStatus is { } approved
                && RecoveryStatusEligible(approved) && !RecoveryOwnerInUse(task.Status)
            : request.RecoveryMode == LandRecoveryMode.None
            ? task.Status == AgentTaskStatus.Succeeded
            : task.Role == AgentTaskRole.Code && RecoveryStatusEligible(task.Status));

    private static bool SameRepository(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Equals(left, right, StringComparison.Ordinal);
        }
    }
}
