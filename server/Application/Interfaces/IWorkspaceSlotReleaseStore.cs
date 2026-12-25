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

    /// <summary>
    /// CARD-2140 S3b-1 (d). Claims the release of <paramref name="task"/>'s direct slot before it is sent: one conditional
    /// update that clears the remote path while the row is still finished on the same attempt, unreleased, on the same slot
    /// and generation and path. Returns whether it claimed; a task requeued since keeps its slot.
    /// </summary>
    Task<bool> ClaimDirectReleaseAsync(AgentTask task, CancellationToken ct);

    /// <summary>
    /// CARD-2140 S3b-1 (d). After the runner confirmed the release of a claimed direct slot whose task was requeued since:
    /// one conditional update returns the queued task to <paramref name="pendingPath"/>, the pending sentinel (slot coordinates
    /// cleared). Returns whether it did.
    /// </summary>
    Task<bool> RearmReleasedAsync(AgentTask task, string pendingPath, CancellationToken ct);

    /// <summary>
    /// Review 84f428f4 D-2. A requeue that raced the release stamp left the task Queued with its direct slot release stamped:
    /// one conditional update returns it to <paramref name="pendingPath"/> (slot coordinates and stamp cleared). Returns whether it did.
    /// </summary>
    Task<bool> RearmStampedAsync(AgentTask task, string pendingPath, CancellationToken ct);
}

/// <summary>The current lease's durable warning key and its bounded refusal history.</summary>
public sealed record SlotReleaseHistory(string Key, int Refusals, bool Stuck, string? RunnerStoreId, Guid? PreparationId,
    bool HasLeaseEvent)
{
    public const int RefusalLimit = 3;
}
