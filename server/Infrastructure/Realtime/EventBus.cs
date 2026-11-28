using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Serilog;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Infrastructure.Realtime;

/// <summary>
/// Routes events to SignalR groups via IHubContext.
/// This is the only class that touches SignalR directly — services use IEventBus.
/// </summary>
public class EventBus : IEventBus
{
    private readonly IHubContext<AntiphonHub> _hubContext;
    private readonly IOptionsMonitor<ReviewSettings> _review;
    private readonly CardFileBoardLookup? _boardLookup;
    private static readonly Serilog.ILogger _logger = Log.ForContext<EventBus>();

    public EventBus(IHubContext<AntiphonHub> hubContext, IOptionsMonitor<ReviewSettings> review, CardFileBoardLookup? boardLookup = null)
    {
        _hubContext = hubContext;
        _review = review;
        _boardLookup = boardLookup;
    }

    public async Task PublishToGroupAsync(string group, string eventName, object payload, CancellationToken ct = default)
    {
        if (eventName == "BoardChanged") _boardLookup?.Invalidate();
        _logger.Debug("Publishing {Event} to group {Group}", eventName, group);
        var recipients = _review.CurrentValue.Auth.IsGitHub ? AntiphonHub.OperatorResourceGroup(group) : group;
        await _hubContext.Clients.Group(recipients).SendAsync(eventName, payload, ct);
    }

    public async Task PublishToAllAsync(string eventName, object payload, CancellationToken ct = default)
    {
        if (eventName == "BoardChanged") _boardLookup?.Invalidate();
        var gitHubMode = _review.CurrentValue.Auth.IsGitHub;
        var reviewNotification = eventName == ReviewService.RunChangedEvent;
        if (reviewNotification && gitHubMode)
            payload = new { };
        _logger.Debug("Publishing {Event} to all clients", eventName);
        var recipients = gitHubMode && !reviewNotification
            ? _hubContext.Clients.Group(AntiphonHub.OperatorBroadcastGroup)
            : _hubContext.Clients.All;
        await recipients.SendAsync(eventName, payload, ct);
    }
}
