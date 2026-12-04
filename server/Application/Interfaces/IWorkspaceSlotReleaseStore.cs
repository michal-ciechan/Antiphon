using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IWorkspaceSlotReleaseStore
{
    Task<List<AgentTask>> ListOwedAsync(CancellationToken ct);
    Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct);
    Task<AgentTaskStatus?> ReadStatusAsync(Guid taskId, CancellationToken ct);
    Task<int> CountWarningsAsync(Guid taskId, string prefix, CancellationToken ct);
    Task<bool> HasWarningAsync(Guid taskId, string prefix, CancellationToken ct);
    Task<bool> SessionHoldsSeatAsync(Guid sessionId, CancellationToken ct);
    Task<bool> HasPendingDebtAsync(Guid taskId, CancellationToken ct);
    Task<bool> HasFollowUpAsync(Guid taskId, AgentTaskStatus[] statuses, CancellationToken ct);
    void AddEvent(AgentTaskEvent taskEvent);
}
