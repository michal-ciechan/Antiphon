using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface ISourceLandingAdmissionStore
{
    Task<AgentTaskLanding?> FindLandingAsync(Guid? operationId, CancellationToken ct);
    Task<AgentTask?> FindSourceTaskAsync(Guid taskId, CancellationToken ct);
    Task<IReadOnlyList<Guid>> ReadBoardIdsAsync(Guid? companionCardId, Guid? sourceCardId, CancellationToken ct);
    Task<Guid?> FindOpenTaskIdAsync(Guid operationId, CancellationToken ct);
}
