namespace Antiphon.Server.Application.Services;

public sealed class OrchestratorControlState
{
    private readonly object _gate = new();
    private bool _paused;
    private DateTime? _lastTrackerSyncAt;
    private IReadOnlySet<Guid>? _deferredTrackerBoards;
    private DateTime? _lastPickupAttempt;

    public bool TryStartPickup(DateTime now, int minutes)
    {
        lock (_gate)
        {
            if (_lastPickupAttempt is { } last && now - last < TimeSpan.FromMinutes(minutes))
                return false;
            _lastPickupAttempt = now;
            return true;
        }
    }

    public bool IsPaused
    {
        get
        {
            lock (_gate)
                return _paused;
        }
    }

    /// <summary>
    /// Last time the orchestrator tick ran the read-only external tracker sync.
    /// Lives here (singleton) because OrchestratorService is scoped per tick.
    /// </summary>
    public DateTime? LastTrackerSyncAt
    {
        get
        {
            lock (_gate)
                return _lastTrackerSyncAt;
        }
    }

    public bool Pause()
    {
        lock (_gate)
        {
            _paused = true;
            return _paused;
        }
    }

    public bool Resume()
    {
        lock (_gate)
        {
            _paused = false;
            return _paused;
        }
    }

    // Resume only unstarted boards on the next tick, even inside the normal sync interval.
    // Keeping IDs here lets a fresh scope reload the boards without relying on database order.
    internal IReadOnlySet<Guid>? DeferredTrackerBoards
    {
        get
        {
            lock (_gate)
                return _deferredTrackerBoards;
        }
    }

    public void MarkTrackerSynced(DateTime utcNow, IReadOnlySet<Guid>? deferredBoards = null)
    {
        lock (_gate)
        {
            _lastTrackerSyncAt = utcNow;
            _deferredTrackerBoards = deferredBoards;
        }
    }
}
