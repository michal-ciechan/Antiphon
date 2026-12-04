using System.Threading.Channels;

namespace Antiphon.SessionRunner;

// Moved verbatim from SessionRunnerRuntime.cs (Herdr/Codex extraction slice 15): the runner and the Codex
// transcript tailer (src/Antiphon.SessionRunner.Codex) both publish on it.
public sealed class SessionRunnerEventHub
{
    private readonly object _gate = new();
    private readonly List<Subscriber> _subscribers = [];

    public ChannelReader<RunnerServerSentEvent> Subscribe(CancellationToken ct) =>
        Add(new Subscriber(Channel.CreateUnbounded<RunnerServerSentEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        })), ct);

    public ChannelReader<RunnerServerSentEvent> SubscribeBounded(
        int maxEvents, int maxBytes, Action onOverflow, CancellationToken ct)
    {
        if (maxEvents <= 0 || maxBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxEvents), "Bounded subscription limits must be positive.");
        var channel = Channel.CreateBounded<RunnerServerSentEvent>(new BoundedChannelOptions(maxEvents)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false
        });
        return Add(new Subscriber(channel, maxEvents, maxBytes, onOverflow), ct);
    }

    private ChannelReader<RunnerServerSentEvent> Add(Subscriber subscriber, CancellationToken ct)
    {
        lock (_gate)
            _subscribers.Add(subscriber);

        ct.Register(() =>
        {
            lock (_gate)
                _subscribers.Remove(subscriber);
            subscriber.Close();
        });

        return subscriber.Reader;
    }

    public void Publish<T>(string eventName, T payload)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(payload);
        var evt = new RunnerServerSentEvent(eventName, json);
        var bytes = MeasuredBytes(eventName, json);
        Subscriber[] subscribers;
        lock (_gate)
            subscribers = [.. _subscribers];

        foreach (var subscriber in subscribers)
            subscriber.Accept(evt, bytes);
    }

    internal static int MeasuredBytes(string eventName, string json) =>
        System.Text.Encoding.UTF8.GetByteCount(json) + eventName.Length;

    private sealed class Subscriber
    {
        // CARD-0655: queue depth, not a lifetime total. The phone-home event loop releases each
        // event after it is sent, and closing the subscription releases every event still queued.
        // A lifetime counter overflowed every live connection at MaxPendingEvents.
        private readonly object _io = new();
        private int _count;
        private int _bytes;
        private int _overflowed;
        private bool _closed;

        public Subscriber(Channel<RunnerServerSentEvent> channel)
        {
            Channel = channel;
            Reader = channel.Reader;
        }

        public Subscriber(Channel<RunnerServerSentEvent> channel, int maxEvents, int maxBytes, Action onOverflow)
        {
            Channel = channel;
            MaxEvents = maxEvents;
            MaxBytes = maxBytes;
            OnOverflow = onOverflow;
            Reader = new EventLease(channel.Reader, this);
        }

        public Channel<RunnerServerSentEvent> Channel { get; }
        public ChannelReader<RunnerServerSentEvent> Reader { get; }
        public Action? OnOverflow { get; }
        private int? MaxEvents { get; }
        private int? MaxBytes { get; }
        public int PendingEvents => Volatile.Read(ref _count);
        public int PendingBytes => Volatile.Read(ref _bytes);

        internal void Accept(RunnerServerSentEvent evt, int bytes)
        {
            Action? overflow = null;
            lock (_io)
            {
                if (_closed)
                    return;

                var bounded = TryReserve(bytes, out var overflowed);
                if (bounded && overflowed)
                {
                    Channel.Writer.TryComplete();
                    overflow = OnOverflow;
                }
                else if (!Channel.Writer.TryWrite(evt) && bounded)
                {
                    // A completed writer rejects the write. Give the reservation back so the
                    // depth stays equal to events actually queued.
                    Release(bytes);
                }
            }

            overflow?.Invoke();
        }

        internal void Close()
        {
            lock (_io)
            {
                if (_closed)
                    return;
                _closed = true;
                Channel.Writer.TryComplete();
                DrainUnread();
            }
        }

        internal void ReleaseUnread()
        {
            lock (_io)
                DrainUnread();
        }

        internal bool TryRead(out RunnerServerSentEvent item)
        {
            lock (_io)
                return Channel.Reader.TryRead(out item!);
        }

        // Publish, the consumer read, and this drain share _io, so a queued event is released
        // either by the consumer or here, and a publisher cannot reserve after close.
        private void DrainUnread()
        {
            if (MaxEvents is null)
                return;

            while (Channel.Reader.TryRead(out var evt))
                Release(MeasuredBytes(evt.EventName, evt.Json));
        }

        public bool TryReserve(int incomingBytes, out bool overflowed)
        {
            overflowed = false;
            if (MaxEvents is null || MaxBytes is null)
                return false;

            if (Volatile.Read(ref _overflowed) != 0)
            {
                overflowed = true;
                return true;
            }

            var maxEvents = MaxEvents.Value;
            var maxBytes = MaxBytes.Value;
            // Same shape as PhoneHomeLiveConnection: observe the depth, then Interlocked-account the event.
            if (Volatile.Read(ref _count) + 1 > maxEvents
                || (long)Volatile.Read(ref _bytes) + incomingBytes > maxBytes)
            {
                Interlocked.Exchange(ref _overflowed, 1);
                overflowed = true;
                return true;
            }

            var newCount = Interlocked.Increment(ref _count);
            var newBytes = Interlocked.Add(ref _bytes, incomingBytes);
            if (newCount > maxEvents || newBytes > maxBytes)
            {
                Interlocked.Decrement(ref _count);
                Interlocked.Add(ref _bytes, -incomingBytes);
                Interlocked.Exchange(ref _overflowed, 1);
                overflowed = true;
                return true;
            }

            return true;
        }

        public void Release(int releasedBytes)
        {
            Interlocked.Decrement(ref _count);
            Interlocked.Add(ref _bytes, -releasedBytes);
        }

        private sealed class EventLease(ChannelReader<RunnerServerSentEvent> inner, Subscriber owner)
            : ChannelReader<RunnerServerSentEvent>, ISessionRunnerEventLease
        {
            public int PendingEvents => owner.PendingEvents;
            public int PendingBytes => owner.PendingBytes;

            public void Release(RunnerServerSentEvent evt) =>
                owner.Release(MeasuredBytes(evt.EventName, evt.Json));

            public void ReleaseUnread() => owner.ReleaseUnread();

            public override bool TryRead(out RunnerServerSentEvent item) => owner.TryRead(out item);

            public override Task Completion => inner.Completion;
            public override bool CanCount => inner.CanCount;
            public override bool CanPeek => inner.CanPeek;
            public override int Count => inner.Count;
            public override bool TryPeek(out RunnerServerSentEvent item) => inner.TryPeek(out item!);
            public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) =>
                inner.WaitToReadAsync(cancellationToken);
        }
    }
}

/// <summary>Bounded hub subscription. The consumer releases each event after it has been sent.</summary>
internal interface ISessionRunnerEventLease
{
    int PendingEvents { get; }
    int PendingBytes { get; }
    void Release(RunnerServerSentEvent evt);

    /// <summary>Releases every event still queued. Idempotent with <see cref="Release"/> of an event already read.</summary>
    void ReleaseUnread();
}
