namespace Antiphon.LandGraphAudit;

/// <summary>Wall-clock phase waits. The copy clock's callback cancels an overrun copy.</summary>
internal sealed class WallClock : IPhaseClock
{
    private readonly Action? _onExpire;
    private readonly TimeProvider _timeProvider;
    private readonly long _started;

    public WallClock(Action? onExpire = null, TimeProvider? timeProvider = null)
    {
        _onExpire = onExpire;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _started = _timeProvider.GetTimestamp();
    }

    public TimeSpan Elapsed => _timeProvider.GetElapsedTime(_started);

    public bool TryComplete(TimeSpan budget, Action work)
    {
        using var cancelDelay = new CancellationTokenSource();
        var deadline = Task.Delay(budget, _timeProvider, cancelDelay.Token);
        var task = Task.Run(work);
        if (Task.WhenAny(task, deadline).GetAwaiter().GetResult() == task)
        {
            cancelDelay.Cancel();
            task.GetAwaiter().GetResult();
            return true;
        }

        if (_onExpire is not null)
        {
            _onExpire();
            try { task.Wait(TimeSpan.FromSeconds(2)); }
            catch (Exception) { }
        }

        return false;
    }
}
