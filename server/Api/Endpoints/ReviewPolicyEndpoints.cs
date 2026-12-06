using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Review;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// GitHub #160: review policy as layered data. Stored org, team and workflow graph layers (with revisions and diffs), the
/// effective policy a run was stamped with (every value with its source layer), and a preview for a repo, team and graph.
/// </summary>
public static class ReviewPolicyEndpoints
{
    public static void MapReviewPolicyEndpoints(this WebApplication app)
    {
        var policy = app.MapGroup("/api/review-policy").WithTags("Review engine").WithMetadata(new RepositoryReviewEndpoint());

        policy.MapGet("/layers", async (ReviewPolicyService service, CancellationToken ct) => Results.Ok(await service.ListLayersAsync(ct)));

        policy.MapGet("/layers/{scope}/{key}", async (string scope, string key, ReviewPolicyService service, CancellationToken ct) =>
            Results.Ok(await service.GetLayerAsync(scope, key, ct)));

        policy.MapPut("/layers/{scope}/{key}", async (string scope, string key, ReviewPolicyLayerWriteRequest request, ReviewPolicyService service,
            CancellationToken ct) => Results.Ok(await service.WriteLayerAsync(scope, key, request, ct)));

        policy.MapDelete("/layers/{scope}/{key}", async (string scope, string key, string? reason, ReviewPolicyService service, CancellationToken ct) =>
        {
            await service.DeleteLayerAsync(scope, key, reason, ct);
            return Results.NoContent();
        });

        policy.MapGet("/layers/{scope}/{key}/revisions", async (string scope, string key, ReviewPolicyService service, CancellationToken ct) =>
            Results.Ok(await service.RevisionsAsync(scope, key, ct)));

        policy.MapGet("/layers/{scope}/{key}/diff", async (string scope, string key, int? from, int? to, ReviewPolicyService service,
            CancellationToken ct) => Results.Ok(await service.DiffAsync(scope, key, from, to, ct)));

        policy.MapPost("/preview", async (ReviewPolicyPreviewRequest request, ReviewPolicyService service, CancellationToken ct) =>
            Results.Ok(await service.PreviewAsync(request, ct)));

        app.MapGet("/api/review-runs/{id:guid}/policy", async (Guid id, ReviewPolicyService service, CancellationToken ct) =>
                Results.Ok(await service.GetRunPolicyAsync(id, ct)))
            .WithTags("Review engine").WithMetadata(new RepositoryReviewEndpoint());
    }
}
