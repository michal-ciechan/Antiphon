namespace Antiphon.GitInProcess;

/// <summary>
/// At most <paramref name="limit"/> answers that are cheap to hold and dear to ask again, in two halves: a full newer
/// half becomes the older one, whose entries go unless they were used since. So an answer in use stays however many
/// others pass through, and a new one is always taken. Whether an answer still holds is the caller's to check.
/// </summary>
internal sealed class BoundedCache<TValue>(int limit) where TValue : class
{
    private readonly Lock _gate = new();
    private Dictionary<string, TValue> _newer = new(StringComparer.Ordinal);
    private Dictionary<string, TValue> _older = new(StringComparer.Ordinal);

    public int Count { get { lock (_gate) return _newer.Count + _older.Count; } }

    public TValue? Get(string key)
    {
        lock (_gate)
        {
            if (_newer.TryGetValue(key, out var value)) return value;
            if (!_older.Remove(key, out value)) return null;
            Keep(key, value);
            return value;
        }
    }

    public void Set(string key, TValue value)
    {
        lock (_gate)
        {
            _older.Remove(key);
            Keep(key, value);
        }
    }

    /// <summary>Replaces <paramref name="current"/>, unless another caller already has.</summary>
    public void Replace(string key, TValue value, TValue current)
    {
        lock (_gate)
        {
            if (_newer.TryGetValue(key, out var held) && ReferenceEquals(held, current)) _newer[key] = value;
        }
    }

    private void Keep(string key, TValue value)
    {
        if (!_newer.ContainsKey(key) && _newer.Count >= limit / 2)
        {
            _older = _newer;
            _newer = new(StringComparer.Ordinal);
        }
        _newer[key] = value;
    }
}
