using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IHerdrLabelFollowStore
{
    Task<List<Guid>> ListCandidatesAsync(CancellationToken ct);
    Task<string?> ReadPointerAsync(Guid agentId, CancellationToken ct);
    Task<Agent?> LockPlacementAsync(Guid agentId, CancellationToken ct);
    Task<AgentSession?> ReadSessionAsync(Guid sessionId, CancellationToken ct);
    Task<int> TryFollowAsync(Guid agentId, string? pointer, Guid editToken, Guid sessionId,
        DateTime generation, long sequence, string? tab, string? workspace, DateTime updatedAt, CancellationToken ct);
    Task ReloadAsync(Agent agent, CancellationToken ct);
}
