namespace Antiphon.Server.Application.Interfaces;

/// <summary>An exact caller input's recipient session and body.</summary>
public sealed record AgentTaskInputRow(Guid? AgentSessionId, string? InputBody);

/// <summary>
/// CARD-1729 Phase 9, round (d): the event-backed input read behind <c>AgentTaskInputService</c>.
/// </summary>
public interface IAgentTaskInputStore
{
    /// <summary>
    /// The task's Refined or Replied event with an input body, untracked and projected in SQL, or null.
    /// </summary>
    Task<AgentTaskInputRow?> FindInputAsync(Guid taskId, Guid eventId, CancellationToken ct);
}
