namespace Antiphon.Server.Application.Core;

/// <summary>
/// GitHub #188: when this server process started, and the catch-up window after it in which an attempt's end counts as
/// one that happened while the server was down. The server cannot see a seat die while it is down: a seat that ended
/// during an AppHost outage is recorded Failed by the first reconciliation (or the replayed runner exit) after the
/// server comes back. Such an attempt started under an earlier server process and its <c>EndedAt</c> (the time the
/// server recorded the end) falls inside the window. It is the server's outage, so it does not count toward the Herdr
/// failure hold and is charged as infrastructure, never as a failed resume. Production registers the process start time
/// and <c>Supervision:ServerOutageCatchUpMinutes</c> (0 turns the rule off); a service built without one never applies it.
/// </summary>
public sealed class ServerBootClock
{
    public ServerBootClock(DateTime startedAtUtc, TimeSpan catchUpWindow)
    {
        StartedAtUtc = DateTime.SpecifyKind(startedAtUtc.Kind == DateTimeKind.Local ? startedAtUtc.ToUniversalTime() : startedAtUtc,
            DateTimeKind.Utc);
        CatchUpWindow = catchUpWindow < TimeSpan.Zero ? TimeSpan.Zero : catchUpWindow;
    }

    /// <summary>When this server process started (UTC).</summary>
    public DateTime StartedAtUtc { get; }

    /// <summary>How long after the start an end recorded counts as one that happened while the server was down.</summary>
    public TimeSpan CatchUpWindow { get; }

    /// <summary>
    /// True when the attempt started before this server process and the server recorded its end within the catch-up
    /// window after the start: it ended while no server was watching it.
    /// </summary>
    public bool EndedWhileServerDown(DateTime attemptStartedAt, DateTime? endedAt) =>
        CatchUpWindow > TimeSpan.Zero
        && endedAt is { } ended
        && attemptStartedAt < StartedAtUtc
        && ended >= StartedAtUtc
        && ended - StartedAtUtc <= CatchUpWindow;
}
