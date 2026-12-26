namespace Antiphon.Server.Application.Services;

/// <summary>
/// Process-local cap on undelivered running-brief handoffs. The key is
/// (session, task, dispatched-at). A null reference at either producer keeps
/// today's unconditional handoff. The caller supplies the clock.
/// </summary>
public enum DispatchBriefRecoveryDecision
{
    Admit,
    Backoff,
    Capped,
}

public sealed class DispatchBriefRecoveryAdmission
{
    public static readonly TimeSpan MinimumSpacing = TimeSpan.FromSeconds(60);
    public const int UndeliveredHandoffCap = 3;

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private int _admitCount;

    /// <summary>Cumulative admits. <see cref="RecordDelivered"/> does not reset it.</summary>
    public int AdmitCount
    {
        get
        {
            lock (_gate)
                return _admitCount;
        }
    }

    public DispatchBriefRecoveryDecision Decide(Guid sessionId, Guid taskId, DateTime dispatchedAt, DateTime utcNow)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(sessionId, out var entry)
                || entry.TaskId != taskId || entry.DispatchedAt != dispatchedAt)
                _entries[sessionId] = entry = new Entry(taskId, dispatchedAt);

            if (entry.Outstanding >= UndeliveredHandoffCap)
                return DispatchBriefRecoveryDecision.Capped;
            if (entry.NextRead > utcNow)
                return DispatchBriefRecoveryDecision.Backoff;

            entry.Outstanding++;
            entry.LastAdmit = utcNow;
            entry.NextRead = utcNow + MinimumSpacing;
            _admitCount++;
            return DispatchBriefRecoveryDecision.Admit;
        }
    }

    // Both producers reserve a handoff. Once the worker takes it, even its very first
    // lookup can time out. Only the queue's durable attempt record can charge input.
    internal void BeginRead(Guid sessionId)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(sessionId, out var entry) || entry.Outstanding == 0)
                return;
            entry.Outstanding--;
            entry.NextRead = entry.LastAdmit.AddSeconds(entry.DelaySeconds);
            entry.DelaySeconds = Math.Min(120, entry.DelaySeconds * 2);
        }
    }

    public void RecordDelivered(Guid sessionId, Guid taskId, DateTime dispatchedAt)
    {
        lock (_gate)
            if (_entries.TryGetValue(sessionId, out var entry)
                && entry.TaskId == taskId && entry.DispatchedAt == dispatchedAt)
                _entries.Remove(sessionId);
    }

    private sealed class Entry(Guid taskId, DateTime dispatchedAt)
    {
        public readonly Guid TaskId = taskId;
        public readonly DateTime DispatchedAt = dispatchedAt;
        public int Outstanding;
        public int DelaySeconds = 15;
        public DateTime LastAdmit;
        public DateTime NextRead;
    }
}
