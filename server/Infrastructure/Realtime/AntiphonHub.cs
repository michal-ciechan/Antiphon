using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Serilog;

namespace Antiphon.Server.Infrastructure.Realtime;

/// <summary>
/// Single SignalR hub for all real-time communication.
/// Clients join/leave groups to receive targeted events.
/// Services NEVER call this hub directly — they use IEventBus.
/// </summary>
public class AntiphonHub : Hub
{
    private static readonly Serilog.ILogger _logger = Log.ForContext<AntiphonHub>();
    private readonly IAuditService _auditService;
    private readonly AgentChannelService _agentChannelService;
    private readonly IOptionsMonitor<ReviewSettings> _review;
    internal const string OperatorBroadcastGroup = "antiphon:operator:broadcast";
    private const string OperatorResourcePrefix = "antiphon:operator:resource:";

    public AntiphonHub(IAuditService auditService, AgentChannelService agentChannelService, IOptionsMonitor<ReviewSettings> review)
    {
        _auditService = auditService;
        _agentChannelService = agentChannelService;
        _review = review;
    }

    public async Task JoinGroup(string groupName)
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, RequireResourceGroup(groupName));
        _logger.Information("Connection {ConnectionId} joined group {Group}", Context.ConnectionId, groupName);
    }

    public async Task LeaveGroup(string groupName)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, RequireResourceGroup(groupName));
        _logger.Information("Connection {ConnectionId} left group {Group}", Context.ConnectionId, groupName);
    }

    public async Task JoinCard(Guid cardId)
    {
        var groupName = AgentChannelGroups.Card(cardId);
        await Groups.AddToGroupAsync(Context.ConnectionId, RequireResourceGroup(groupName));
        _logger.Information("Connection {ConnectionId} joined agent card group {Group}", Context.ConnectionId, groupName);
    }

    public async Task LeaveCard(Guid cardId)
    {
        var groupName = AgentChannelGroups.Card(cardId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, RequireResourceGroup(groupName));
        _logger.Information("Connection {ConnectionId} left agent card group {Group}", Context.ConnectionId, groupName);
    }

    public async Task SendAsync(Guid targetSessionId, ChannelMessageRequest request)
    {
        RequireInstanceScope();
        await _agentChannelService.SendToSessionAsync(
            sourceSessionId: null,
            targetSessionId,
            request.Message,
            Context.ConnectionAborted);
    }

    public async Task<SpawnCardResult> DelegateCard(ChannelDelegateCardRequest request)
    {
        RequireInstanceScope();
        return await _agentChannelService.DelegateCardAsync(request, Context.ConnectionAborted);
    }

    public override async Task OnConnectedAsync()
    {
        if (HasOperatorGrant)
            await Groups.AddToGroupAsync(Context.ConnectionId, OperatorBroadcastGroup);
        _logger.Information("Client connected: {ConnectionId}", Context.ConnectionId);
        await base.OnConnectedAsync();
    }

    private bool HasOperatorGrant =>
        Context.User?.Identity is { IsAuthenticated: true, AuthenticationType: ReviewViewer.AuthScheme }
        && Context.User.HasClaim(ReviewViewer.AllReposClaim, "true");

    private void RequireInstanceScope()
    {
        if (_review.CurrentValue.Auth.IsGitHub && !HasOperatorGrant)
            throw new HubException("This operation requires instance-wide access.");
    }

    private string RequireResourceGroup(string groupName)
    {
        RequireInstanceScope();
        if (groupName == OperatorBroadcastGroup || groupName.StartsWith(OperatorResourcePrefix, StringComparison.Ordinal))
            throw new HubException("This group is managed by the server.");
        return _review.CurrentValue.Auth.IsGitHub ? OperatorResourceGroup(groupName) : groupName;
    }

    internal static string OperatorResourceGroup(string name) => OperatorResourcePrefix + name;

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        _logger.Information("Client disconnected: {ConnectionId}, Exception: {Exception}",
            Context.ConnectionId, exception?.Message);

        await _auditService.RecordEventAsync(
            AuditEventType.SessionDisconnected,
            workflowId: null,
            stageId: null,
            stageExecutionId: null,
            summary: $"Client disconnected: {Context.ConnectionId}",
            clientIp: null,
            userId: null,
            gitTagName: null,
            fullContentJson: null,
            CancellationToken.None
        );

        await base.OnDisconnectedAsync(exception);
    }
}
