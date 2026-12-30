using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>Bounded observation for one broker process. Admission never waits for readers or expiry.</summary>
public sealed class BuildSlotHistory(TimeProvider time)
{
    internal static readonly TimeSpan Window = TimeSpan.FromDays(7);
    internal const int EventCapacity = 96 * 1024;
    private const int SampleCapacity = 7 * 24 * 60 + 1;

    private readonly DateTimeOffset _startedAt = time.GetUtcNow();
    private readonly Slot?[] _events = new Slot[EventCapacity];
    private sealed record Slot(long Position, BuildSlotHistoryEvent Event);
    private long _published;
    private long _dropped;
    private long _lastDroppedTicks;

    internal readonly object ReaderGate = new();
    private readonly Queue<BuildSlotHostMinute> _samples = new();
    private long _expired;

    internal Guid Requested(DateTimeOffset now, string label)
    {
        var id = Guid.NewGuid();
        Record(new(now, "requested", id, null, label));
        return id;
    }

    // The broker serializes all producers. Publish the immutable slot before advancing the end.
    // A snapshot overtaken by wraparound recognizes the replacement by its position.
    internal void Record(BuildSlotHistoryEvent entry)
    {
        var position = _published;
        var old = Interlocked.Exchange(ref _events[position % EventCapacity], new Slot(position, entry));
        if (old is not null && old.Event.AtUtc >= entry.AtUtc - Window)
        {
            Interlocked.Increment(ref _dropped);
            Volatile.Write(ref _lastDroppedTicks, old.Event.AtUtc.UtcTicks);
        }
        Volatile.Write(ref _published, position + 1);
    }

    internal void Sample(BuildSlotHostMinute sample)
    {
        var after = sample.AtUtc - Window;
        lock (ReaderGate)
        {
            var end = Volatile.Read(ref _published);
            _expired = Math.Max(_expired, end - EventCapacity);
            while (_expired < end)
            {
                ref var cell = ref _events[_expired % EventCapacity];
                var slot = Volatile.Read(ref cell);
                if (slot is null || slot.Event.AtUtc >= after)
                    break;
                // A concurrent wrap must keep its new record.
                Interlocked.CompareExchange(ref cell, null, slot);
                _expired++;
            }
            _samples.Enqueue(sample);
            while (_samples.Count > SampleCapacity || _samples.Peek().AtUtc < after)
                _samples.Dequeue();
        }
    }

    internal BuildSlotHistoryPage Read(DateTimeOffset from, DateTimeOffset to, DateTimeOffset now)
    {
        var retainedFrom = now - Window;
        if (_startedAt > retainedFrom)
            retainedFrom = _startedAt;
        var lowerBound = from > retainedFrom ? from : retainedFrom;

        lock (ReaderGate)
        {
            var events = new List<BuildSlotHistoryEvent>();
            var end = Volatile.Read(ref _published);
            var truncated = Volatile.Read(ref _lastDroppedTicks) >= lowerBound.UtcTicks;
            for (var i = Math.Max(_expired, end - EventCapacity); i < end; i++)
            {
                var slot = Volatile.Read(ref _events[i % EventCapacity]);
                if (slot?.Position != i)
                    truncated = true;
                else if (slot.Event.AtUtc >= lowerBound && slot.Event.AtUtc < to)
                    events.Add(slot.Event);
            }
            return new(_startedAt, retainedFrom, truncated, events,
                _samples.Where(sample => sample.AtUtc >= lowerBound && sample.AtUtc < to).ToArray(),
                Volatile.Read(ref _dropped));
        }
    }
}
