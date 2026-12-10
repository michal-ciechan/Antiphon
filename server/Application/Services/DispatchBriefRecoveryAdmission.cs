namespace Antiphon.Server.Application.Services;

/// <summary>
/// Process-local cap on undelivered running-brief handoffs. The key is
/// (session, task, dispatched-at). A null reference at either producer keeps
/// today's unconditional handoff. The caller supplies the clock.
/// </summary>
internal enum DispatchBriefRecoveryDecision
{
    Admit,
    Backoff,
    Capped,
}

internal sealed class DispatchBriefRecoveryAdmission
{
    internal static readonly TimeSpan MinimumSpacing = TimeSpan.FromSeconds(60);
    internal const int UndeliveredHandoffCap = 3;

    private readonly Lock _gate = new();
    private readonly Dictionary<RecoveryKey, Entry> _entries = [];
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
        var key = new RecoveryKey(sessionId, taskId, dispatchedAt);
        lock (_gate)
        {
            _entries.TryGetValue(key, out var entry);
            if (entry.Admits >= UndeliveredHandoffCap)
                return DispatchBriefRecoveryDecision.Capped;
            if (entry.Admits > 0 && utcNow - entry.LastAdmit < MinimumSpacing)
                return DispatchBriefRecoveryDecision.Backoff;

            entry.Admits++;
            entry.LastAdmit = utcNow;
            _entries[key] = entry;
            _admitCount++;
            return DispatchBriefRecoveryDecision.Admit;
        }
    }

    public void RecordDelivered(Guid sessionId, Guid taskId, DateTime dispatchedAt)
    {
        lock (_gate)
            _entries.Remove(new RecoveryKey(sessionId, taskId, dispatchedAt));
    }

    private struct Entry
    {
        public int Admits;
        public DateTime LastAdmit;
    }

    private readonly record struct RecoveryKey(Guid SessionId, Guid TaskId, DateTime DispatchedAt);
}
