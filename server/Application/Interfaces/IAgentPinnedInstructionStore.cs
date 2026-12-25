using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IAgentPinnedInstructionStore
{
    Task<Agent> GetAgentAsync(Guid agentId, CancellationToken ct);
    Task<Agent> ReadAgentAsync(Guid agentId, CancellationToken ct);
    Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct);
    Task<List<AgentPinnedInstruction>> ActivePinsAsync(Guid agentId, CancellationToken ct);
    Task<List<AgentPinnedInstruction>> OtherActivePinsAsync(Guid agentId, Guid pinId, CancellationToken ct);
    Task<AgentPinnedInstruction?> FindPinAsync(Guid agentId, Guid pinId, CancellationToken ct);
    Task<AgentPinnedInstruction?> LatestRevokedSourceAsync(Guid agentId, string sourceNamespace, string? sourceKey, CancellationToken ct);
    Task<AgentPinnedInstructionState?> ReadStateAsync(Guid agentId, CancellationToken ct);
    Task<AgentPinnedInstructionState?> FindStateAsync(Guid agentId, CancellationToken ct);
    Task<AgentPinProjection?> FindProjectionAsync(Guid projectionId, CancellationToken ct);
    Task<List<AgentPinProjection>> FindProjectionsAsync(Guid agentId, CancellationToken ct);
    Task<AgentPinOperation?> FindOperationAsync(Guid agentId, Guid requestId, CancellationToken ct);
    Task<AgentPinReconciliation?> ReadReconciliationAsync(Guid agentId, CancellationToken ct);
    Task<List<AgentPinProjection>> ReadProjectionsAsync(Guid agentId, CancellationToken ct);
    Task<int> PendingCleanupCountAsync(Guid agentId, CancellationToken ct);
    Task<AgentSession?> ReadSessionAsync(Guid sid, CancellationToken ct);
    Task<AgentPinnedInstructionState?> LockStateAsync(Guid agentId, CancellationToken ct);
    Task<AgentPinReconciliation?> FindReconciliationAsync(Guid agentId, CancellationToken ct);
    Task<AgentPinProjection?> FindLocationAsync(Guid agentId, string host, string cwd, CancellationToken ct);
    Task<int?> MaxLocationGenerationAsync(Guid agentId, CancellationToken ct);
    Task<List<AgentPinnedInstruction>> ReadPinsAsync(Guid agentId, bool includeRevoked, CancellationToken ct);
    Task ReloadStateAsync(AgentPinnedInstructionState state, CancellationToken ct);

    void Add(AgentPinnedInstruction row);
    void Add(AgentPinnedInstructionState row);
    void Add(AgentPinProjection row);
    void Add(AgentPinReconciliation row);
    void Add(AgentPinCleanupRecord row);
    void Add(AgentPinOperation row);
}
