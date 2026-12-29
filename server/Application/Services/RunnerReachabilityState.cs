namespace Antiphon.Server.Application.Services;

/// <summary>
/// Singleton edge detector for session-runner reachability: alerts fire on transitions only,
/// never per poll (the reconciler probes every 15s).
/// </summary>
public sealed class RunnerReachabilityState
{
    private readonly object _gate = new();
    private bool? _reachable;

    // The reconciler is scoped. Keep only the next scan's position here, never a previous answer.
    internal readonly record struct Cursor(Guid? AfterGet, Guid? AfterCancel, bool RefreshFirst);
    private readonly Dictionary<string, Cursor> _positions = new(StringComparer.Ordinal);

    internal Cursor Position(string runnerId)
    {
        lock (_gate) return _positions.GetValueOrDefault(runnerId);
    }

    internal void RecordPosition(string runnerId, Cursor position)
    {
        lock (_gate) _positions[runnerId] = position;
    }

    /// <summary>Returns true when this call is the unreachable EDGE (was reachable/unknown-healthy before).</summary>
    public bool MarkUnreachable()
    {
        lock (_gate)
        {
            var edge = _reachable == true;
            _reachable = false;
            return edge;
        }
    }

    /// <summary>Returns true when this call is the recovery EDGE (was unreachable before).</summary>
    public bool MarkReachable()
    {
        lock (_gate)
        {
            var edge = _reachable == false;
            _reachable = true;
            return edge;
        }
    }
}
