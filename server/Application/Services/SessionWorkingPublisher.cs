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

    private readonly Channel<Guid> _queue = Channel.CreateBounded<Guid>(new BoundedChannelOptions(1024)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });

    /// <summary>Queues the hint; false when the queue is full (dropped).</summary>
    public bool TryNotify(Guid sessionId) => _queue.Writer.TryWrite(sessionId);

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
