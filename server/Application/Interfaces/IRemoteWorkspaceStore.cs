using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the mirror-binding and slot-decision persistence behind <c>RemoteWorkspaceService</c>
/// (preparation identity, the recorded slot decision, and the returned binding). Saves go through the caller's
/// <see cref="IUnitOfWork"/> on the same context.
/// </summary>
public interface IRemoteWorkspaceStore
{
    /// <summary>The oldest preparation recorded for this task, attempt, runner and store (untracked); null when none.</summary>
    Task<TaskWorktreeMirrorBinding?> FindPreparationAsync(
        Guid taskId, int attempt, string runnerId, string runnerStoreId, CancellationToken ct);

    /// <summary>Stages a new mirror-binding row for the next save.</summary>
    void AddMirrorBinding(TaskWorktreeMirrorBinding row);

    /// <summary>The task's WorkspaceSlotDecision events whose detail names <paramref name="preparation"/>, oldest first.</summary>
    Task<List<WorkspaceSlotDecisionEvent>> ListSlotDecisionEventsAsync(Guid taskId, string preparation, CancellationToken ct);

    /// <summary>Stages a task event for the next save.</summary>
    void AddEvent(AgentTaskEvent entry);

    /// <summary>
    /// <c>SELECT "Id" FROM "AgentTasks" WHERE "Id" = @id FOR UPDATE</c>: the binding capture's task row lock, held until
    /// the transaction ends (the SQL is kept as it was; <see cref="IRowLocks"/> selects a different column).
    /// </summary>
    Task LockTaskAsync(Guid taskId, CancellationToken ct);

    /// <summary>The binding row of this preparation, tracked; null when none.</summary>
    Task<TaskWorktreeMirrorBinding?> FindBindingByPreparationAsync(Guid preparationId, CancellationToken ct);
}

public sealed record WorkspaceSlotDecisionEvent(string Detail, DateTime At);
