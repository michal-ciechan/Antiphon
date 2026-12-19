using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the counts, id reads, row locks and set-based statements behind <c>ProjectCascade</c>,
/// each the same statement it ran before, in the order the cascade asks for them. Every statement runs in the caller's
/// transaction; nothing here saves tracked changes.
/// </summary>
public interface IProjectCascadeStore
{
    /// <summary>The project's boards, cards, open cards, Running or Starting card sessions, pinned agents and workflows.</summary>
    Task<ProjectImpactCounts> MeasureAsync(Guid projectId, CancellationToken ct);

    /// <summary>The ids of the boards' cards.</summary>
    Task<List<Guid>> ReadCardIdsAsync(IReadOnlyList<Guid> boardIds, CancellationToken ct);

    /// <summary>
    /// The expectation nudges audited on the cards' comments, untracked, locked <c>FOR UPDATE OF</c> the nudge rows (the
    /// caller's transaction keeps the locks).
    /// </summary>
    Task<List<ExpectationNudge>> LockAuditNudgesAsync(List<Guid> cardIds, CancellationToken ct);

    /// <summary>The sessions' start times (their generations), untracked.</summary>
    Task<Dictionary<Guid, DateTime>> ReadSessionGenerationsAsync(Guid[] sessionIds, CancellationToken ct);

    /// <summary>The ids of the cards' workflow runs.</summary>
    Task<List<Guid>> ReadRunIdsAsync(List<Guid> cardIds, CancellationToken ct);

    /// <summary>The ids of the cards' run attempts.</summary>
    Task<List<Guid>> ReadAttemptIdsAsync(List<Guid> cardIds, CancellationToken ct);

    /// <summary>Nulls the cards' owner session, worktree, assigned agent, queue position and active run.</summary>
    Task DetachCardsAsync(List<Guid> cardIds, CancellationToken ct);

    /// <summary>Nulls the runs' current stage.</summary>
    Task ClearRunStagesAsync(List<Guid> runIds, CancellationToken ct);

    /// <summary>Unpins the agents pinned to one of the boards or cards (agents are never deleted).</summary>
    Task UnpinAgentsAsync(IReadOnlyList<Guid> boardIds, List<Guid> cardIds, CancellationToken ct);

    /// <summary>
    /// Deletes the handoff actions (and their observations), the evidence corrections and the completion acceptances
    /// (and their receipts) scoped to the cards or boards, leaf-first.
    /// </summary>
    Task DeleteBoardPipelineEvidenceAsync(IReadOnlyList<Guid> boardIds, List<Guid> cardIds, CancellationToken ct);

    /// <summary>
    /// Deletes the cards' workflow stages and runs, token usage and attempts, retry schedules, external issue refs and
    /// worktree-cleanup endpoints, targets and generations, leaf-first.
    /// </summary>
    Task DeleteCardLeavesAsync(List<Guid> cardIds, List<Guid> runIds, List<Guid> attemptIds, CancellationToken ct);

    /// <summary>
    /// Deletes the expectation nudges audited on the cards' comments and returns the deleted rows (DELETE ... RETURNING,
    /// under the delete's row locks), untracked.
    /// </summary>
    Task<List<ExpectationNudge>> DeleteAuditNudgesAsync(List<Guid> cardIds, CancellationToken ct);

    /// <summary>Deletes the card sessions' decision questions, the card sessions, the cards' worktrees and the cards.</summary>
    Task DeleteCardSessionsAndCardsAsync(List<Guid> cardIds, CancellationToken ct);

    /// <summary>Deletes the boards' workflow definitions, columns and the boards.</summary>
    Task DeleteBoardRowsAsync(IReadOnlyList<Guid> boardIds, CancellationToken ct);

    /// <summary>
    /// CARD-2315: revokes every live capability scoped to one of the boards (a conditional UPDATE on
    /// <c>"RevokedAt" IS NULL</c>, stamped <paramref name="now"/>), appends one Revoked event per revoked row with
    /// reason <c>board-deleted</c>, then detaches the board only from revoked rows. A live grant issued meanwhile keeps
    /// its board and makes the Restrict foreign key refuse the board delete. Returns the number revoked.
    /// </summary>
    Task<int> RevokeBoardCapabilitiesAsync(IReadOnlyList<Guid> boardIds, DateTime now, CancellationToken ct);

    /// <summary>
    /// CARD-2315: <see cref="RevokeBoardCapabilitiesAsync"/> for the capabilities scoped to the project, with reason
    /// <c>project-deleted</c>.
    /// </summary>
    Task<int> RevokeProjectCapabilitiesAsync(Guid projectId, DateTime now, CancellationToken ct);

    /// <summary>Deletes the project-scoped handoff actions, evidence corrections and completion acceptances, leaf-first.</summary>
    Task DeleteProjectPipelineEvidenceAsync(Guid projectId, CancellationToken ct);
}
