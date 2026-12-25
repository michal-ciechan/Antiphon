using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IAgentTuiSecretMigrationStore
{
    Task<IReadOnlyList<Guid>> ListManagedProfileIdsAsync(CancellationToken ct);
    Task<AgentTuiProfile> LoadProfileAsync(Guid profileId, CancellationToken ct);
    Task<bool> GlobalKeyExistsAsync(string name, CancellationToken ct);
    void AddKey(ApiKey key);
    void AddRevision(AgentTuiProfileRevision revision);
    void RemoveSecrets(IEnumerable<AgentTuiSecret> secrets);
}
