using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IByoaKeyStore
{
    Task<int> CountActiveAsync(string ownerLogin, DateTime now, CancellationToken ct);
    void AddKey(ByoaKey key);
    Task<List<ByoaKey>> ListKeysAsync(string ownerLogin, CancellationToken ct);
    Task<ByoaKey?> FindOwnedKeyAsync(string ownerLogin, Guid id, bool tracked, CancellationToken ct);
    Task<List<ByoaKey>> FindByPrefixAsync(string prefix, CancellationToken ct);
    void AddRequest(ByoaKeyRequest request);
    Task<List<ByoaKeyRequest>> ListKeyRequestsAsync(Guid keyId, int take, CancellationToken ct);
    Task<List<ByoaKeyRequest>> ListRunRequestsAsync(Guid reviewRunId, int take, CancellationToken ct);
    Task RecordUsageAsync(Guid keyId, DateTime at, CancellationToken ct);
}
