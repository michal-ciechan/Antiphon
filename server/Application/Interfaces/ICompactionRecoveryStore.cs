using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface ICompactionRecoveryStore
{
    Task<bool> UsesGrokRulesAsync(Guid sessionId, CancellationToken ct);
    Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct);
    Task<Agent?> FindStandingAgentAsync(Guid sessionId, CancellationToken ct);
}

public interface ICompactionRecoveryRuntime
{
    Task<string?> ReadInstructionsNoteAsync(AgentSession session, CancellationToken ct);
    Task EnqueueAsync(Guid sessionId, string body, string actionKey, CancellationToken ct);
    Task RecordIncidentAsync(Guid agentId, Guid sessionId, long sequence, CancellationToken ct);
}
