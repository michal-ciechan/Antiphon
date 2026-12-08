using Antiphon.Server.Api.Byoa;
using Antiphon.Server.Application.Dtos;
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
    }
}
