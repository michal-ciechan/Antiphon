using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IWorkspaceSlotReleaseStore
{
    Task<List<AgentTask>> ListOwedAsync(CancellationToken ct);
    Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct);
    Task<AgentTaskStatus?> ReadStatusAsync(Guid taskId, CancellationToken ct);
    Task<SlotReleaseHistory?> ReadHistoryAsync(AgentTask task, CancellationToken ct);
    Task<bool> HasWarningAsync(Guid taskId, string prefix, CancellationToken ct);
    Task<bool> SessionHoldsSeatAsync(Guid sessionId, CancellationToken ct);
    /// <summary>All open episodes across attempts, read without tracking.</summary>
    Task<List<AgentTaskSyncDebt>> ListOpenDebtsAsync(Guid taskId, CancellationToken ct);
    Task<bool> HasFollowUpAsync(Guid taskId, AgentTaskStatus[] statuses, CancellationToken ct);
    void AddEvent(AgentTaskEvent taskEvent);
    /// <summary>
    /// CARD-2140 S3a D-1. One conditional update: stamps the release of <paramref name="task"/>'s slot only while the row is
    /// still finished on the same attempt, runner, slot and generation and not yet released. Clears the remote path and,
    /// with <paramref name="retiredPath"/>, retires <see cref="AgentTask.WorktreePath"/>. Returns whether it stamped.
    /// </summary>
    Task<bool> StampReleasedAsync(AgentTask task, DateTime at, string? retiredPath, CancellationToken ct);
}

/// <summary>The current lease's durable warning key and its bounded refusal history.</summary>
public sealed record SlotReleaseHistory(string Key, int Refusals, bool Stuck, string? RunnerStoreId, Guid? PreparationId,
    bool HasLeaseEvent)
{
    public const int RefusalLimit = 3;
}
