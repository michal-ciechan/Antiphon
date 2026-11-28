using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Messaging.Service;

internal static class OutboundOperationEndpoints
{
    public static void Map(WebApplication app)
    {
        // Telegram and other adapters may be unable to look up a lost send response by client ID.
        // An operator can bind independently verified native acceptance without calling the provider.
        app.MapGet("/api/channels/outbound-operations/unconfirmed", async (MessagingDbContext db, string? after, CancellationToken ct) =>
        {
            var page = await db.GatewayOutboundOperations.AsNoTracking()
                .Where(o => o.AcceptedAt == null && (after == null || string.Compare(o.Id, after) > 0))
                .OrderBy(o => o.Id).Take(100).ToListAsync(ct);
            return Results.Ok(page.Select(o => new { o.Id, o.Channel, o.ConversationId, o.StartedAt,
                answeredMessageIds = JsonSerializer.Deserialize<string[]>(o.AnsweredMessageIdsJson) }));
        });
        app.MapPost("/api/channels/outbound-operations/confirm", async (ConfirmOperation request, MessagingDbContext db,
            EfInboxReceiptStore store, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.ProviderMessageId)) return Results.BadRequest();
            var op = await db.GatewayOutboundOperations.AsNoTracking().SingleOrDefaultAsync(o => o.Id == request.OperationId
                && o.Channel == request.Channel && o.ConversationId == request.ConversationId, ct);
            if (op is null) return Results.NotFound();
            return await store.ConfirmSendAsync(op.Id, SendResult.Sent(request.ProviderMessageId), ct)
                ? Results.NoContent() : Results.Conflict();
        });
    }
}

internal sealed record ConfirmOperation(string OperationId, string Channel, string? ConversationId, string ProviderMessageId);
