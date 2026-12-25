using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IAbandonedLandingStore
{
    Task<IReadOnlyList<Guid>> ListCandidatesAsync(DateTime cutoff, LandPhase[] phases, CancellationToken ct);
    Task<Guid?> FindTaskIdAsync(Guid operationId, CancellationToken ct);
    Task<AgentTaskLanding?> LoadTrackedAsync(Guid operationId, CancellationToken ct);
    Task<AbandonedLandingTask?> ReadTaskAsync(Guid taskId, CancellationToken ct);
    Task<bool> HasPendingRequestAsync(Guid taskId, CancellationToken ct);
    Task<LandRequestState?> ReadRequestStateAsync(Guid requestId, CancellationToken ct);
    void AddWarning(AgentTaskEvent warning);
}

public sealed record AbandonedLandingTask(AgentTaskStatus Status, Guid? CurrentLandRequestId);
