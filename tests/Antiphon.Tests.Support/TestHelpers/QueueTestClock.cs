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
