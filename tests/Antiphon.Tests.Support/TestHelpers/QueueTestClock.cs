namespace Antiphon.Tests.TestHelpers;

/// <summary>Admission for the real queue in test hosts with an explicitly controlled clock.</summary>
internal sealed class QueueTestClock
{
    private readonly bool _driveTimers;
    private readonly string _reason;

    private QueueTestClock(bool driveTimers, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        _driveTimers = driveTimers;
        _reason = reason;
    }

    public static ScaledTimeProvider Advancing(double speed = 1, DateTimeOffset? start = null) =>
        new(speed, start);

    /// <summary>For a test in which only the queue waits: each of its delays is over at once (see <see cref="SkippingTimeProvider"/>).</summary>
    public static SkippingTimeProvider SkippingDelays(DateTimeOffset? start = null) => new(start);

    public static QueueTestClock WithoutQueueTimers(string reason) => new(driveTimers: false, reason);

    public static QueueTestClock DriveQueueTimers(string reason) => new(driveTimers: true, reason);

    public static TimeProvider Admit(string fixture, TimeProvider clock, QueueTestClock? optIn = null)
    {
        if (optIn is not null)
            return optIn._driveTimers ? clock : new TimerRefusingClock(clock, fixture, optIn._reason);

        if (ReferenceEquals(clock, TimeProvider.System) || clock is ScaledTimeProvider { UsesSystemClock: true })
            return clock;

        throw new InvalidOperationException(
            $"{fixture} cannot use {clock.GetType().Name} as its queue clock. Use TimeProvider.System, "
            + "QueueTestClock.Advancing or ClockSpeed. For exact-time tests, choose WithoutQueueTimers "
            + "or DriveQueueTimers with a reason and an explicit TimeProvider.");
    }

    private sealed class TimerRefusingClock(TimeProvider clock, string fixture, string reason) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();
        public override TimeZoneInfo LocalTimeZone => clock.LocalTimeZone;
        public override long GetTimestamp() => clock.GetTimestamp();
        public override long TimestampFrequency => clock.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            throw new InvalidOperationException(
                $"{fixture} tried to create a queue timer under WithoutQueueTimers ({reason}). "
                + "Use an advancing clock for timed delivery or drive the registered queue timers explicitly.");
    }
}

/// <summary>
/// A clock on which nobody waits: <see cref="Task.Delay(TimeSpan, TimeProvider)"/> moves it on by the delay and is over at
/// once. The code under test passes the same moments as in a run that waits. In between the clock runs as fast as real
/// time, so a slow machine costs a test one second of its time per second, not five or twenty as on a scaled clock.
/// <para>
/// Only for a test in which one flow at a time waits on the clock: a second flow would see the time that the first one
/// skips as a stall. What a test wants to happen meanwhile it plans with <see cref="At"/>. A deadline
/// (<see cref="CancellationTokenSource"/>) skips nothing. It ends in real time, or when a delay passes its moment.
/// </para>
/// </summary>
internal sealed class SkippingTimeProvider(DateTimeOffset? start = null) : ScaledTimeProvider(1, start)
{
    private readonly object _gate = new();
    private readonly List<(DateTimeOffset Moment, Func<Task> Act)> _planned = [];
    private readonly List<Timer> _deadlines = [];
    private Timer? _delay;
    private TimeSpan _skipped;
    private string? _misuse;

    /// <summary>More than this in one test is a wait that never ends. The longest today is half an hour.</summary>
    internal static readonly TimeSpan MostToSkip = TimeSpan.FromHours(2);

    /// <summary>
    /// Fails when the clock refused a timer. A refused delay also throws where it starts, but there a background flow
    /// may only log it.
    /// </summary>
    public void ThrowIfMisused()
    {
        lock (_gate)
            if (_misuse is not null) throw new InvalidOperationException(_misuse);
    }

