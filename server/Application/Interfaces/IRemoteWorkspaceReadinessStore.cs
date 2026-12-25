using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IRemoteWorkspaceReadinessStore
{
    Task<AgentTask?> ReadLockedTaskAsync(Guid taskId, CancellationToken ct);
    Task<AgentTaskEvent?> ReadLatestSlotLeaseAsync(Guid taskId, CancellationToken ct);
    Task RecordPathAsync(Guid taskId, int attempt, string? runnerId, string path, bool replaceCheckout,
        string? slotId, int? slotGeneration, CancellationToken ct);
    Task<AgentTaskEvent?> ReadLatestDispatchEventAsync(Guid taskId, CancellationToken ct);
    void AddEvent(AgentTaskEvent entry);
    Task<ReadyWorkspaceTask?> ReadReadyTaskAsync(Guid taskId, int attempt, string? runnerId, CancellationToken ct);
}

public sealed record ReadyWorkspaceTask(Guid Id, Guid RootTaskId);
