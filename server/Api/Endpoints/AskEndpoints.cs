using Antiphon.Server.Api.Byoa;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// GitHub #183: the asks inbox (docs/features/015-actionable-asks/design.md): the signed-in person's asks, one ask with its thread,
/// acting on it (a command as typed or a button), an agent's reply into the thread, and an agent asking people a question.
/// </summary>
public static class AskEndpoints
{
    public static void MapAskEndpoints(this WebApplication app)
    {
        var asks = app.MapGroup("/api/asks").WithTags("Asks");
        asks.MapGet("/", async (string? state, int? limit, HttpContext http, AskService service, ReviewViewer viewer, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.ListAsync(viewer.Login, state, limit, ct));
        });
        asks.MapPost("/", async (CreateAskRequest request, AskService service, ReviewViewer viewer, CancellationToken ct) =>
        {
            var created = await service.CreateAsync(request, viewer.Login, ct);
            return Results.Created($"/api/asks/{created.Id}", created);
        });
        asks.MapGet("/{id:guid}", async (Guid id, HttpContext http, AskService service, ReviewViewer viewer, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.GetAsync(id, viewer.Login, ct));
        });
        asks.MapPost("/{id:guid}/act", async (Guid id, AskActRequest request, HttpContext http, AskService service, ReviewViewer viewer,
            CancellationToken ct) =>
            Results.Ok(await service.ActAsync(id, viewer.Login, request, scope => ByoaRequest.RequireScope(http, scope), ct)));
        asks.MapPost("/{id:guid}/reply", async (Guid id, AskReplyRequest request, AskService service, ReviewViewer viewer, CancellationToken ct) =>
            Results.Ok(await service.ReplyAsync(id, viewer.Login, request, ct)));

        // GitHub #183 phase 2: linked chat accounts. The code is shown once and sent as /link <code> from the chat account.
        asks.MapGet("/links", async (bool? all, HttpContext http, AskChatService chat, ReviewViewer viewer, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await chat.ListLinksAsync(viewer.Login, all == true, ct));
        });
        asks.MapPost("/links/code", async (HttpContext http, AskChatService chat, ReviewViewer viewer, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await chat.CreateCodeAsync(viewer.Login, ct));
        });
        // GitHub #225: an instance administrator links a chat account directly, for a host where nobody can message the bot.
        asks.MapPost("/links", async (CreateChatLinkRequest request, AskChatService chat, ReviewReadScope reads, ReviewViewer viewer,
            CancellationToken ct) =>
        {
            if (!ReviewService.IsCredentialAdmin(reads, viewer))
                throw new ForbiddenException("Linking a chat account for a login needs an instance administrator (instance-wide review access, "
                    + "on Review:WorkflowEditors when that list is set, not a BYOA key).", "ask_link_admin_required");
            var link = await chat.AddLinkByAdminAsync(request, viewer.Login, ct);
            return Results.Created($"/api/asks/links/{link.Id:D}", link);
        });
        asks.MapPut("/links/{id:guid}", async (Guid id, UpdateChatLinkRequest request, AskChatService chat, ReviewViewer viewer, CancellationToken ct) =>
            Results.Ok(await chat.SetEnabledAsync(id, viewer.Login, request.Enabled, ct)));
        asks.MapDelete("/links/{id:guid}", async (Guid id, AskChatService chat, ReviewViewer viewer, CancellationToken ct) =>
        {
            await chat.RevokeAsync(id, viewer.Login, ct);
            return Results.NoContent();
        });

        // GitHub #183 phase 3: the viewer's ask preferences (the opt-out of findings sent to PR authors).
        asks.MapGet("/preferences", async (HttpContext http, AskService service, ReviewViewer viewer, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.GetPreferencesAsync(viewer.Login, ct));
        });
        asks.MapPut("/preferences", async (UpdateAskPreferencesRequest request, AskService service, ReviewViewer viewer, CancellationToken ct) =>
            Results.Ok(await service.SetPreferencesAsync(viewer.Login, request, ct)));

        // GitHub #183 grill Q8: a test ask to the viewer's linked chat accounts through the configured gateway, hop by hop.
        asks.MapPost("/smoke-test", async (AskSmokeTestRequest? request, HttpContext http, AskChatService chat, ReviewViewer viewer, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await chat.SmokeTestAsync(viewer.Login, request?.WaitSeconds, ct));
        });
    }
}
