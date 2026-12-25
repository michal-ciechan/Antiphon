using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>Named, append-only recovery from the retained successful report; never runs settlement or delivery.</summary>
public sealed class ReviewEvidenceRecoveryService(
    IReviewEvidenceRecoveryStore store, IUnitOfWork unitOfWork, IRowLocks rowLocks,
    ReviewEvidenceBindingService binding, ITaskProgressGit git,
    TimeProvider clock, LandDeliveryBoundary boundary)
{
    private sealed record Identity(Guid Token, AgentTaskStatus Status, string? Result, Guid? FollowUp,
        Guid? Card, Guid? Project, string? Repository, string? Branch, string? Baseline, string? Sync,
        string? Runner, int? Profile, VerificationRound? Round, AgentTaskRole Role,
        OrchestrationStage? Stage, WorkspaceMode Workspace, DateTime? CompletedAt)
    {
        public static Identity Of(AgentTask t) => new(t.ConcurrencyToken, t.Status, t.Result,
            t.FollowUpOfTaskId, t.CardId, t.ProjectId, t.RepoPath, t.WorktreeBranch, t.ProgressBaselineJson,
            t.CompletionProgressEvidenceJson, t.RunnerId, t.VerificationProfileVersion, t.VerificationRound,
            t.Role, t.Stage, t.Workspace, t.CompletedAt);
    }

    public async Task<ReviewEvidenceRecoveryResponse> RebindAsync(
        Guid reviewId, ReviewEvidenceRecoveryRequest request, string actor, CancellationToken ct)
    {
        if (request.EvidenceId == Guid.Empty || request.ExpectedReportSha256 is not { Length: 64 }
            || !request.ExpectedReportSha256.All(Uri.IsHexDigit)
            || string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 2000
            || string.IsNullOrWhiteSpace(actor) || actor.Length > 200)
            throw new ValidationException("request", "Named evidence, exact SHA-256 and a bounded audit reason are required.");
        var review = await store.FindTaskAsync(reviewId, ct)
            ?? throw new NotFoundException(nameof(AgentTask), reviewId);
        RequireEligible(review);
        var digest = ReviewEvidenceBindingService.ReportDigest(review.Result!);
        if (!digest.Equals(request.ExpectedReportSha256, StringComparison.OrdinalIgnoreCase))
            throw Refuse("report_changed");
        var old = await store.FindOutcomeAsync(request.EvidenceId, ct);
        RequirePredecessor(old, reviewId);
        var identity = Identity.Of(review);
        var existing = await MatchingSuccessorAsync(old!, digest, ct);
        if (existing is not null)
        {
            await using var repeat = await unitOfWork.BeginAsync(ct, joinExisting: false);
            await rowLocks.LockAsync<AgentTask>(reviewId, ct);
            var repeatedCurrent = await store.GetTaskAsync(reviewId, ct);
            if (Identity.Of(repeatedCurrent) != identity) throw Refuse("prepared_report_changed");
            existing = await MatchingSuccessorAsync(old!, digest, ct) ?? throw Refuse("predecessor_changed");
            await repeat.CommitAsync(ct);
            return Receipt("already-bound", reviewId, old!.Id, existing, digest);
        }

        if (!DelegationReportFormatter.TryReadFindingLine(reviewId, review.Result!, out var finding, out var findingDetail)
            || finding != StageOutcomeKind.Clean) throw Refuse("finding_not_clean");
        var sync = TaskProgressJson.TryReadEvidence(review.CompletionProgressEvidenceJson)?.RemoteSync;
        // CARD-2441. A settlement under lease contention stores Pending and mints a sync debt.
        // Pending alone stays no witness (CARD-1082); the sweep's later Ready confirmation of that
        // same settlement, at the observed tip, stands in for the confirmation settlement could not take.
        var debt = sync is { State: RemoteSettlementSyncState.Pending }
            ? await LaterConfirmationAsync(review, sync, ct) : null;
        if (debt is not null)
            sync = sync! with { State = RemoteSettlementSyncState.Synchronized, ConfirmedSha = debt.ConfirmedSha };
        // Historical sync is required even when fresh refs match. It is not a substitute for them.
        if (sync is null || sync.State is not (RemoteSettlementSyncState.Synchronized or RemoteSettlementSyncState.NoPushedProgress)
            || sync.ConfirmedSha is null || sync.MirrorDirty != false
            || sync.FullRef != ReviewEvidenceBindingService.FullRef(review.WorktreeBranch))
            throw Refuse("stored_sync_unconfirmed");
        var candidate = await binding.PrepareRepairAsync(review, finding, review.Result!, true,
            new RemoteSettlementSyncResult(sync.State, FullRef: sync.FullRef, DesktopAfterSha: sync.ConfirmedSha,
                MirrorSha: sync.MirrorSha, MirrorDirty: sync.MirrorDirty, MirrorInspection: sync.MirrorInspection), null, ct);
        if (!candidate.Bound || candidate.ReviewedSourceClean != true || candidate.Scope != VerificationScope.Full)
            throw Refuse(candidate.Warnings.FirstOrDefault() ?? "scope_not_full");
        if (!string.Equals(sync.ConfirmedSha, candidate.ReviewedSourceSha, StringComparison.OrdinalIgnoreCase))
            throw Refuse("stored_sync_sha_mismatch");
        var baseline = TaskProgressJson.TryReadBaseline(review.ProgressBaselineJson)?.Primary;
        if (baseline is null || baseline.FullRef != sync.FullRef
            || baseline.CanonicalRepository != review.RepoPath || baseline.Remote.EndpointFingerprint is not { Length: 64 } fingerprint)
            throw Refuse("review_endpoint_unavailable");
        ProgressRemoteObservation observation;
        try { observation = await git.ObserveExactRefAsync(review.RepoPath!, sync.FullRef!, fingerprint, reviewId, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw Refuse("review_ref_unavailable"); }
        if (observation.State != ProgressRemoteState.Present
            || !string.Equals(observation.Sha, candidate.ReviewedSourceSha, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(observation.EndpointFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
            throw Refuse("review_ref_mismatch");
        var sourceEvent = await SourceEventAsync(review, ct);
        if (debt is not null && debt.SettlementEventId != sourceEvent) throw Refuse("stored_sync_unconfirmed");
        var provenance = new ReviewRebindProvenance("recovery", digest, sourceEvent,
            clock.GetUtcNow().UtcDateTime, sync.ConfirmedSha.ToLowerInvariant(), candidate.ObservedSubjectSha!, actor).Serialize();
        await boundary.ReachedAsync("review-recovery-prepared", reviewId, old!.Id, ct);

        await using var transaction = await unitOfWork.BeginAsync(ct, joinExisting: false);
        await rowLocks.LockAsync<AgentTask>(reviewId, ct);
        await boundary.ReachedAsync("review-recovery-locked", reviewId, old.Id, ct);
        var current = await store.GetTaskAsync(reviewId, ct);
        if (Identity.Of(current) != identity) throw Refuse("prepared_report_changed");
        RequirePredecessor(await store.FindOutcomeAsync(old.Id, ct), reviewId);
        existing = await MatchingSuccessorAsync(old, digest, ct);
        if (existing is not null) return Receipt("already-bound", reviewId, old.Id, existing, digest);
        var subject = await store.FindTaskAsync(candidate.SubjectTaskId, ct);
        if (subject is null || subject.Workspace != WorkspaceMode.Worktree
            || subject.RepoPath != candidate.ReviewedRepositoryPath || subject.WorktreeBranch != candidate.SubjectBranch
            || subject.ProgressBaselineJson != candidate.SubjectBaseline
            || (current.ReviewSubjectTaskId is { } declared ? declared != subject.Id
                : current.FollowUpOfTaskId is { } follow ? follow != subject.Id : current.CardId is null || current.CardId != subject.CardId))
            throw Refuse("prepared_coordinates_changed");
        if (await SourceEventAsync(current, ct) != sourceEvent) throw Refuse("provenance_changed");
        var row = new StageOutcome
        {
            Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Outcome = StageOutcomeKind.Clean,
            Source = StageOutcomeSource.Orchestrator, StageTaskId = reviewId, SubjectTaskId = subject.Id,
            CardId = old.CardId, SupersedesId = old.Id, RecordedAt = clock.GetUtcNow().UtcDateTime,
            CostUsd = old.CostUsd, TokensIn = old.TokensIn, TokensOut = old.TokensOut,
            DurationSeconds = old.DurationSeconds,
            Detail = findingDetail.Length <= StageOutcome.DetailMaxLength ? findingDetail : findingDetail[..StageOutcome.DetailMaxLength],
            Ref = provenance,
            ReviewedSourceSha = candidate.ReviewedSourceSha, ReviewedSourceClean = true,
            ReviewedSourceRef = candidate.ReviewedSourceRef, ReviewedRepositoryPath = candidate.ReviewedRepositoryPath,
            VerificationProfileVersion = 1, CommissionedRound = VerificationRound.Final,
            OrdinaryScopeCompleted = VerificationScope.Full,
        };
        store.AddOutcome(row);
        await boundary.ReachedAsync("review-recovery-before-audit", reviewId, row.Id, ct);
        var audit = JsonSerializer.Serialize(new { previousEvidenceId = old.Id, reviewEvidenceId = row.Id,
            reportSha256 = digest, actor, reason = request.Reason, sourceEventId = sourceEvent,
            observedAt = row.RecordedAt, confirmedReviewSha = sync.ConfirmedSha,
            observedSubjectSha = candidate.ObservedSubjectSha, syncDebtId = debt?.Id });
        if (audit.Length > 4000) throw new ValidationException("reason", "Encoded recovery audit exceeds event capacity.");
        store.AddAudit(new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = reviewId, Type = AgentTaskEventType.FindingRecorded, At = row.RecordedAt,
            Detail = audit,
        });
        await boundary.ReachedAsync("review-recovery-before-save", reviewId, row.Id, ct);
        await unitOfWork.SaveAsync(ct);
        await boundary.ReachedAsync("review-recovery-before-commit", reviewId, row.Id, ct);
        await transaction.CommitAsync(ct);
        return Receipt("bound", reviewId, old.Id, row, digest);
    }

    internal static async Task LockTasksAsync(IRowLocks rowLocks, IEnumerable<Guid> ids, CancellationToken ct)
    {
        foreach (var id in ids.Distinct().Order())
            await rowLocks.LockAsync<AgentTask>(id, ct);
    }

    /// <summary>
    /// CARD-2441. The Ready debt of this settled attempt that confirmed exactly the tip the Pending
    /// sync observed on the Review's own ref; null otherwise. The mirror was inspected before the
    /// lease, so the stored MirrorDirty still decides cleanliness; the settlement event is matched later.
    /// Review D-1: the inspected mirror must itself have been at that observed tip. A mirror pushed at X
    /// whose re-read saw Y also stores Pending; Synchronized refuses that shape as ChangedDuringValidation,
    /// and an uninspected mirror (no tip, or an inspection refusal) is no witness either.
    /// </summary>
    private async Task<AgentTaskSyncDebt?> LaterConfirmationAsync(AgentTask review, RemoteSyncEvidence sync, CancellationToken ct)
    {
        if (sync.Attempt != review.Attempt || !GitObjectId.IsFull(sync.ObservedSha)
            || !GitObjectId.IsFull(sync.MirrorSha) || sync.MirrorInspection is not null
            || !string.Equals(sync.MirrorSha, sync.ObservedSha, StringComparison.OrdinalIgnoreCase)) return null;
        var debt = await store.FindSyncDebtAsync(review.Id, review.Attempt, ct);
        return debt is { State: AgentTaskSyncDebtState.Ready } && debt.TaskId == review.Id && debt.Attempt == review.Attempt
            && debt.FullRef == sync.FullRef
            && string.Equals(debt.SourceSha, sync.ObservedSha, StringComparison.OrdinalIgnoreCase)
            && string.Equals(debt.ConfirmedSha, debt.SourceSha, StringComparison.OrdinalIgnoreCase)
            ? debt : null;
    }

    private static void RequireEligible(AgentTask review)
    {
        if (review.Role != AgentTaskRole.Review || review.Stage != OrchestrationStage.Review
            || review.Status != AgentTaskStatus.Succeeded || review.Workspace != WorkspaceMode.Worktree
            || review.VerificationProfileVersion != 1 || review.VerificationRound != VerificationRound.Final
            || string.IsNullOrWhiteSpace(review.Result)) throw Refuse("task_ineligible");
    }
    private static void RequirePredecessor(StageOutcome? old, Guid id)
    {
        if (old is null || old.StageTaskId != id || old.Stage != OrchestrationStage.Review
            || old.Source != StageOutcomeSource.Delegate || old.ReviewedSourceSha is not null
            || old.ReviewedSourceRef is not null || old.ReviewedRepositoryPath is not null)
            throw Refuse("predecessor_ineligible");
    }
    private async Task<StageOutcome?> MatchingSuccessorAsync(StageOutcome old, string digest, CancellationToken ct)
    {
        var successors = await store.FindSuccessorsAsync(old.Id, ct);
        if (successors.Count == 0)
        {
            var active = await store.FindActiveReviewOutcomeAsync(old.StageTaskId, ct);
            if (active?.Id != old.Id) throw Refuse("predecessor_superseded");
            return null;
        }
        if (successors.Count == 1 && successors[0] is { Source: StageOutcomeSource.Orchestrator,
                Outcome: StageOutcomeKind.Clean, ReviewedSourceClean: true, OrdinaryScopeCompleted: VerificationScope.Full } next
            && ReviewRebindProvenance.TryParse(next.Ref) is { Mode: "recovery" } p && p.ReportSha256 == digest
            && !await store.HasSuccessorAsync(next.Id, ct)) return next;
        throw Refuse("predecessor_superseded");
    }
    private async Task<Guid> SourceEventAsync(AgentTask review, CancellationToken ct)
    {
        var events = await store.FindCompletionEventsAsync(review.Id, review.CompletedAt, ct);
        var snapshots = await store.FindCompletionSnapshotsAsync(review.Id, ct);
        var matches = snapshots.Select(n => TaskCompletionNotification.TryReadSnapshot(n.CompletionSnapshotJson))
            .Where(s => s is not null && s.TaskId == review.Id && s.Status == AgentTaskStatus.Succeeded
                && s.RawResult == review.Result && events.Any(e => e.Id == s.SourceEventId))
            .Select(s => s!.SourceEventId).Distinct().ToList();
        if (matches.Count == 1) return matches[0];
        if (matches.Count == 0 && events.Count == 1) return events[0].Id;
        throw Refuse("completion_provenance_unavailable");
    }
    private static ReviewEvidenceRecoveryResponse Receipt(string disposition, Guid id, Guid old, StageOutcome next, string digest) =>
        new(disposition, id, old, next.Id, digest, next.SubjectTaskId!.Value, next.ReviewedSourceSha!);
    private static ConflictException Refuse(string code) => new("Stored Review evidence recovery refused: " + code,
        "review_evidence_rebind_" + code);
}
