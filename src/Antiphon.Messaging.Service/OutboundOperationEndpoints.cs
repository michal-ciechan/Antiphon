using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Messaging.Service;

internal static class OutboundOperationEndpoints
{
    public static void Map(WebApplication app)
    {
        var operations = app.MapGroup("/api/channels/outbound-operations");
        operations.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var actor = await ReadOperatorAsync(http.Request, app.Configuration, http.RequestAborted);
            if (actor is null) return Results.Unauthorized();
            http.Items[typeof(OutboundOperationEndpoints)] = actor;
            return await next(context);
        });

        operations.MapGet("/unconfirmed", async (MessagingDbContext db, string? after, CancellationToken ct) =>
        {
            var page = await db.GatewayOutboundOperations.AsNoTracking()
                .Where(o => o.State != OutboundOperationState.Confirmed && (after == null || string.Compare(o.Id, after) > 0))
                .OrderBy(o => o.Id).Take(100).Select(o => new { o.Id, o.Channel, o.ConversationId, o.StartedAt, o.State, o.AttemptGeneration,
                    o.UncertainAt, o.RetryRequestedAt, HasPayload = o.ReplyJson != null, o.AnsweredMessageIdsJson }).ToListAsync(ct);
            return Results.Ok(page.Select(o => new { o.Id, o.Channel, o.ConversationId, o.StartedAt, o.State, o.AttemptGeneration,
                o.UncertainAt, o.RetryRequestedAt,
                canRetry = o.HasPayload && o.State is (OutboundOperationState.Rejected or OutboundOperationState.Uncertain),
                answeredMessageIds = JsonSerializer.Deserialize<string[]>(o.AnsweredMessageIdsJson) }));
        });
        operations.MapPost("/confirm", async (ConfirmOperation request, HttpContext http, MessagingDbContext db,
            EfInboxReceiptStore store, CancellationToken ct) =>
        {
            if (!ValidReason(request.Reason) || string.IsNullOrWhiteSpace(request.ProviderMessageId)
                || request.ProviderMessageId.Length > 200)
                return Results.BadRequest();
            if (!await MatchesRouteAsync(db, request.OperationId, request.Channel, request.ConversationId, ct))
                return Results.NotFound();
            return await store.ConfirmSendAsync(request, Actor(http), ct)
                ? Results.NoContent() : Results.Conflict();
        });
        operations.MapPost("/retry-verified-no-send", async (RetryOperation request, HttpContext http,
            MessagingDbContext db, EfInboxReceiptStore store, CancellationToken ct) =>
        {
            if (!ValidReason(request.Reason) || request.AttemptGeneration is null or < 0) return Results.BadRequest();
            if (!await MatchesRouteAsync(db, request.OperationId, request.Channel, request.ConversationId, ct))
                return Results.NotFound();
            return await store.RetryVerifiedNoSendAsync(request, Actor(http), ct)
                ? Results.Accepted() : Results.Conflict();
        });
    }

    private static string Actor(HttpContext http) => (string)http.Items[typeof(OutboundOperationEndpoints)]!;

    private static bool ValidReason(string? reason) => !string.IsNullOrWhiteSpace(reason) && reason.Length <= 1000;

    private static Task<bool> MatchesRouteAsync(MessagingDbContext db, string id, string channel,
        string? conversation, CancellationToken ct) =>
        db.GatewayOutboundOperations.AnyAsync(o => o.Id == id && o.Channel == channel && o.ConversationId == conversation, ct);

    private static async Task<string?> ReadOperatorAsync(HttpRequest request, IConfiguration configuration, CancellationToken ct)
    {
        var name = request.Headers["X-Antiphon-Operator"].ToString();
        var offered = request.Headers["X-Antiphon-Operator-Token"].ToString();
        if (string.IsNullOrWhiteSpace(name) || offered.Length != 64) return null;
        var credential = configuration.GetSection("OutboundRecovery:Operators").GetChildren()
            .FirstOrDefault(c => string.Equals(c.Key, name, StringComparison.OrdinalIgnoreCase));
        var path = credential?["TokenPath"];
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) return null;
        try
        {
            var expected = (await File.ReadAllTextAsync(path, ct)).Trim();
            return expected.Length == 64 && expected.All(Uri.IsHexDigit)
                && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(offered))
                ? credential!.Key : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}

internal sealed record ConfirmOperation(string OperationId, string Channel, string? ConversationId,
    string ProviderMessageId, string? Reason);
internal sealed record RetryOperation(string OperationId, string Channel, string? ConversationId, string? Reason,
    long? AttemptGeneration);
