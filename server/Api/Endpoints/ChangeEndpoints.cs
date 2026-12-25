using Antiphon.Server.Api.Byoa;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// GitHub #236 (team home phase 2): changes in flight. My changes, a review run's change (who built it, the fixes sent), "Send agent
/// to fix", and the PRs linked to an agent task or card.
/// </summary>
public static class ChangeEndpoints
{
    public static void MapChangeEndpoints(this WebApplication app)
    {
        // My changes and a run's change are the person's own review data, so a repository-scoped sign-in reaches them (its runs are
        // repository-filtered, and it sees no agent links). Starting an agent and the task/card links stay instance-wide.
        app.MapGet("/api/my-changes", async (bool? checks, HttpContext http, ChangeService service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.GetMyChangesAsync(checks ?? true, ct));
        }).WithTags("Team home").WithMetadata(new RepositoryReviewEndpoint());

        app.MapGet("/api/review-runs/{id:guid}/change", async (Guid id, ChangeService service, CancellationToken ct) =>
            Results.Ok(await service.GetRunChangeAsync(id, ct))).WithTags("Review").WithMetadata(new RepositoryReviewEndpoint());

        app.MapPost("/api/review-runs/{id:guid}/fix", async (Guid id, SendToFixRequest? request, HttpContext http, ReviewViewer viewer,
            ChangeService service, CancellationToken ct) =>
        {
            // A BYOA key needs both: it writes to the review (a fix request) and starts an agent.
            ByoaRequest.RequireScope(http, ByoaScopes.ReviewsWrite);
            ByoaRequest.RequireScope(http, ByoaScopes.AgentsWrite);
            var result = await service.SendToFixAsync(id, request ?? new SendToFixRequest(), viewer.Login, automatic: false, reason: null, ct);
            return result.AlreadyRunning ? Results.Ok(result) : Results.Created($"/api/agent-tasks/{result.Fix.AgentTaskId}", result);
        }).WithTags("Review");

        app.MapGet("/api/changes/links", async (Guid? taskId, Guid? cardId, ChangeService service, CancellationToken ct) =>
            Results.Ok(await service.LinksForAsync(taskId, cardId, ct))).WithTags("Team home");
    }
}
