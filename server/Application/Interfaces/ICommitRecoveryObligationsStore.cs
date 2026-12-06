using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the event reads behind <c>CommitRecoveryObligations</c>, on the caller's context.
/// </summary>
public interface ICommitRecoveryObligationsStore
{
    /// <summary>
    /// The task's Committed, CommitRecoveryStarted, CommitRecoveryNotNeeded and CommitRecoveryAbandoned events,
    /// untracked, unordered.
    /// </summary>
    Task<List<AgentTaskEvent>> ListRelevantEventsAsync(Guid taskId, CancellationToken ct);

    /// <summary>
    /// The same four event types for every task in <paramref name="taskIds"/> in one query, untracked, unordered, tagged
    /// <c>CommitRecoveryObligations.LoadUnresolved</c>.
    /// </summary>
    Task<List<AgentTaskEvent>> ListRelevantEventsAsync(Guid[] taskIds, CancellationToken ct);

    /// <summary>
    /// The task's CommitRecoveryStarted and CommitRecoveryAbandoned events, untracked, unordered, tagged
    /// <c>CommitRecoveryObligations.LoadAbandonedForSavedFailure</c>.
    /// </summary>
    Task<List<AgentTaskEvent>> ListStartsAndAbandonmentsAsync(Guid taskId, CancellationToken ct);
}
