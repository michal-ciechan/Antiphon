using Antiphon.Server.Api.Byoa;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Screens;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// GitHub #238 (team home phase 4): screens. A PR's newest screens run with its before/after/diff screenshots and the visual check's
/// note, the run's files (the screenshots and the head Storybook build, opened live from the Screens tab), a manual run, region
/// comments and sending them to the building agent or the author.
/// </summary>
public static class ScreensEndpoints
{
    public static void MapScreensEndpoints(this WebApplication app)
    {
        app.MapGet("/api/screens", async (string repo, int pr, HttpContext http, ScreensService service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.ViewAsync(repo, pr, ct));
        }).WithTags("Team home");

        app.MapGet("/api/screens/runs/{id:guid}/files/{**path}", async (Guid id, string path, HttpContext http, ScreensService service,
            CancellationToken ct) =>
        {
            if (await service.FileAsync(id, path, ct) is not { } file)
                return Results.NotFound();
            // A run's files never change once written; the run id is in the path.
            http.Response.Headers.CacheControl = "private, max-age=86400";
            return Results.File(file.Path, file.ContentType, enableRangeProcessing: true);
        }).WithTags("Team home");

        app.MapPost("/api/screens/run", async (StartScreensRunRequest request, HttpContext http, ReviewViewer viewer, ScreensService service,
            CancellationToken ct) =>
        {
            ByoaRequest.RequireScope(http, ByoaScopes.ReviewsWrite);
            return Results.Ok(await service.StartAsync(request.Host ?? ReviewHost.GitHub, request.Repo.Trim(), request.PrNumber, viewer.Login, ct));
        }).WithTags("Team home");

        app.MapPost("/api/screens/comments", async (AddScreenCommentRequest request, HttpContext http, ReviewViewer viewer, ScreensService service,
            CancellationToken ct) =>
        {
            ByoaRequest.RequireScope(http, ByoaScopes.ReviewsWrite);
            return Results.Ok(await service.AddCommentAsync(request, viewer.Login, ct));
        }).WithTags("Team home");

        app.MapPost("/api/screens/send", async (SendScreenCommentsRequest request, HttpContext http, ReviewViewer viewer, ScreensService service,
            CancellationToken ct) =>
        {
            ByoaRequest.RequireScope(http, request.To?.Trim().ToLowerInvariant() == "agent" ? ByoaScopes.AgentsWrite : ByoaScopes.ReviewsWrite);
            return Results.Ok(await service.SendAsync(request, viewer.Login, ct));
        }).WithTags("Team home");
    }
}
