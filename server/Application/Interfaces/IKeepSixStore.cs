using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IKeepSixStore
{
    Task<List<Agent>> ReadPopulationAsync(string bundle, AgentTaskRole specialistRole, CancellationToken ct);
    Task<Dictionary<Guid, KeepSixOrchestrator>> ReadRowsAsync(Guid[] agentIds, CancellationToken ct);
    Task<KeepSixOrchestrator?> FindForWriteAsync(Guid agentId, CancellationToken ct);
    void Add(KeepSixOrchestrator row);
    Task SaveSettingsAsync(long expectedRevision, CancellationToken ct);
    Task SaveExistingAsync(CancellationToken ct);
    Task<bool> HasTaskTokenAsync(Guid agentId, string hash, CancellationToken ct);
    Task<bool> HasStandingTokenAsync(Guid agentId, string hash, CancellationToken ct);
    Task<bool> HasSessionTokenAsync(Guid sessionId, string hash, CancellationToken ct);
    Task<List<Guid>> ReadPendingReminderIdsAsync(Guid sessionId, string header, CancellationToken ct);
}
