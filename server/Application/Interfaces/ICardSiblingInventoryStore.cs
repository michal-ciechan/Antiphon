using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>CardSiblingInventory</c>, on the caller's context. Every read is
/// untracked. "Siblings" are the other worktree tasks of <c>cardId</c> with a branch (only Succeeded or Blocked ones when
/// <c>warningsOnly</c>), the query the inventory built.
/// </summary>
public interface ICardSiblingInventoryStore
{
    /// <summary>
    /// The siblings whose current land request is pending and Queued, Held or Running, with that request, ordered by task
    /// id, at most <paramref name="take"/>. This join does not depend on the sampled rows.
    /// </summary>
    Task<List<CardSiblingPendingRow>> ListPendingAsync(Guid taskId, Guid? cardId, bool warningsOnly, int take,
        CancellationToken ct);

    /// <summary>The original source sha of each landing operation among <paramref name="operationIds"/>.</summary>
    Task<Dictionary<Guid, string>> MapOriginalSourceShasAsync(Guid[] operationIds, CancellationToken ct);

    /// <summary>The siblings ordered by id, at most <paramref name="take"/>.</summary>
    Task<List<AgentTask>> ListSiblingsAsync(Guid taskId, Guid? cardId, bool warningsOnly, int take, CancellationToken ct);

    /// <summary>The land requests among <paramref name="requestIds"/>, by id.</summary>
    Task<Dictionary<Guid, AgentTaskLandRequest>> MapRequestsAsync(Guid[] requestIds, CancellationToken ct);

    /// <summary>The distinct tasks among <paramref name="taskIds"/> with a Landed or LandedWithResidue event.</summary>
    Task<List<Guid>> ListLandedAsync(Guid[] taskIds, CancellationToken ct);

    /// <summary>The sync debts of <paramref name="taskIds"/> that are not Ready.</summary>
    Task<List<AgentTaskSyncDebt>> ListUnpaidSyncDebtsAsync(Guid[] taskIds, CancellationToken ct);
}

/// <summary>A sibling task and its pending land request.</summary>
public sealed record CardSiblingPendingRow(AgentTask Task, AgentTaskLandRequest Request);
