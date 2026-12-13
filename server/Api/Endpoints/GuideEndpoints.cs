using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// GitHub #241: the Guides page (docs/features/017-team-home/design.md "Onboarding and guides as built"). The configuration guides
/// themselves are Markdown at <c>/byoa/{id}.md</c> (ByoaEndpoints); these routes list them with the repos Antiphon follows, and write a
/// guide's copy prompt. Open to a sign-in that reaches only reviews, so a new teammate can find them; such a sign-in sees no repos.
/// </summary>
public static class GuideEndpoints
{
    public static void MapGuideEndpoints(this WebApplication app)
    {
        var guides = app.MapGroup("/api/guides").WithTags("Guides").WithMetadata(new RepositoryReviewEndpoint());

        guides.MapGet("/", async (HttpContext http, ReviewViewer viewer, IOptions<ReviewSettings> review, GuidesService service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.ListAsync(viewer, ByoaEndpoints.BaseUrl(http, review.Value, null), ct));
        });

        // GitHub #244: the home page's first-day Set up checklist, and the person's own choice to hide it.
        guides.MapGet("/setup", async (HttpContext http, ReviewViewer viewer, IOptions<ReviewSettings> review, GuideSetupService service,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.GetAsync(viewer, ByoaEndpoints.BaseUrl(http, review.Value, null), ct));
        });

        guides.MapPut("/setup", async (GuideSetupRequest request, HttpContext http, ReviewViewer viewer, IOptions<ReviewSettings> review,
            GuideSetupService service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.SetDismissedAsync(viewer, request, ByoaEndpoints.BaseUrl(http, review.Value, null), ct));
        });

        guides.MapGet("/{id}/prompt", async (string id, string? repo, ReviewHost? host, HttpContext http, ReviewViewer viewer,
            IOptions<ReviewSettings> review, GuidesService service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.PromptAsync(id, repo, host ?? ReviewHost.GitHub, viewer, ByoaEndpoints.BaseUrl(http, review.Value, null), ct));
        });

        // GitHub #242: check a configuration file from its text, before it is pushed. Reads nothing stored and no repo, so any BYOA key and
        // a sign-in that reaches only reviews may call it.
        app.MapPost("/api/config/check", (ConfigCheckRequest request, HttpContext http, ConfigCheckService service) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(service.Check(request));
        }).WithTags("Guides").WithMetadata(new RepositoryReviewEndpoint());
    }
}
