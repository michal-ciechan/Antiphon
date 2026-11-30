using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Api.Endpoints;

public static class ReviewWorkflowEditorEndpoints
{
    public static void MapReviewWorkflowEditorEndpoints(this WebApplication app)
    {
        app.MapGet("/api/review-runs/{id:guid}/workflow-policy", async (
            Guid id, Guid? revisionId, ReviewWorkflowPolicyService service, CancellationToken ct) =>
            Results.Ok(await service.GetAsync(id, revisionId, ct)))
            .WithMetadata(new RepositoryReviewEndpoint()).WithTags("Review engine");

        // GH-62 S2 scoped save: the service enforces instance access or the repository grant.
        app.MapPost("/api/review-workflows/revisions", async (
            SaveWorkflowRevisionRequest request, ReviewWorkflowEditorService service, CancellationToken ct) =>
        {
            var (saved, validation) = await service.SaveAsync(request, ct);
            return saved is null
                ? Results.Json(new WorkflowSaveRefusalDto("workflow_invalid", validation), statusCode: StatusCodes.Status422UnprocessableEntity)
                : Results.Created($"/api/review-workflows/revisions/{saved.Id}", saved);
        }).WithMetadata(new RepositoryReviewEndpoint()).WithTags("Review engine");

        app.MapGet("/api/review-workflows/revisions", async (
            ReviewWorkflowScope scope, string? repositoryKey, int? page, int? pageSize,
            ReviewWorkflowEditorService service, CancellationToken ct) =>
            Results.Ok(await service.ListAsync(scope, repositoryKey, page, pageSize, ct)))
            .WithMetadata(new RepositoryReviewEndpoint()).WithTags("Review engine");
    }
}
