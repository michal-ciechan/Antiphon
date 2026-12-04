using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public sealed record LandMonitorOutcome(Guid Id, Guid TaskId);

public interface IAgentTaskLandMonitorStore
{
    Task<List<Guid>> ListPendingRequestIdsAsync(CancellationToken ct);
    Task<AgentTaskLandRequest> LoadRequestAsync(Guid? id, CancellationToken ct);
    Task ReloadRequestAsync(AgentTaskLandRequest request, CancellationToken ct);
    Task<AgentTask> ReadTaskAsync(Guid id, CancellationToken ct);
    Task<AgentTaskLanding> ReadOperationAsync(Guid id, Guid taskId, CancellationToken ct);
    Task<List<LandMonitorOutcome>> ListUnconfirmedOutcomesAsync(CancellationToken ct);
    Task<AgentTaskLandNotification> LoadOutcomeAsync(Guid id, CancellationToken ct);
    Task ReloadOutcomeAsync(AgentTaskLandNotification outcome, CancellationToken ct);
    Task<AgentTaskEvent> ReadEventAsync(Guid id, CancellationToken ct);
    Task<Guid> ReadRootIdAsync(Guid taskId, CancellationToken ct);
    Task<AgentTaskLandRequest?> FindRequestAsync(Guid id, CancellationToken ct);
    Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct);
    void AddAgedNotification(AgentTaskEvent source, AgentTaskLandNotification notification);
}
