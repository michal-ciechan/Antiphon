using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Reads and revision-checked writes for blocked task publication debt.</summary>
public interface IBlockedTaskSyncRecoveryStore
{
    bool HasPendingChanges { get; }

    Task<List<Guid>> ListDueIdsAsync(DateTime now, CancellationToken ct);
    Task<AgentTaskPark?> FindParkAsync(Guid id, CancellationToken ct);
    Task<AgentTaskPark> ReadParkAsync(Guid id, CancellationToken ct);
    Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct);
    Task<int> PaceAsync(Guid id, long revision, int paced, DateTime next, string refusal, DateTime due, CancellationToken ct);
    Task<int> HoldAsync(Guid id, long revision, string refusal, DateTime due, CancellationToken ct);
    Task<int> ClaimAsync(Guid id, long revision, int attempts, DateTime next, DateTime due, CancellationToken ct);
    Task<int> RecordResultAsync(AgentTaskPark park, AgentTaskParkSyncState state, string reason, bool ready, DateTime now, CancellationToken ct);
}
