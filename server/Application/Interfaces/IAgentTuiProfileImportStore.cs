using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IAgentTuiProfileImportStore
{
    Task<bool> ProfilesExistAsync(CancellationToken ct);
    Task<AgentTuiProfile?> LoadDefaultAsync(CancellationToken ct);
    Task<List<Agent>> LoadUnassignedAgentsAsync(CancellationToken ct);
    Task<Dictionary<string, ApiKey>> LoadGlobalKeysAsync(string[] names, CancellationToken ct);
    AgentTuiProfile GetTrackedProfile(Guid id);
    void AddProfile(AgentTuiProfile profile);
    void AddRevision(AgentTuiProfileRevision revision);
    void AddKey(ApiKey key);
    AgentTuiImportFailure ClassifyFailure(Exception exception);
}

public enum AgentTuiImportFailure
{
    Other,
    WriteConflict,
    Retryable,
}
