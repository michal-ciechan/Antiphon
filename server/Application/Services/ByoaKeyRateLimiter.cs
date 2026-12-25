using System.Collections.Concurrent;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #113: each BYOA key's requests per minute, in one-minute fixed windows. In memory and per server process: a
/// restart forgets the counts, which only ever lets a key make up to one more window of requests. A request over the
/// limit is refused with 429 and the seconds until the window turns over.
/// </summary>
public sealed class ByoaKeyRateLimiter(TimeProvider time) : IResettableCache
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private const int PruneAbove = 10_000;

    private readonly ConcurrentDictionary<Guid, KeyWindow> _counters = new();

    /// <summary>Takes one request from the key's window. Returns false and the seconds to wait when it is spent.</summary>
    public (bool Allowed, int RetryAfterSeconds) TryAcquire(Guid keyId, int limitPerMinute)
    {
        var now = time.GetUtcNow();
        if (_counters.Count > PruneAbove)
            Prune(now);

        var counter = _counters.GetOrAdd(keyId, _ => new KeyWindow(now));
        lock (counter)
        {
            if (now - counter.WindowStart >= Window)
            {
                counter.WindowStart = now;
                counter.Count = 0;
            }

            if (counter.Count >= Math.Max(1, limitPerMinute))
            {
                var wait = counter.WindowStart + Window - now;
                return (false, (int)Math.Ceiling(Math.Max(1, wait.TotalSeconds)));
            }

            counter.Count++;
            return (true, 0);
        }
    }

    public void Clear() => _counters.Clear();

    private void Prune(DateTimeOffset now)
    {
        foreach (var (key, counter) in _counters)
        {
            if (now - counter.WindowStart >= Window)
                _counters.TryRemove(key, out _);
        }
    }

    private sealed class KeyWindow(DateTimeOffset windowStart)
    {
        public DateTimeOffset WindowStart { get; set; } = windowStart;

        public int Count { get; set; }
    }
}
