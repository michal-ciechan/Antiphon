using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the untracked reads behind <c>RunnerAlarmCoordinator</c> (scoped, on the alarm pass's
/// scope). Open task statuses are Queued, Dispatched, Working and Blocked; specialist roles are excluded as
/// <c>AgentTaskRoles.NotSpecialist</c> excludes them.
/// </summary>
public interface IRunnerAlarmStore
{
    /// <summary>
    /// Repository paths in read order: unarchived projects' local paths, then open non-specialist tasks' repo paths, then
    /// the repo paths of tasks with a pending land request. Not de-duplicated.
    /// </summary>
    Task<List<string>> ListRepositoryPathsAsync(CancellationToken ct);

    /// <summary>A queued message's status and delivery attempts; null when the row is gone.</summary>
    Task<RunnerAlarmQueuedMessage?> FindQueuedMessageAsync(Guid messageId, CancellationToken ct);

    /// <summary>The distinct sessions of the given rows that are still Pending with no delivery attempt.</summary>
    Task<List<Guid>> ListUnattemptedPendingSessionsAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken ct);

    /// <summary>The runner's open non-specialist tasks.</summary>
    Task<List<RunnerAlarmPinnedTask>> ListPinnedTasksAsync(string runnerId, CancellationToken ct);

    /// <summary>The runner's sessions that are Created, Starting, Running or Stopping.</summary>
    Task<int> CountLiveSessionsAsync(string runnerId, CancellationToken ct);
}

public sealed record RunnerAlarmQueuedMessage(QueuedMessageStatus Status, int DeliveryAttempts);

public sealed record RunnerAlarmPinnedTask(Guid Id, Guid? ParentSessionId, AgentTaskReplyTo ReplyTo);
