namespace Antiphon.Server.Application.Core;

/// <summary>How a loop logs one failure of a <see cref="FailureStreak"/>.</summary>
public enum FailureStreakLog
{
    /// <summary>A failure not yet seen in this streak: log it in full, with its stack.</summary>
    Full,

    /// <summary>A repeat, and <see cref="FailureStreak.RepeatEvery"/> has passed since the last line: one line, no stack.</summary>
    Summary,

    /// <summary>A repeat inside the window: debug at most.</summary>
    Quiet,
}

/// <summary>
/// GitHub #184: collapses a periodic loop's repeated failures, as the desktop capabilities probe already does. The first
/// failure of each kind in a streak is logged in full; the same failures again give one line, without a stack, once per
/// <see cref="RepeatEvery"/>; a success ends the streak, and the caller logs the recovery once. A failure's kind is its
/// innermost exception's type and message, so an unreachable address that alternates between a refused connection and
/// an open circuit gives two full lines, not one per tick. Not thread-safe: one loop owns one streak.
/// </summary>
public sealed class FailureStreak(TimeProvider clock, TimeSpan repeatEvery)
{
    public static readonly TimeSpan DefaultRepeatEvery = TimeSpan.FromMinutes(5);

    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private DateTimeOffset _lastLogged;

    public FailureStreak(TimeProvider? clock = null) : this(clock ?? TimeProvider.System, DefaultRepeatEvery)
    {
    }

    public TimeSpan RepeatEvery { get; } = repeatEvery;

    /// <summary>Consecutive failures in the current streak (0 after a success).</summary>
    public int Failures { get; private set; }

    /// <summary>The last failure's kind, for the summary line.</summary>
    public string? LastReason { get; private set; }

    public FailureStreakLog Fail(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var innermost = exception.GetBaseException();
        var reason = innermost.GetType().Name + ": " + innermost.Message;
        var now = clock.GetUtcNow();
        Failures++;
        LastReason = reason;
        if (_seen.Add(reason))
        {
            _lastLogged = now;
            return FailureStreakLog.Full;
        }

        if (now - _lastLogged < RepeatEvery)
            return FailureStreakLog.Quiet;
        _lastLogged = now;
        return FailureStreakLog.Summary;
    }

    /// <summary>Ends the streak. Returns how many failures it held: 0 when there was none, so nothing to log.</summary>
    public int Succeed()
    {
        var ended = Failures;
        Failures = 0;
        LastReason = null;
        _seen.Clear();
        return ended;
    }
}
