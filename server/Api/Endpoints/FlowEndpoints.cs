using Antiphon.Server.Api.Byoa;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Flows;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// GitHub #237 (team home phase 3): named flows. A repo's flows, a change's page (its strip, how its flow was picked, its
/// architecture reviews), the card field and change-page override, architecture and UI decisions, the Team flow pane, and plan
/// iteration (section comments, revisions and their diffs).
/// </summary>
public static class FlowEndpoints
{
    public static void MapFlowEndpoints(this WebApplication app)
    {
        app.MapGet("/api/flows", async (string repo, string? sha, ReviewHost? host, FlowService service, CancellationToken ct) =>
            Results.Ok(await service.CatalogAsync(host ?? ReviewHost.GitHub, repo, sha, ct))).WithTags("Team home");

        app.MapGet("/api/changes/view", async (string? repo, int? pr, Guid? card, Guid? run, HttpContext http, ReviewViewer viewer,
            FlowService service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.ViewAsync(repo, pr, card, run, viewer, ct));
        }).WithTags("Team home");

        app.MapPut("/api/changes/flow", async (SetChangeFlowRequest request, HttpContext http, ReviewViewer viewer, FlowService service,
            CancellationToken ct) =>
        {
            ByoaRequest.RequireScope(http, ByoaScopes.ReviewsWrite);
            return Results.Ok(await service.SetFlowAsync(request, viewer.Login, ct));
        }).WithTags("Team home");

        app.MapPost("/api/changes/architecture", async (ArchitectureDecisionRequest request, HttpContext http, ReviewViewer viewer,
            FlowService service, CancellationToken ct) =>
        {
            ByoaRequest.RequireScope(http, ByoaScopes.ReviewsApprove);
            return Results.Ok(await service.DecideAsync(request, viewer, ct));
        }).WithTags("Team home");

        app.MapGet("/api/team-flow", async (string? lens, string? team, string? repo, HttpContext http, ReviewViewer viewer, FlowService service,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.TeamFlowAsync(lens, team, repo, viewer, ct));
        }).WithTags("Team home");

        // Plan iteration. The plan files stay read-only through the API (git is the store, PlanEndpoints): the revisions and diffs below
        // are read-only git reads, and the comments are the only thing stored. Sending them starts an agent that commits the revision.
        app.MapGet("/api/plans/revisions", async (string? path, string file, PlanIterationService service, CancellationToken ct) =>
            Results.Ok(await service.RevisionsAsync(path, file, ct))).WithTags("Plans");

        app.MapGet("/api/plans/diff", async (string? path, string file, string from, string to, PlanIterationService service, CancellationToken ct) =>
            Results.Ok(await service.DiffAsync(path, file, from, to, ct))).WithTags("Plans");

        app.MapGet("/api/plan-reviews/comments", async (string? path, string file, PlanIterationService service, CancellationToken ct) =>
            Results.Ok(await service.CommentsAsync(path, file, ct))).WithTags("Plans");

        app.MapPost("/api/plan-reviews/comments", async (AddPlanCommentRequest request, HttpContext http, ReviewViewer viewer,
            PlanIterationService service, CancellationToken ct) =>
        {
            ByoaRequest.RequireScope(http, ByoaScopes.CardsWrite);
            return Results.Ok(await service.AddCommentAsync(request, viewer.Login, ct));
        }).WithTags("Plans");

        app.MapPost("/api/plan-reviews/send", async (SendPlanCommentsRequest request, HttpContext http, ReviewViewer viewer,
            PlanIterationService service, CancellationToken ct) =>
        {
            ByoaRequest.RequireScope(http, ByoaScopes.AgentsWrite);
            var result = await service.SendAsync(request, viewer.Login, ct);
            return Results.Created($"/api/agent-tasks/{result.TaskId}", result);
        }).WithTags("Plans");
    }
}
