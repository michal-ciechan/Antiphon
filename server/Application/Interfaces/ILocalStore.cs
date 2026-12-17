using System.Text.Json;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #323: Antiphon's own on-disk store for cached remote data and tracked state, one interface for every feature. Keys live in a
/// namespace (<c>codeowners</c>, later <c>pr-state</c>). An entry has a time to live (the call's, else the namespace's
/// <c>Store:Namespaces:&lt;ns&gt;:Ttl</c>, else none), an optional version (a commit or blob SHA, an ETag) and the time its fetch took.
/// The sweeper archives expired entries, deletes entries nobody read for <c>UnreadDeleteAfter</c>, and keeps each namespace and the
/// whole store within their byte caps by evicting the least recently read. Entries survive a restart.
/// </summary>
public interface ILocalStore
{
    /// <summary>The entry, or null when there is none or it has expired (unless <paramref name="includeExpired"/>). A hit is a read.</summary>
    Task<LocalStoreEntry?> GetAsync(string ns, string key, CancellationToken ct, bool includeExpired = false);

    /// <summary>Writes the entry (atomically: a reader sees the old value or the new one).</summary>
    Task PutAsync(string ns, string key, byte[] value, LocalStorePut? options, CancellationToken ct);

    /// <summary>Marks the entry read now (it is kept from the unread rule); false when there is none.</summary>
    bool Touch(string ns, string key);

    /// <summary>Removes the entry; false when there was none.</summary>
    bool Delete(string ns, string key);

    /// <summary>Removes every entry of <paramref name="ns"/> whose key starts with <paramref name="prefix"/>; how many it removed.</summary>
    int DeletePrefix(string ns, string prefix);

    /// <summary>Removes the whole namespace (its archive stays until pruned); how many entries it held.</summary>
    int DeleteNamespace(string ns);

    /// <summary>The namespace's entries, without their values.</summary>
    IReadOnlyList<LocalStoreEntryInfo> Enumerate(string ns);

    /// <summary>
    /// The entry, or the factory's value stored and returned. Concurrent misses of one key run the factory once and share its result; a
    /// factory that throws stores nothing (a failure is never cached), so the next call tries again.
    /// </summary>
    Task<LocalStoreEntry> GetOrAddAsync(string ns, string key, Func<CancellationToken, Task<LocalStoreValue>> factory, CancellationToken ct);

    /// <summary>Per-namespace counts since the process started (hits, misses, evictions, fetch time saved) and the bytes on disk.</summary>
    LocalStoreStats Stats();
}

/// <summary>How an entry is written: its time to live (null: the namespace's), its version, and how long fetching it took.</summary>
public sealed record LocalStorePut(TimeSpan? Ttl = null, string? Version = null, long FetchMs = 0);

/// <summary>A factory's result for <see cref="ILocalStore.GetOrAddAsync"/>.</summary>
public sealed record LocalStoreValue(byte[] Value, TimeSpan? Ttl = null, string? Version = null);

public sealed record LocalStoreEntryInfo(string Namespace, string Key, DateTimeOffset Created, DateTimeOffset LastRead,
    DateTimeOffset? Expires, string? Version, long Bytes, string ContentHash, long FetchMs);

public sealed record LocalStoreEntry(LocalStoreEntryInfo Info, byte[] Value)
{
    public bool ExpiredAt(DateTimeOffset now) => Info.Expires is { } expires && expires <= now;

    public T? Json<T>(JsonSerializerOptions? options = null) => JsonSerializer.Deserialize<T>(Value, options);
}

public sealed record LocalStoreNamespaceStats(string Namespace, int Entries, long Bytes, long Hits, long Misses, long Evictions,
    long Archived, long UnreadDeleted, long FetchMsSaved)
{
    public double HitRate => Hits + Misses == 0 ? 0 : Math.Round((double)Hits / (Hits + Misses), 4);
}

public sealed record LocalStoreStats(string Root, long Bytes, long MaxBytes, DateTimeOffset? LastSweep,
    IReadOnlyList<LocalStoreNamespaceStats> Namespaces);

/// <summary>What one sweep did.</summary>
public sealed record LocalStoreSweep(int Archived, int UnreadDeleted, int Evicted, int ArchiveDaysPruned);

public static class LocalStoreExtensions
{
    /// <summary><see cref="ILocalStore.GetOrAddAsync"/> for a JSON value.</summary>
    public static async Task<T?> GetOrAddJsonAsync<T>(this ILocalStore store, string ns, string key,
        Func<CancellationToken, Task<T>> factory, TimeSpan? ttl, JsonSerializerOptions? options, CancellationToken ct)
    {
        var entry = await store.GetOrAddAsync(ns, key,
            async c => new LocalStoreValue(JsonSerializer.SerializeToUtf8Bytes(await factory(c), options), ttl), ct);
        return entry.Json<T>(options);
    }
}
