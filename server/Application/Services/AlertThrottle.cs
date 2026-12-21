using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Singleton per-sink accumulator behind the hard send window (Q6): alerts pile up grouped by
/// dedup key. A sink keeps its reserved digest until the transport accepts it.
/// </summary>
public sealed class AlertThrottle
{
    public sealed class PendingGroup
    {
        public required string DedupKey { get; init; }
        public required Guid ExemplarAlertId { get; init; }
        public AlertSeverity Severity { get; set; }
        public required string Source { get; init; }
        public required string Title { get; init; }
        public string? Detail { get; set; }
        internal HashSet<Guid> AlertIds { get; } = [];
        public int Count => AlertIds.Count;
        internal bool Recoverable { get; init; }
    }

    private sealed class SinkState
    {
        public Dictionary<(string DedupKey, bool Recoverable), PendingGroup> Pending = new();
        public IReadOnlyList<PendingGroup>? Reserved;
        public HashSet<Guid> AcceptedRecoverableAlerts { get; } = [];
        public bool Sending;
        public DateTime LastSentUtc = DateTime.MinValue;
        public bool HasCritical;
    }

    private readonly object _gate = new();
    private readonly Dictionary<Guid, SinkState> _sinks = new();

    public void Enqueue(Guid sinkChannelId, Alert alert, bool recoverable = false)
    {
        lock (_gate)
        {
            if (!_sinks.TryGetValue(sinkChannelId, out var sink))
                _sinks[sinkChannelId] = sink = new SinkState();

            if (sink.AcceptedRecoverableAlerts.Contains(alert.Id)
                || sink.Reserved?.Any(group => group.AlertIds.Contains(alert.Id)) == true)
                return;
            var key = (alert.DedupKey, recoverable);
            if (sink.Pending.TryGetValue(key, out var group))
            {
                if (!group.AlertIds.Add(alert.Id))
                    return;
                group.Detail = alert.Detail ?? group.Detail;
                if (alert.Severity > group.Severity)
                    group.Severity = alert.Severity;
            }
            else
            {
                group = new PendingGroup
                {
                    DedupKey = alert.DedupKey,
                    ExemplarAlertId = alert.Id,
                    Severity = alert.Severity,
                    Source = alert.Source,
                    Title = alert.Title,
                    Detail = alert.Detail,
                    Recoverable = recoverable,
                };
                group.AlertIds.Add(alert.Id);
                sink.Pending[key] = group;
            }

            if (alert.Severity == AlertSeverity.Critical)
                sink.HasCritical = true;
        }
    }

    public IReadOnlyList<Guid> DueSinks(
        DateTime nowUtc, TimeSpan window, bool criticalBypass)
    {
        lock (_gate)
            return _sinks.Where(pair => IsDue(pair.Value, nowUtc, window, criticalBypass))
                .Select(pair => pair.Key).ToArray();
    }

    private static bool IsDue(SinkState sink, DateTime nowUtc, TimeSpan window, bool criticalBypass) =>
        !sink.Sending && (sink.Reserved is not null
            || sink.Pending.Count > 0 && (nowUtc - sink.LastSentUtc >= window || criticalBypass && sink.HasCritical));

    public IReadOnlyList<PendingGroup>? Reserve(Guid sinkId, DateTime nowUtc, TimeSpan window, bool criticalBypass)
    {
        lock (_gate)
        {
            if (!_sinks.TryGetValue(sinkId, out var sink) || !IsDue(sink, nowUtc, window, criticalBypass))
                return null;
            if (sink.Reserved is null)
            {
                sink.Reserved = sink.Pending.Values
                    .OrderByDescending(g => g.Severity)
                    .ThenByDescending(g => g.Count)
                    .ToArray();
                sink.Pending = new();
                sink.HasCritical = false;
            }
            sink.Sending = true;
            return sink.Reserved;
        }
    }

    public void Settle(Guid sinkId, DateTime nowUtc, bool sent, bool disabled)
    {
        lock (_gate)
        {
            var sink = _sinks[sinkId];
            sink.Sending = false;
            if (sent && sink.Reserved is { } reserved)
                foreach (var group in reserved.Where(group => group.Recoverable))
                    sink.AcceptedRecoverableAlerts.UnionWith(group.AlertIds);
            if (sent || disabled)
                sink.Reserved = null;
            if (sent)
                sink.LastSentUtc = nowUtc;
        }
    }

    internal Guid[] AcceptedByEverySink(IReadOnlyList<Guid> sinks, IEnumerable<Guid> alertIds)
    {
        lock (_gate)
            return alertIds.Where(id => sinks.All(sink =>
                _sinks.TryGetValue(sink, out var state) && state.AcceptedRecoverableAlerts.Contains(id))).ToArray();
    }

    internal void ForgetAccepted(IReadOnlyCollection<Guid> alertIds)
    {
        lock (_gate)
            foreach (var sink in _sinks.Values)
                sink.AcceptedRecoverableAlerts.ExceptWith(alertIds);
    }
}
