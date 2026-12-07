using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the read behind <c>CardSiblingInspectionQueue</c>'s workers, on the context of the scope
/// each inspection opens.
/// </summary>
public interface ICardSiblingInspectionQueueStore
{
    /// <summary>The task, untracked, or null (a single-row read).</summary>
    Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct);
}
