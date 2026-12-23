using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the persistence behind <c>WorktreeResidueSweepService</c>. The run passed to
/// <see cref="AddRun"/>, the cursors returned by <see cref="LoadCursorsAsync"/> and every staged cursor and candidate
/// stay tracked after a save: the service keeps editing the run and cursors, and the next
/// <see cref="IUnitOfWork.SaveAsync"/> (or a collaborator's save on the same unit of work) commits them.
/// </summary>
public interface IWorktreeResidueSweepStore
{
    Task<IReadOnlyDictionary<Guid, ResidueCard>> LoadCardsAsync(Guid[] cardIds, CancellationToken ct);
    Task<CardWorktreeCleanupEndpoint> ReadEndpointAsync(Guid id, CancellationToken ct);
    Task<List<CardWorktreeCleanupEndpoint>> LoadEndpointsAsync(Guid[] taskIds, CancellationToken ct);

    /// <summary>Tracked endpoint visits interrupted between admission and recording their command.</summary>
    Task<List<WorktreeResidueRunCandidate>> LoadInterruptedVisitsAsync(Guid[] taskIds, CancellationToken ct);

    /// <summary>Lock the persisted run until commit and refresh its debit even in a reused scope.</summary>
    Task<WorktreeResidueRun> LockRunAsync(Guid id, CancellationToken ct);
    Task<bool> HasAdmissionAsync(Guid runId, string key, CancellationToken ct);
    Task EnsureCursorsAsync(string[] keys, CancellationToken ct);

    void AddRun(WorktreeResidueRun run);

    /// <summary>Tasks with a worktree path or branch, untracked.</summary>
    Task<List<AgentTask>> LoadWorktreeTasksAsync(CancellationToken ct);

    /// <summary>The legacy sweep's task snapshots (tasks with a worktree path or branch, with their event types).</summary>
    Task<List<WorktreeResidueTaskSnapshot>> LoadTaskSnapshotsAsync(CancellationToken ct);

    /// <summary>
    /// Active landings whose cleanup is neither complete nor abandoned and whose publication landed or was already
    /// present, untracked.
    /// </summary>
    Task<List<AgentTaskLanding>> LoadCleanupLandingsAsync(CancellationToken ct);

    /// <summary>Per landing operation, how many earlier candidate rows carry <paramref name="queuedOutcome"/>.</summary>
    Task<Dictionary<Guid, int>> CountQueuedRetriesAsync(
        IReadOnlyList<Guid> landingIds, string queuedOutcome, CancellationToken ct);

    /// <summary>Active worktree retirements, untracked.</summary>
    Task<List<TaskWorktreeRetirement>> LoadActiveRetirementsAsync(CancellationToken ct);

    /// <summary>The stored cursors with these candidate keys, tracked.</summary>
    Task<List<WorktreeResidueCandidateCursor>> LoadCursorsAsync(IReadOnlyList<string> keys, CancellationToken ct);

    void AddCursor(WorktreeResidueCandidateCursor cursor);

    void AddCandidate(WorktreeResidueRunCandidate candidate);

    /// <summary>The first <paramref name="take"/> candidate rows of a run, by evaluation time then id, untracked.</summary>
    Task<List<WorktreeResidueRunCandidate>> LoadRunPageAsync(Guid runId, int take, CancellationToken ct);
}

public sealed record ResidueCard(Guid Id, Guid BoardId, Guid ProjectId, CardStatus Status, Guid? DoneRevisionId);
