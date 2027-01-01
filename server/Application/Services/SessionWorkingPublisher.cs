using System.Threading.Channels;
using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2933: tells browsers when a session starts or stops working, so the agent lists refresh on the event instead of
/// polling every five seconds. <see cref="AgentSessionRuntime"/> notes the edge when a committed transcript page flips the
/// session's Working state; the lease hands it over after releasing the session's gate (<see cref="TryNotify"/> never
/// blocks), and this service sends <c>SessionWorkingChanged { sessionId }</c>. A hint only: a full queue or a failed send
/// drops it, and the lists' slow safety refresh covers the loss.
/// </summary>
public sealed class SessionWorkingPublisher(IEventBus events, ILogger<SessionWorkingPublisher>? logger = null) : BackgroundService
{
    public const string EventName = "SessionWorkingChanged";

    /// <summary>Hints waiting to be sent; one more is refused.</summary>
    public const int Capacity = 1024;

    // Wait mode with TryWrite never blocks and, unlike DropWrite (whose TryWrite answers true for a dropped item), answers
    // false for a hint the full queue refuses.
    private readonly Channel<Guid> _queue = Channel.CreateBounded<Guid>(new BoundedChannelOptions(Capacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
    });

    /// <summary>Queues the hint without waiting; false when the queue is full and the hint is dropped.</summary>
    public bool TryNotify(Guid sessionId)
    {
        if (_queue.Writer.TryWrite(sessionId)) return true;
        logger?.LogDebug("SessionWorkingChanged for {SessionId} was dropped: {Capacity} hints are waiting", sessionId, Capacity);
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var sessionId in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                try { await events.PublishToAllAsync(EventName, new { sessionId }, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception ex) { logger?.LogDebug(ex, "SessionWorkingChanged for {SessionId} was not sent", sessionId); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
