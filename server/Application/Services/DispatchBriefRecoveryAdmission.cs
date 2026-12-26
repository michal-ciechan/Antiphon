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

            if (entry.Admits >= UndeliveredHandoffCap)
                return DispatchBriefRecoveryDecision.Capped;
            if (entry.NextRead > utcNow)
                return DispatchBriefRecoveryDecision.Backoff;

            entry.Admits++;
            entry.Tried = false;
            entry.LastAdmit = utcNow;
            entry.NextRead = utcNow + MinimumSpacing;
            _admitCount++;
            return DispatchBriefRecoveryDecision.Admit;
        }
    }

    // A failed database lookup is the only refund. An unready attach still costs a handoff.
    internal void ReadFailed(Guid sessionId, Exception error)
    {
        // A provider exception can sit between an execution strategy and a socket error.
        while (error is not System.Data.Common.DbException && error.InnerException is { } inner)
            error = inner;
        if (error is not (System.Data.Common.DbException or TimeoutException)) return;
        lock (_gate)
        {
            if (!_entries.TryGetValue(sessionId, out var entry) || entry.Admits == 0)
                return;
            entry.Admits--;
            entry.NextRead = entry.LastAdmit.AddSeconds(entry.DelaySeconds);
            entry.DelaySeconds = Math.Min(120, entry.DelaySeconds * 2);
        }
    }

    internal void SetTried(Guid sessionId, Guid taskId, DateTime dispatch, bool tried, string? runnerId = null)
    {
        lock (_gate)
            if (_entries.TryGetValue(sessionId, out var entry) && entry.TaskId == taskId && entry.DispatchedAt == dispatch)
            {
                entry.Tried = tried;
                entry.RunnerId = runnerId;
            }
    }

    internal void RunnerUnavailable(string? runnerId)
    {
        lock (_gate)
            foreach (var entry in _entries.Values)
                if (entry.RunnerId == runnerId)
                    entry.Tried = false;
    }

    internal bool HasTried(Guid sessionId, Guid taskId, DateTime dispatch)
    {
        lock (_gate)
            return _entries.TryGetValue(sessionId, out var entry) && entry.TaskId == taskId
                && entry.DispatchedAt == dispatch && entry.Tried;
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
        public int Admits;
        public bool Tried;
        public string? RunnerId;
        public int DelaySeconds = 15;
        public DateTime LastAdmit;
        public DateTime NextRead;
    }
}
