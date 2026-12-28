using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// In-memory mock IEventBus that captures published events for test assertions.
/// </summary>
public class MockEventBus : IEventBus
{
    private readonly object _gate = new();
    private readonly List<PublishedEvent> _events = [];
    public string? ThrowOnceOnEvent { get; set; }
    public Func<Task>? OnSessionStarted { get; set; }
    /// <summary>When set, <see cref="ThrowOnceOnEvent"/> throws this instead of InvalidOperationException.</summary>
    public Exception? ThrowOnce { get; set; }
    private int _threw;

    public IReadOnlyList<PublishedEvent> PublishedEvents
    {
        get
        {
            lock (_gate)
                return _events.ToList();
        }
    }

    public Task PublishToGroupAsync(string group, string eventName, object payload, CancellationToken ct = default)
    {
        MaybeThrow(eventName);
        lock (_gate)
            _events.Add(new PublishedEvent(group, eventName, payload));
        return eventName == "SessionStarted" && OnSessionStarted is { } started
            ? started() : Task.CompletedTask;
    }

    public Task PublishToAllAsync(string eventName, object payload, CancellationToken ct = default)
    {
        MaybeThrow(eventName);
        lock (_gate)
            _events.Add(new PublishedEvent(null, eventName, payload));
        return Task.CompletedTask;
    }

    private void MaybeThrow(string eventName)
    {
        if (ThrowOnceOnEvent is { } name
            && string.Equals(name, eventName, StringComparison.Ordinal)
            && Interlocked.Exchange(ref _threw, 1) == 0)
        {
            throw ThrowOnce ?? new InvalidOperationException($"MockEventBus throw-once on {eventName}");
        }
    }

    public void Clear()
    {
        lock (_gate)
            _events.Clear();
    }

    public record PublishedEvent(string? Group, string EventName, object Payload);
}
