using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>Bounded observation for one broker process. Admission never reads the history.</summary>
public sealed class BuildSlotHistory(TimeProvider time)
{
    internal static readonly TimeSpan Window = TimeSpan.FromDays(7);
    internal const int EventCapacity = 96 * 1024;
    private const int SampleCapacity = 7 * 24 * 60 + 1;
    private const int LabelLength = 160;

    private readonly DateTimeOffset _startedAt = time.GetUtcNow();
    internal readonly object ReaderGate = new();
    private readonly Queue<BuildSlotHistoryEvent> _events = new();
    private readonly Queue<BuildSlotHostMinute> _samples = new();
    private DateTimeOffset? _lastEvictedEvent;

    internal Guid Requested(DateTimeOffset now, string label)
    {
        var id = Guid.NewGuid();
        Record(new(now, "requested", id, null, label));
        return id;
    }

    internal void Record(BuildSlotHistoryEvent entry)
    {
        if (entry.Label.Length > LabelLength)
            entry = entry with { Label = entry.Label[..LabelLength] };
        lock (ReaderGate)
        {
            _events.Enqueue(entry);
            if (_events.Count > EventCapacity)
                _lastEvictedEvent = _events.Dequeue().AtUtc;
        }
    }

    internal void Sample(BuildSlotHostMinute sample)
    {
        var after = sample.AtUtc - Window;
        lock (ReaderGate)
        {
            while (_events.TryPeek(out var entry) && entry.AtUtc < after)
                _events.Dequeue();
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

        BuildSlotHistoryEvent[] events;
        BuildSlotHostMinute[] samples;
        bool truncated;
        lock (ReaderGate)
        {
            events = _events.ToArray();
            samples = _samples.ToArray();
            truncated = _lastEvictedEvent >= lowerBound;
        }

        return new(_startedAt, retainedFrom, truncated,
            events.Where(entry => entry.AtUtc >= lowerBound && entry.AtUtc < to).ToArray(),
            samples.Where(sample => sample.AtUtc >= lowerBound && sample.AtUtc < to).ToArray());
    }
}
