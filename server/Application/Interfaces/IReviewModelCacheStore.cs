using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>What a prune reads of each entry.</summary>
public sealed record ReviewModelCacheRow(string Key, string Epoch, int SchemaVersion, int SizeBytes, DateTime LastUsedAt, DateTime? ExpiresAt);

/// <summary>
/// GitHub #118: where cached model calls live. The policy (TTL, epoch, schema, size cap) is
/// <c>ReviewModelCache</c>'s; a store only finds, writes, touches, lists and deletes by key.
/// </summary>
public interface IReviewModelCacheStore
{
    Task<ReviewModelCacheEntry?> FindAsync(string key, CancellationToken ct);

    /// <summary>Writes the entry, replacing any entry with its key (a refresh).</summary>
    Task PutAsync(ReviewModelCacheEntry entry, CancellationToken ct);

    /// <summary>Counts a hit and moves the entry's last use, for the least-recently-used eviction.</summary>
    Task TouchAsync(string key, DateTime at, CancellationToken ct);

    Task<int> DeleteAsync(IReadOnlyCollection<string> keys, CancellationToken ct);

    Task<IReadOnlyList<ReviewModelCacheRow>> RowsAsync(CancellationToken ct);
}

