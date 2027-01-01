using System.Collections.Concurrent;

namespace Antiphon.GitInProcess;

/// <summary>
/// A small cache of answers that are cheap to hold and dear to ask again. A new key that finds it full starts it over.
/// </summary>
internal sealed class BoundedCache<TValue>(int limit) where TValue : class
{
    private readonly ConcurrentDictionary<string, TValue> _entries = new(StringComparer.Ordinal);

    public int Count => _entries.Count;

    public TValue? Get(string key) => _entries.TryGetValue(key, out var value) ? value : null;

    public void Set(string key, TValue value)
    {
        if (!_entries.ContainsKey(key) && _entries.Count >= limit) _entries.Clear();
        _entries[key] = value;
    }

    /// <summary>Replaces <paramref name="current"/>, unless another caller already has.</summary>
    public void Replace(string key, TValue value, TValue current) => _entries.TryUpdate(key, value, current);
}
