using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Deleting a board is really deleting a subtree — columns, cards, and everything hanging off the
/// cards (sessions, run attempts, worktrees, workflow runs). The database will not do it for us:
/// <c>Card -&gt; BoardColumn</c> is Restrict, so a DB-level cascade from <c>Boards</c> can delete a
/// column while a card still points at it, and <c>Board -&gt; Project</c> is Restrict too, which is
/// what made <c>DELETE /api/projects/{id}</c> answer 500 (GitHub issue #2).
///
/// So the order is explicit here, once, and both <see cref="ProjectService"/> and
/// <see cref="BoardService"/> go through it.
///
/// <para>CARD-1729 Phase 9: each statement is an <see cref="IProjectCascadeStore"/> call, made in the same order
/// and under the same conditions, all in the caller's transaction; the expectation-hold refusal stays here.</para>
/// </summary>
public static class ProjectCascade
{
    /// <summary>
    /// Counts what deleting <paramref name="projectId"/> would destroy or detach. Read-only —
    /// this is what the confirmation dialog shows before anything happens.
    /// </summary>
    public static Task<ProjectImpactCounts> MeasureAsync(
        IProjectCascadeStore store, Guid projectId, CancellationToken ct) =>
        store.MeasureAsync(projectId, ct);

    /// <summary>
    /// Deletes the given boards and everything beneath them, leaf-first. Agents are detached, not
    /// deleted. The caller owns the transaction — every step here is a separate statement — and
    /// the session-state fence around this call and that commit. Returns how many live capabilities the board
    /// delete revoked (CARD-2633: the caller logs it after its commit).
    /// </summary>
    public static async Task<int> DeleteBoardsAsync(
        IProjectCascadeStore store, IReadOnlyList<Guid> boardIds, DateTime now, CancellationToken ct)
    {
        if (boardIds.Count == 0)
            return 0;

        var cardIds = await store.ReadCardIdsAsync(boardIds, ct);
        // The audit can live here while its destination session survives elsewhere. Removing
        // a holding nudge would release that session's composer without an audited release.
        // Lock the existing rows, including None, against delivery claims. Concurrent inserts
        // are checked separately through DELETE RETURNING below. The caller retains the locks.
        var nudges = await store.LockAuditNudgesAsync(cardIds, ct);
        await RefuseCurrentGenerationHoldsAsync(store, nudges, ct);
        var runIds = await store.ReadRunIdsAsync(cardIds, ct);
        var attemptIds = await store.ReadAttemptIdsAsync(cardIds, ct);

        // Break the cycles first: a card points at the session/worktree/run that points back at it,
        // so nothing can be deleted until these are nulled.
        if (cardIds.Count > 0)
            await store.DetachCardsAsync(cardIds, ct);

        if (runIds.Count > 0)
            await store.ClearRunStagesAsync(runIds, ct);

        // Agents outlive their board — unpin, never delete.
        await store.UnpinAgentsAsync(boardIds, cardIds, ct);

        await store.DeleteBoardPipelineEvidenceAsync(boardIds, cardIds, ct);

        if (cardIds.Count > 0)
        {
            await store.DeleteCardLeavesAsync(cardIds, runIds, attemptIds, ct);
            // A raced hold throws and rolls this transaction back; other connections still see
            // the committed hold until that rollback completes.
            var deletedNudges = await store.DeleteAuditNudgesAsync(cardIds, ct);
            await RefuseCurrentGenerationHoldsAsync(store, deletedNudges, ct);
            await store.DeleteCardSessionsAndCardsAsync(cardIds, ct);
        }

        // CARD-2315: a grant scoped to a deleted board would otherwise read as unrestricted. Revoke it (audited) and
        // detach only revoked rows; the Restrict FK refuses the board delete if a live grant still points at it.
        var revoked = await store.RevokeBoardCapabilitiesAsync(boardIds, now, ct);
        await store.DeleteBoardRowsAsync(boardIds, ct);
        return revoked;
    }

    /// <summary>
    /// Removes evidence that can belong to a project without a board or card. Call only when
    /// the project itself is being deleted, inside the same transaction as the board cascade. Returns how many live
    /// capabilities the project delete revoked.
    /// </summary>
    public static async Task<int> DeleteProjectEvidenceAsync(IProjectCascadeStore store, Guid projectId, DateTime now, CancellationToken ct)
    {
        // CARD-2315: both project-delete sites come through here; revoke the project's live grants first.
        var revoked = await store.RevokeProjectCapabilitiesAsync(projectId, now, ct);
        await store.DeleteProjectPipelineEvidenceAsync(projectId, ct);
        return revoked;
    }

    private static async Task RefuseCurrentGenerationHoldsAsync(
        IProjectCascadeStore store, IReadOnlyList<ExpectationNudge> nudges, CancellationToken ct)
    {
        var sessionIds = nudges.Where(n => n.DestinationSessionId.HasValue)
            .Select(n => n.DestinationSessionId!.Value).Distinct().ToArray();
        if (sessionIds.Length == 0)
            return;
        var generations = await store.ReadSessionGenerationsAsync(sessionIds, ct);
        var holding = ExpectationHoldAudit.HoldingInCurrentGenerations(nudges, generations);
        if (holding.Count == 0)
            return;
        var sessions = holding.Select(n => n.DestinationSessionId!.Value).Distinct().Order();
        throw new ConflictException(
            "Deletion is blocked by current-generation expectation-watchdog composer holds. "
            + string.Join(" ", sessions.Select(ExpectationHoldAudit.ReleaseHint)),
            "project_delete_blocked_by_expectation_hold");
    }
}

/// <summary>Raw counts behind a deletion-impact report.</summary>
