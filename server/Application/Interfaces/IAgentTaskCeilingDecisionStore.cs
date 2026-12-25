using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the persistence behind <c>AgentTaskReplyService.AnswerCeilingAsync</c> (a caller's or the
/// operator's decision on a held ceiling, CARD-2149). The service resolves it from the decision's own scope, so it shares that
/// scope's context with the queue and task services the decision also uses.
/// </summary>
public interface IAgentTaskCeilingDecisionStore
{
    ITaskDeadlineStore Deadlines { get; }

    /// <summary>The task <paramref name="taskId"/>, tracked (single or default).</summary>
    Task<AgentTask?> TrackedTaskAsync(Guid taskId, CancellationToken ct);

    /// <summary>Reloads <paramref name="task"/> from the database (its tracked entry).</summary>
    Task ReloadAsync(AgentTask task, CancellationToken ct);

    /// <summary>Whether the session <paramref name="sessionId"/> is still Running, not ended, on launch <paramref name="generation"/>.</summary>
    Task<bool> RunningGenerationExistsAsync(Guid sessionId, DateTime generation, CancellationToken ct);

    void AddTaskEvent(AgentTaskEvent taskEvent);

    /// <summary>
    /// Saves the context's changes under the runtime action fence of (<paramref name="taskId"/>, <paramref name="attempt"/>,
    /// <paramref name="sessionId"/>, <paramref name="generation"/>), then clears the fence. False on a concurrency conflict.
    /// </summary>
    Task<bool> TrySaveFencedAsync(Guid taskId, int attempt, Guid sessionId, DateTime generation, CancellationToken ct);

    /// <summary>Every task of <paramref name="task"/>'s root, untracked.</summary>
    Task<List<AgentTask>> FamilyAsync(AgentTask task, CancellationToken ct);
}
