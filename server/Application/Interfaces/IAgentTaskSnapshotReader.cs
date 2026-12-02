using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: an untracked snapshot of one task row (<c>ReviewEvidenceBindingService</c> reads review
/// subjects through it). Changing the snapshot changes nothing stored.
/// </summary>
public interface IAgentTaskSnapshotReader
{
    /// <summary>The task with <paramref name="taskId"/>, or null.</summary>
    Task<AgentTask?> FindAsync(Guid taskId, CancellationToken ct);
}
