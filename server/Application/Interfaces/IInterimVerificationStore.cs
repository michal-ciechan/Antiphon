using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IInterimVerificationStore
{
    Task<Card?> FindCardAsync(Guid id, CancellationToken ct);
    Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct);
    Task<AgentTask> ReloadOwnerAsync(Guid id, CancellationToken ct);
    Task<bool> HasPendingLandAsync(Guid ownerId, CancellationToken ct);
    Task<IReadOnlyList<AgentTaskLanding>> ListLandingsAsync(Guid ownerId, CancellationToken ct);
    Task<StageOutcome?> FindOutcomeAsync(Guid id, CancellationToken ct);
    Task<bool> HasSuccessorAsync(Guid outcomeId, CancellationToken ct);
}
