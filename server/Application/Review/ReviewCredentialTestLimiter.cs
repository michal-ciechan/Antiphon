namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #159: how many test calls each stored credential made in the last hour (in memory, per server process; a restart
/// forgets the counts, which at most allows one more hour's worth).
/// </summary>
public sealed class ReviewCredentialTestLimiter(TimeProvider time)
{
    private static readonly TimeSpan Window = TimeSpan.FromHours(1);
    private readonly Dictionary<Guid, Queue<DateTimeOffset>> _calls = new();

    /// <summary>Takes one test call. Returns false and the seconds until one is free when <paramref name="perHour"/> are spent.</summary>
    public (bool Allowed, int RetryAfterSeconds, int Remaining) TryAcquire(Guid credentialId, int perHour)
    {
        var now = time.GetUtcNow();
        var limit = Math.Max(1, perHour);
        lock (_calls)
        {
            if (!_calls.TryGetValue(credentialId, out var calls))
                _calls[credentialId] = calls = new Queue<DateTimeOffset>();
            while (calls.Count > 0 && now - calls.Peek() >= Window)
                calls.Dequeue();
            if (calls.Count >= limit)
                return (false, (int)Math.Ceiling(Math.Max(1, (calls.Peek() + Window - now).TotalSeconds)), 0);
            calls.Enqueue(now);
            return (true, 0, limit - calls.Count);
        }
    }
}