    /// <summary>
    /// Does <paramref name="act"/> when a delay takes the clock to <paramref name="moment"/>, before that delay is over.
    /// Without such a delay the task is never completed.
    /// </summary>
    public Task At(DateTimeOffset moment, Func<Task> act)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate) _planned.Add((moment, async () =>
        {
            try { await act(); done.SetResult(); }
            catch (Exception e) { done.SetException(e); }
        }));
        return done.Task;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        // Task.Delay and WaitAsync look alike here except for the private type of their promise. A limit of WaitAsync that
        // counted as a delay would be over at once.
        var isDelay = state?.GetType() is { Name: var name, DeclaringType: var outer }
            && outer == typeof(Task) && name.StartsWith("DelayPromise", StringComparison.Ordinal);
        if (period > TimeSpan.Zero || !isDelay && state is not CancellationTokenSource)
        {
            // It does not throw: a PeriodicTimer without a timer ends the process in its finalizer.
            lock (_gate)
                _misuse ??= $"A clock that skips delays knows Task.Delay and CancellationTokenSource, not {state?.GetType().Name ?? "a bare timer"}. "
                    + "Use QueueTestClock.Advancing.";
            return RealTimer(() => { });
        }
        var timer = new Timer(this, () => callback(state), isDeadline: !isDelay);
        timer.Change(dueTime, period);
        return timer;
    }

    private ITimer RealTimer(Action callback) =>
        base.CreateTimer(_ => callback(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    private async Task SkipAsync(Timer delay, DateTimeOffset until)
    {
        while (!delay.IsOver)
        {
            (DateTimeOffset Moment, Func<Task> Act) next;
            Timer? deadline;
            lock (_gate)
            {
                next = _planned.Where(p => p.Moment <= until).OrderBy(p => p.Moment).FirstOrDefault((until, null!));
                deadline = _deadlines.Where(d => d.Moment <= next.Moment).MinBy(d => d.Moment);
                if (deadline is not null) _deadlines.Remove(deadline);
                else _planned.Remove(next);
            }
            AdvanceTo(deadline?.Moment ?? next.Moment);
            if (deadline is not null) deadline.Fire();
            else if (next.Act is not null) await next.Act();
            else delay.Fire();
        }
    }

    private void AdvanceTo(DateTimeOffset moment)
    {
        var by = moment - GetUtcNow();
        if (by > TimeSpan.Zero) Advance(by);
    }

    private sealed class Timer : ITimer
    {
        private readonly SkippingTimeProvider _clock;
        private readonly Action _callback;
        private readonly bool _isDeadline;
        private readonly ITimer _real;
        private int _over;

        public Timer(SkippingTimeProvider clock, Action callback, bool isDeadline)
        {
            (_clock, _callback, _isDeadline) = (clock, callback, isDeadline);
            _real = clock.RealTimer(Fire);
        }

        public DateTimeOffset Moment { get; private set; }
        public bool IsOver => Volatile.Read(ref _over) != 0;

        public void Fire()
        {
            if (Interlocked.Exchange(ref _over, 1) == 0) _callback();
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_clock._gate) _clock._deadlines.Remove(this);
            if (dueTime <= TimeSpan.Zero) return _real.Change(dueTime, Timeout.InfiniteTimeSpan);
            Moment = _clock.GetUtcNow() + dueTime;
            if (!_isDeadline)
            {
                lock (_clock._gate)
                {
                    if (_clock._delay is { IsOver: false })
                        _clock._misuse = "Two flows wait on a clock that skips delays. It cannot tell who comes first. Use QueueTestClock.Advancing.";
                    else if ((_clock._skipped += dueTime) > MostToSkip)
                        _clock._misuse = $"The delays of this test add up to more than {MostToSkip}. A wait does not seem to end.";
                    _clock.ThrowIfMisused();
                    _clock._delay = this;
                }
                _ = Task.Run(() => _clock.SkipAsync(this, Moment));
                return true;
            }
            lock (_clock._gate) _clock._deadlines.Add(this);
            return _real.Change(dueTime, Timeout.InfiniteTimeSpan);
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _over, 1);
            lock (_clock._gate) _clock._deadlines.Remove(this);
            _real.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
