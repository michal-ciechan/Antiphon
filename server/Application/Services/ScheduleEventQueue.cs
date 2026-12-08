using System.Threading.Channels;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #185: the hand-off between event sources (card and task saves, review runs and gates, pull request pushes, asks
/// answered or expired (GitHub #183)) and the schedule sweep, which drains it each tick and arms the event schedules that match.
/// Bounded and dropping the oldest: a burst of events nobody waits for must not grow without limit, and arming only needs
/// the latest event per schedule.
/// </summary>
public sealed class ScheduleEventQueue : IScheduleEventSink
{
    public const int Capacity = 10_000;

    private readonly Channel<ScheduleEvent> _channel = Channel.CreateBounded<ScheduleEvent>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = false });

    public void Raise(ScheduleEvent evt) => _channel.Writer.TryWrite(evt);

    public int PendingCount => _channel.Reader.Count;

    /// <summary>Everything raised so far, oldest first.</summary>
    public List<ScheduleEvent> Drain()
    {
        var events = new List<ScheduleEvent>();
        while (_channel.Reader.TryRead(out var evt))
            events.Add(evt);
        return events;
    }
}
