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
    /// <summary>CARD-2451. The state and reason of each Pending or Held settlement sync debt of the task.</summary>
    Task<List<OpenSyncDebt>> ListOpenDebtsAsync(Guid taskId, CancellationToken ct);
    Task<bool> HasFollowUpAsync(Guid taskId, AgentTaskStatus[] statuses, CancellationToken ct);
    void AddEvent(AgentTaskEvent taskEvent);
}

/// <summary>The current lease's durable warning key and its bounded refusal history.</summary>
public sealed record SlotReleaseHistory(string Key, int Refusals, bool Stuck, string? RunnerStoreId, Guid? PreparationId)
{
    public const int RefusalLimit = 3;
}

/// <summary>CARD-2451. One Pending or Held settlement sync debt, as the workspace slot release policy reads it.</summary>
public sealed record OpenSyncDebt(AgentTaskSyncDebtState State, string ReasonCode);
