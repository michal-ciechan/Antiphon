using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Application.Review.Cache;

/// <summary>What a prune reads of each entry.</summary>
public sealed record ReviewModelCacheRow(string Key, string Epoch, int SchemaVersion, int SizeBytes, DateTime LastUsedAt, DateTime? ExpiresAt);

/// <summary>
/// GitHub #118: where cached model calls live. The policy (TTL, epoch, schema, size cap) is
/// <see cref="ReviewModelCache"/>'s; a store only finds, writes, touches, lists and deletes by key.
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

/// <summary>
/// The database store (table <c>ReviewModelCacheEntries</c>). Every statement runs on its own, outside the change
/// tracker, so a cache write never rides on (or is discarded with) the review walk's own unit of work.
/// </summary>
public sealed class EfReviewModelCacheStore(AppDbContext db) : IReviewModelCacheStore
{
    private const int DeleteBatch = 500;

    public Task<ReviewModelCacheEntry?> FindAsync(string key, CancellationToken ct) =>
        db.ReviewModelCacheEntries.AsNoTracking().SingleOrDefaultAsync(e => e.Key == key, ct);

    public async Task PutAsync(ReviewModelCacheEntry entry, CancellationToken ct)
    {
        var id = entry.Id == Guid.Empty ? Guid.NewGuid() : entry.Id;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ReviewModelCacheEntries" ("Id", "Key", "Kind", "Epoch", "SchemaVersion", "Response", "Provider", "Model", "Transport",
                "InputTokens", "OutputTokens", "CostUsd", "CostBasis", "CliName", "CliVersion", "SizeBytes", "CreatedAt", "LastUsedAt", "ExpiresAt", "Hits")
            VALUES ({id}, {entry.Key}, {entry.Kind}, {entry.Epoch}, {entry.SchemaVersion}, {entry.Response}, {entry.Provider}, {entry.Model},
                {entry.Transport}, {entry.InputTokens}, {entry.OutputTokens}, {entry.CostUsd}, {entry.CostBasis}, {entry.CliName}, {entry.CliVersion},
                {entry.SizeBytes}, {entry.CreatedAt}, {entry.LastUsedAt}, {entry.ExpiresAt}, 0)
            ON CONFLICT ("Key") DO UPDATE SET
                "Kind" = EXCLUDED."Kind", "Epoch" = EXCLUDED."Epoch", "SchemaVersion" = EXCLUDED."SchemaVersion", "Response" = EXCLUDED."Response",
                "Provider" = EXCLUDED."Provider", "Model" = EXCLUDED."Model", "Transport" = EXCLUDED."Transport",
                "InputTokens" = EXCLUDED."InputTokens", "OutputTokens" = EXCLUDED."OutputTokens", "CostUsd" = EXCLUDED."CostUsd",
                "CostBasis" = EXCLUDED."CostBasis", "CliName" = EXCLUDED."CliName", "CliVersion" = EXCLUDED."CliVersion",
                "SizeBytes" = EXCLUDED."SizeBytes", "CreatedAt" = EXCLUDED."CreatedAt", "LastUsedAt" = EXCLUDED."LastUsedAt",
                "ExpiresAt" = EXCLUDED."ExpiresAt", "Hits" = 0
            """, ct);
    }

    public Task TouchAsync(string key, DateTime at, CancellationToken ct) =>
        db.ReviewModelCacheEntries.Where(e => e.Key == key)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Hits, e => e.Hits + 1).SetProperty(e => e.LastUsedAt, at), ct);

    public async Task<int> DeleteAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var deleted = 0;
        foreach (var batch in keys.Chunk(DeleteBatch))
            deleted += await db.ReviewModelCacheEntries.Where(e => batch.Contains(e.Key)).ExecuteDeleteAsync(ct);
        return deleted;
    }

    public async Task<IReadOnlyList<ReviewModelCacheRow>> RowsAsync(CancellationToken ct) =>
        await db.ReviewModelCacheEntries.AsNoTracking()
            .Select(e => new ReviewModelCacheRow(e.Key, e.Epoch, e.SchemaVersion, e.SizeBytes, e.LastUsedAt, e.ExpiresAt))
            .ToListAsync(ct);
}
