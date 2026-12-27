using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Land approval checks. CARD-1729 Phase 9: the evidence reads go through the caller's <see cref="ILandApprovalStore"/>
/// (callers that hold a context pass a store over it).
/// </summary>
internal static class LandApproval
{
    public enum EvidenceIdentity { Owner, RecoveryOwner, AdoptionSource }
    public const string FinalReviewRequiredCode = "final_verification_review_required";
    public const string ScopeIneligibleCode = "review_verification_scope_ineligible";

    public static string ReviewedOwnerRecoveryGuidance(Guid ownerId) =>
        "A Failed or Blocked owner can use reviewed owner recovery. You can reuse an unsuperseded Clean Final/Full Review of the exact pushed tip " +
        $"with the owner {ownerId:D} as subjectTaskId. If needed, commission one with " +
        $"--worktree --start-ref <full-sha> --review-subject {ownerId:D} or a same-card Review. Then run " +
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
    public static async Task<(string Code, string? Detail)?> RevalidateFinalVerificationAsync(ILandApprovalStore store, Guid ownerId,
        Guid? evidenceId, string? expectedSha, CancellationToken ct)
    {
        var owner = await store.FindTaskAsync(ownerId, ct);
        if (owner is null)
            return null;
        if (!owner.RequiresFinalVerificationReview && evidenceId is null)
            return null;
        if (evidenceId is not Guid id || !GitObjectId.IsFull(expectedSha))
            return (FinalReviewRequiredCode, null);
        try
        {
            await LoadUsableEvidenceAsync(store, id, expectedSha!, owner, ct);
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

    public static async Task<StageOutcome> LoadUsableEvidenceAsync(ILandApprovalStore store, Guid evidenceId, string expectedSha,
        AgentTask subject, CancellationToken ct, EvidenceIdentity identity = EvidenceIdentity.Owner)
    {
        var row = await store.FindOutcomeAsync(evidenceId, ct)
            ?? throw new ConflictException("Review evidence was not found.", "review_evidence_missing");
        if (row.Stage != OrchestrationStage.Review || row.Outcome != StageOutcomeKind.Clean
            || string.IsNullOrWhiteSpace(row.ReviewedSourceSha))
            throw new ConflictException("Review evidence is not a usable clean Review approval.", "review_evidence_ineligible");
        if (row.ReviewedSourceClean != true)
            throw new ConflictException("Review evidence does not assert a verified clean source. " +
                $"Validate the required checkpoints at {expectedSha} with a clean, verified build because parent receipts alone are insufficient.",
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
        var sourceRef = subject.WorktreeBranch is null ? null : FullRef(subject.WorktreeBranch);
        async Task<string> MismatchAsync(string issue)
        {
            var actual = row.SubjectTaskId is Guid actualId
                ? await store.FindTaskAsync(actualId, ct) : null;
            var actualName = row.SubjectTaskId is Guid id ? id.ToString("N")[..8] : "none";
            var requiredName = subject.Id.ToString("N")[..8];
            var guidance = identity == EvidenceIdentity.AdoptionSource
                ? subject.Role == AgentTaskRole.Merge
                    ? $"For --from-task {subject.Id:D}, commission a fresh same-card Final Review with --worktree --start-ref {expectedSha} naming helper {subject.Id:D} as subjectTaskId and {sourceRef} as its ref."
                    : $"--from-task {requiredName} needs evidence whose subjectTaskId is {requiredName}; commission a Review with --worktree --start-ref {expectedSha} --review-subject {subject.Id:D} (or a same-card Review) naming {requiredName}."
                : identity == EvidenceIdentity.RecoveryOwner
                    ? $"Commission a Review with --worktree --start-ref {expectedSha} --review-subject {subject.Id:D} (or a same-card Review) naming recovery owner {requiredName}, then use --recover-reviewed-source. A --repair-source task must be reviewed on its owner's ref."
                    : actual is { CardId: not null } && actual.CardId == subject.CardId
                        ? $"Land {actualName} directly, or adopt it with land {requiredName} --from-task {actualName} when its pushed tip is the reviewed SHA."
                        : $"Commission a Review with --worktree --start-ref {expectedSha} --review-subject {subject.Id:D} (or a same-card Review) naming landing owner {requiredName}.";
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
        var superseded = await store.IsSupersededAsync(row.Id, ct);
        if (superseded)
            throw new ConflictException("Review evidence has been superseded.", "review_evidence_superseded");
        await ReviewEvidenceCorrectionService.ValidateLinkAsync(store.Corrections, row, ct);
        return row;
    }

    public static async Task<StageOutcome> LoadRecoveryEvidenceAsync(ILandApprovalStore store, Guid evidenceId,
        string expectedSha, AgentTask source, CancellationToken ct,
        EvidenceIdentity identity = EvidenceIdentity.RecoveryOwner)
    {
        var row = await LoadUsableEvidenceAsync(store, evidenceId, expectedSha, source, ct, identity);
        if (row.CommissionedRound != VerificationRound.Final || row.OrdinaryScopeCompleted != VerificationScope.Full)
            throw new ConflictException("Recovery requires a Clean Final Review that completed Full scope.",
                ScopeIneligibleCode);
        return row;
    }

    public static bool IsRecoverySource(AgentTask owner, AgentTask source, LandRecoveryMode mode)
    {
        if (source.Workspace != WorkspaceMode.Worktree || source.RepairSourceTaskId is not null
            || source.SourceLandingOperationId is not null || source.WorktreeBranch is null)
            return false;
        if (mode == LandRecoveryMode.OwnerReviewedSource)
            return source.Id == owner.Id && source.Role == AgentTaskRole.Code;
        if (mode != LandRecoveryMode.AdoptReviewedSource || source.Id == owner.Id || source.CardId is null
            || source.CardId != owner.CardId || source.ProjectId != owner.ProjectId)
            return false;
        if (source.Role == AgentTaskRole.Code) return true;

        var target = FullRef(owner.MergeTargetRef ?? "master");
        var branch = FullRef(source.WorktreeBranch);
        return AgentTaskService.IsLandResolverChild(source) && source.ParentTaskId == owner.Id
            && FullRef(source.MergeTargetRef ?? "master") == target
            && owner.WorktreeBranch is not null && branch != FullRef(owner.WorktreeBranch) && branch != target
            && branch.StartsWith("refs/heads/", StringComparison.Ordinal) && branch.Length > "refs/heads/".Length;
    }

    private static string FullRef(string branch) =>
        branch.StartsWith("refs/", StringComparison.Ordinal) ? branch : "refs/heads/" + branch;

    public static bool RecoverySourceSettled(AgentTask source) => source.Role == AgentTaskRole.Merge
        ? source.Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed
        : RecoveryStatusEligible(source.Status);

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
