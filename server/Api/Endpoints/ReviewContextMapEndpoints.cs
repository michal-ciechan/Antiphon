using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Review;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// GitHub #274: a repository's context-miss map (the files, folders and search patterns reviewers looked up beyond their packs, ranked by
/// distinct pull requests weighted by age), and its pins and excludes. The handlers enforce repository grants.
/// </summary>
public static class ReviewContextMapEndpoints
{
    public static void MapReviewContextMapEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/review-context/map").WithTags("Review engine")
            .WithMetadata(new RepositoryReviewEndpoint());

        group.MapGet("", async (string? repo, string? kind, int? limit, ReviewContextMapQuery query, CancellationToken ct) =>
            Results.Ok(await query.GetAsync(repo, kind, limit, ct)));

        group.MapPut("/pins", async (ReviewContextMapPinRequest request, ReviewContextMapQuery query, CancellationToken ct) =>
            Results.Ok(await query.SetPinAsync(request, ct)));

        group.MapDelete("/pins", async (string? repo, string? kind, string? key, ReviewContextMapQuery query, CancellationToken ct) =>
        {
            await query.RemovePinAsync(repo, kind, key, ct);
            return Results.NoContent();
        });
    }
}
