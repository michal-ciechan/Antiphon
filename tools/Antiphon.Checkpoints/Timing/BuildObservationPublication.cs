namespace Antiphon.Checkpoints;

// A CLI runtime has at most one observation batch. The worker and the process
// exit wait share a deadline on the runtime clock. Synchronous file I/O can outlive the deadline.
internal sealed class BuildObservationPublication
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(2);
    private TimeProvider _time = TimeProvider.System;
    private long _startedAt;
    private int _queued;
    internal Task Completion { get; private set; } = Task.CompletedTask;

    internal void Queue(Func<CancellationToken, Task> publish, TimeProvider? time = null)
    {
        if (Interlocked.Exchange(ref _queued, 1) != 0)
            return;
        _time = time ?? TimeProvider.System;
        _startedAt = _time.GetTimestamp();
        var stop = new CancellationTokenSource(Deadline, _time);
        Completion = Task.Factory.StartNew(() =>
        {
            using (stop)
            {
                publish(stop.Token).GetAwaiter().GetResult();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal async Task FlushOnExitAsync()
    {
        if (Completion.IsCompletedSuccessfully)
            return;
        var remaining = Deadline - _time.GetElapsedTime(_startedAt);
        if (remaining <= TimeSpan.Zero)
            return;
        try { await Completion.WaitAsync(remaining, _time).ConfigureAwait(false); }
        catch (Exception)
        {
            // A timed-out or faulted observer has no authority over the CLI verdict.
        }
    }
}
