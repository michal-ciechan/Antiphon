using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IAgentTaskLandingProtocolStore
{
    Task<AgentTaskLanding> RequireOperationAsync(Guid id, Guid taskId, CancellationToken ct);
    Task<AgentTaskLanding?> FindOperationAsync(Guid id, Guid taskId, CancellationToken ct);
    Task ReloadAsync(AgentTaskLanding operation, CancellationToken ct);
    Task ReloadAsync(AgentTaskLandRequest request, CancellationToken ct);
    Task<AgentTask?> FindTaskAsync(Guid? id, CancellationToken ct);
    Task<string?> FindTaskFilterAsync(Guid id, CancellationToken ct);
    Task<CardWorktreeCleanupEndpoint?> FindCleanupEndpointAsync(Guid requestId, Guid taskId, Guid operationId, CancellationToken ct);
    Task<AgentTaskLandRequest?> FindRequestAsync(Guid id, Guid taskId, CancellationToken ct);
    Task<AgentTaskLandRequest?> FindPendingRequestAsync(Guid taskId, CancellationToken ct);
    Task<LandingVerificationHistory?> FindLatestVerificationAsync(Guid excludingId, string target, DateTime cutoff, CancellationToken ct);
    void Add(AgentTaskLanding operation);
    /// <summary>CARD-2723: a Warning on the landing, saved with the protocol's next checkpoint.</summary>
    void AddEvent(AgentTaskEvent taskEvent);
}

public sealed record LandingVerificationHistory(Guid Id, Guid TaskId, DateTime UpdatedAt,
    string? VerificationFailureStep, string? VerificationFailureOutput, string? VerificationFailingProjects);
