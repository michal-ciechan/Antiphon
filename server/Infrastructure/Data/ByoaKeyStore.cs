using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ByoaKeyStore(AppDbContext db) : IByoaKeyStore
{
    public Task<int> CountActiveAsync(string ownerLogin, DateTime now, CancellationToken ct) =>
        db.ByoaKeys.AsNoTracking().CountAsync(
            k => k.OwnerLogin == ownerLogin && k.RevokedAt == null && (k.ExpiresAt == null || k.ExpiresAt > now), ct);

    public void AddKey(ByoaKey key) => db.ByoaKeys.Add(key);

    public Task<List<ByoaKey>> ListKeysAsync(string ownerLogin, CancellationToken ct) =>
        db.ByoaKeys.AsNoTracking().Where(k => k.OwnerLogin == ownerLogin)
            .OrderByDescending(k => k.CreatedAt).ToListAsync(ct);

    public Task<ByoaKey?> FindOwnedKeyAsync(string ownerLogin, Guid id, bool tracked, CancellationToken ct)
    {
        var keys = tracked ? db.ByoaKeys : db.ByoaKeys.AsNoTracking();
        return keys.FirstOrDefaultAsync(k => k.Id == id && k.OwnerLogin == ownerLogin, ct);
    }

    public Task<List<ByoaKey>> FindByPrefixAsync(string prefix, CancellationToken ct) =>
        db.ByoaKeys.AsNoTracking().Where(k => k.Prefix == prefix).ToListAsync(ct);

    public void AddRequest(ByoaKeyRequest request) => db.ByoaKeyRequests.Add(request);

    public Task<List<ByoaKeyRequest>> ListKeyRequestsAsync(Guid keyId, int take, CancellationToken ct) =>
        db.ByoaKeyRequests.AsNoTracking().Where(r => r.KeyId == keyId)
            .OrderByDescending(r => r.At).Take(take).ToListAsync(ct);

    public Task<List<ByoaKeyRequest>> ListRunRequestsAsync(Guid reviewRunId, int take, CancellationToken ct) =>
        db.ByoaKeyRequests.AsNoTracking().Include(r => r.Key).Where(r => r.ReviewRunId == reviewRunId)
            .OrderByDescending(r => r.At).Take(take).ToListAsync(ct);

    public Task RecordUsageAsync(Guid keyId, DateTime at, CancellationToken ct) =>
        db.ByoaKeys.Where(k => k.Id == keyId)
            .ExecuteUpdateAsync(set => set
                .SetProperty(k => k.RequestCount, k => k.RequestCount + 1)
                .SetProperty(k => k.LastUsedAt, at), ct);
}
