namespace Antiphon.Server.Application.Review.Stats;

/// <summary>One instance's recent GitHub measurements. Only the adapter's normalized fields enter this window.</summary>
public sealed class CodeHostCallStats
{
    private const int Capacity = 8192;
    private const int PageSize = 50;
    private readonly Queue<CodeHostCall> _calls = new(Capacity);
    private long _observed;

    internal void Record(DateTimeOffset at, CodeHostCallContext context, string method, string route, string status,
        TimeSpan duration, long requestBytes, long responseBytes)
    {
        lock (_calls)
        {
            if (_calls.Count == Capacity)
                _calls.Dequeue();
            _calls.Enqueue(new(++_observed, at, method, route, context.Caller, status, duration.TotalMilliseconds,
                requestBytes, responseBytes, context.RunId, context.EventType, context.DeliveryId));
        }
    }

    // Never sort, run callbacks or serialize under the writer lock. Both views use one immutable cut per read.
    private CodeHostCall[] Snapshot()
    {
        lock (_calls)
            return _calls.ToArray();
    }

    internal CodeHostCallReport Read(string? endpoint, string? caller, long? before)
    {
        var calls = Snapshot();
        var selected = calls.Where(c => (endpoint is null || endpoint == c.Endpoint) && (caller is null || caller == c.Caller)).ToArray();
        var page = selected.Reverse().Where(c => before is null || c.Sequence < before).Take(PageSize + 1).ToArray();
        return new(calls.LastOrDefault()?.Sequence ?? 0, calls.Length, calls.FirstOrDefault()?.At, calls.LastOrDefault()?.At,
            selected.Length, Groups(selected, c => c.Endpoint), Groups(selected, c => c.Caller),
            page.Take(PageSize).ToArray(), page.Length > PageSize ? page[PageSize - 1].Sequence : null);
    }

    private static CodeHostCallGroup[] Groups(CodeHostCall[] calls, Func<CodeHostCall, string> key) =>
        calls.GroupBy(key).Select(g => Summarize(g.Key, g))
            .OrderByDescending(g => g.TotalMs).ThenBy(g => g.Key, StringComparer.Ordinal).ToArray();

    internal IEnumerable<(string Method, string Route, string Caller, CodeHostCallGroup Summary)> ByRouteAndCaller()
    {
        foreach (var group in Snapshot().GroupBy(c => (c.Method, c.Route, c.Caller)))
            yield return (group.Key.Method, group.Key.Route, group.Key.Caller, Summarize(group.Key.Route, group));
    }

    private static CodeHostCallGroup Summarize(string key, IEnumerable<CodeHostCall> group)
    {
        var durations = group.Select(c => c.DurationMs).ToArray();
        return new(key, durations.Length, durations.Sum(), ReviewStats.Percentile(durations, 0.5)!.Value,
            ReviewStats.Percentile(durations, 0.95)!.Value, durations.Max(),
            group.Sum(c => c.RequestBytes), group.Sum(c => c.ResponseBytes));
    }
}

internal sealed record CodeHostCall(long Sequence, DateTimeOffset At, string Method, string Route, string Caller, string Status,
    double DurationMs, long RequestBytes, long ResponseBytes, Guid? RunId, string? EventType, Guid? DeliveryId)
{
    public string Endpoint { get; } = $"{Method} {Route}";
}

internal sealed record CodeHostCallGroup(string Key, int Count, double TotalMs, double P50Ms, double P95Ms, double MaxMs,
    long RequestBytes, long ResponseBytes);

internal sealed record CodeHostCallReport(long Observed, int Retained, DateTimeOffset? OldestAt, DateTimeOffset? NewestAt,
    int Matched, CodeHostCallGroup[] ByEndpoint, CodeHostCallGroup[] ByCaller, CodeHostCall[] Recent, long? NextBefore);
