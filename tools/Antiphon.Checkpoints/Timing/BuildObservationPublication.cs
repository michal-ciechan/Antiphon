namespace Antiphon.Checkpoints;

// The optional build observer and default task journal share a single CLI exit allowance.
// The worker and its waiter see the same timer, even if it fires before the waiter starts.
// Synchronous file I/O can outlive that deadline.
internal sealed class BuildObservationPublication
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(2);
    private long? _startedAt;
    private CancellationToken _deadline;
    private int _queued;
    internal Task Completion { get; private set; } = Task.CompletedTask;

    internal void Queue(Func<CancellationToken, Task> publish, TimeProvider? time = null,
        BuildObservationPublication? previous = null)
    {
        if (Interlocked.Exchange(ref _queued, 1) != 0)
            return;
        var clock = time ?? TimeProvider.System;
        _startedAt = previous?._startedAt ?? clock.GetTimestamp();
        var remaining = Deadline - clock.GetElapsedTime(_startedAt.Value);
        if (remaining <= TimeSpan.Zero)
            return;
        var stop = new CancellationTokenSource(remaining, clock);
        _deadline = stop.Token;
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
        try { await Completion.WaitAsync(_deadline).ConfigureAwait(false); }
        catch (Exception)
        {
            // A timed-out or faulted observer has no authority over the CLI verdict.
        }
    }
}
