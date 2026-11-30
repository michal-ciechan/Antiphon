namespace Antiphon.Server.Application.Services;

/// <summary>A single periodic read's outage streak. Explicit reads and dispatch do not consult it.</summary>
internal sealed class RunnerHostPollBackoff(TimeProvider time)
{
    private const int FirstDelaySeconds = 10;
    private const int MaxDelaySeconds = 30;
    private int _delaySeconds;
    private long _lastProbe;
    private long? _connectionEpoch;

    public bool IsWaiting => _delaySeconds != 0
        && time.GetElapsedTime(_lastProbe) < TimeSpan.FromSeconds(_delaySeconds);

    public void Observe(bool unavailable, long started)
    {
        _lastProbe = started;
        _delaySeconds = unavailable ? Math.Clamp(_delaySeconds * 2, FirstDelaySeconds, MaxDelaySeconds) : 0;
    }

    public void Reset() => _delaySeconds = 0;

    public void ObserveConnection(long? epoch)
    {
        if (epoch == _connectionEpoch)
            return;
        _connectionEpoch = epoch;
        Reset();
    }
}
