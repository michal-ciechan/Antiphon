using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Messaging.Client;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api.Endpoints;

public static class ChannelEndpoints
{
    public static void MapChannelEndpoints(this WebApplication app)
    {
        var channels = app.MapGroup("/api/channels")
            .WithTags("Channels");

        channels.MapGet("/consumer", (
            IOptions<AntiphonMessagingOptions> messaging,
            IOptions<ChannelBridgeSettings> bridge) =>
            Results.Ok(ChannelConsumerIdentityDto.From(messaging.Value, bridge.Value)));

        channels.MapGet("/", async (
            ChatChannelService service,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await service.GetAllAsync(cancellationToken));
        });

        // CARD-1716 heartbeat: the inbound wake worker's last completed pass (null until one completes).
        channels.MapGet("/wake-worker", (ChannelInboundWakeSignal wake) =>
            Results.Ok(new { lastPass = wake.LastPass }));

        channels.MapGet("/operator-alerts", async (AppDbContext db, IOptions<ChannelBridgeSettings> settings,
            Guid? after, CancellationToken ct) => Results.Ok(await ChannelBridgeService.OpenOperatorAlertsAsync(
                db, settings.Value.ProviderReceiptActivationAtUtc, after, ct)));

        channels.MapGet("/outbound-profiles", (ChatChannelService service) =>
            Results.Ok(service.GetOutboundProfiles()));

        channels.MapPost("/outbound-deliveries/{id:guid}/retry", async (
            Guid id, RetryUncertainOutboundRequest request, ChannelOutboundService service,
            CancellationToken cancellationToken) =>
        {
            await service.RetryUncertainAsync(id, request.AcknowledgePossibleDuplicate,
                cancellationToken);
            return Results.Accepted();
        });

        channels.MapPost("/outbound-deliveries/{id:guid}/resume", async (
            Guid id, ChannelOutboundService service, CancellationToken cancellationToken) =>
        {
            await service.ResumeHeldAsync(id, cancellationToken);
            return Results.Accepted();
        });

        channels.MapPatch("/{id:guid}", async (
            Guid id,
            UpdateChatChannelRequest request,
            ChatChannelService service,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await service.UpdateAsync(id, request, cancellationToken));
        });

        // CARD-0171: there is deliberately NO generic POST /{id}/send. ChatChannelService.SendAsync
        // is the primitive, and the server composes and addresses its own messages
        // (TrackerSyncNotifier). A text-to-any-channel megaphone with no audit row is a feature
        // that deserves its own card if it is ever wanted.
    }
}

public sealed record RetryUncertainOutboundRequest(bool AcknowledgePossibleDuplicate);
