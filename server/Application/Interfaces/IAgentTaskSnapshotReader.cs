using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: an untracked snapshot of one task row (<c>ReviewEvidenceBindingService</c> reads review
/// subjects through it, <c>RepositoryMaintenanceService</c> the tasks behind swept refs). Changing the snapshot changes nothing stored.
/// </summary>
public interface IAgentTaskSnapshotReader
{
    /// <summary>The task with <paramref name="taskId"/>, or null.</summary>
    Task<AgentTask?> FindAsync(Guid taskId, CancellationToken ct);

    /// <summary>The tasks among <paramref name="taskIds"/> that exist, in no particular order.</summary>
    Task<IReadOnlyList<AgentTask>> ListAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken ct);
}
