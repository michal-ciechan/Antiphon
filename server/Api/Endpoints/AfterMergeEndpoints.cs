using System.Text.Json;
using Antiphon.Server.Api.Byoa;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.AfterMerge;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Security;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// GitHub #239 (team home phase 5): after merge. Environments and their history, releases, deployment and test-run reports (CI, scripts
/// and Antiphon's own lanes, with the operator token or a <c>reviews:write</c> session or key), GitHub's deployment webhook (signed),
/// promotion decisions and the CI gate, rollbacks, and the "reached production" / "failed after merge" notices.
/// </summary>
public static class AfterMergeEndpoints
{
    public const string SignatureHeader = "X-Hub-Signature-256";
    public const string EventHeader = "X-GitHub-Event";

    public static void MapAfterMergeEndpoints(this WebApplication app)
    {
        app.MapGet("/api/environments", async (string? repo, HttpContext http, AfterMergeService service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.EnvironmentsAsync(repo?.Trim(), ct));
        }).WithTags("Team home");

        app.MapGet("/api/environments/{id:guid}", async (Guid id, HttpContext http, AfterMergeService service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.EnvironmentHistoryAsync(id, ct));
        }).WithTags("Team home");

        app.MapGet("/api/releases/{id:guid}", async (Guid id, HttpContext http, AfterMergeService service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await service.ReleaseAsync(id, ct));
        }).WithTags("Team home");

        app.MapPost("/api/deployments", async (ReportDeploymentRequest request, HttpContext http, IOptions<PhoneHomeRunnerSettings> runner,
            AfterMergeService service, CancellationToken ct) =>
            Results.Ok(await service.ReportDeploymentAsync(request, Reporter(http, runner.Value), ct)))
            .WithMetadata(new OperatorReportEndpoint()).WithTags("Team home");

        app.MapPost("/api/test-runs", async (ReportTestRunRequest request, HttpContext http, IOptions<PhoneHomeRunnerSettings> runner,
            AfterMergeService service, CancellationToken ct) =>
            Results.Ok(await service.ReportTestRunAsync(request, Reporter(http, runner.Value), ct)))
            .WithMetadata(new OperatorReportEndpoint()).WithTags("Team home");

        app.MapPost("/api/deployments/github", async (HttpContext http, IOptionsMonitor<TeamHomeSettings> settings, AfterMergeService service,
            CancellationToken ct) =>
        {
            var secret = settings.CurrentValue.AfterMerge.WebhookSecret;
            if (string.IsNullOrEmpty(secret))
                return Results.NotFound();
            using var buffer = new MemoryStream();
            await http.Request.Body.CopyToAsync(buffer, ct);
            var body = buffer.ToArray();
            if (!GitHubSignature.Valid(secret, http.Request.Headers[SignatureHeader].FirstOrDefault(), body))
                return Results.Json(new { error = "bad_signature", title = "The webhook signature does not match TeamHome:AfterMerge:WebhookSecret." },
                    statusCode: StatusCodes.Status401Unauthorized);
            var eventType = http.Request.Headers[EventHeader].FirstOrDefault() ?? "";
            if (eventType == "ping")
                return Results.Ok(new { ok = true });
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(body);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "bad_json", title = "The webhook body is not JSON." });
            }

            using (doc)
            {
                var recorded = await service.RecordWebhookAsync(eventType, doc.RootElement, ct);
                return recorded is null ? Results.Accepted() : Results.Ok(recorded);
            }
        }).WithMetadata(new SignedWebhookEndpoint()).WithTags("Team home");

        app.MapGet("/api/promotions/gate", async (string repo, string environment, string sha, ReviewHost? host, AfterMergeService service,
            CancellationToken ct) => Results.Ok(await service.GateAsync(repo, environment, sha, host, ct)))
            .WithMetadata(new OperatorReportEndpoint()).WithTags("Team home");

        app.MapPost("/api/promotions/{id:guid}/decide", async (Guid id, DecidePromotionRequest request, HttpContext http, ReviewViewer viewer,
            AfterMergeService service, CancellationToken ct) =>
        {
            ByoaRequest.RefuseKey(http, "Promoting a release");
            return Results.Ok(await service.DecidePromotionAsync(id, request, viewer, ct));
        }).WithTags("Team home");

        app.MapPost("/api/rollbacks/{watchId:guid}/confirm", async (Guid watchId, RollbackDecisionRequest? request, HttpContext http,
            ReviewViewer viewer, PersonDirectory directory, AfterMergeService service, CancellationToken ct) =>
        {
            ByoaRequest.RefuseKey(http, "Rolling back a release");
            var isOperator = await directory.IsOperatorAsync(viewer.Login, ct);
            return Results.Ok(await service.ConfirmRollbackAsync(watchId, request ?? new RollbackDecisionRequest(), viewer, isOperator, ct));
        }).WithTags("Team home");

        app.MapPost("/api/rollbacks/{watchId:guid}/dismiss", async (Guid watchId, RollbackDecisionRequest? request, HttpContext http,
            ReviewViewer viewer, PersonDirectory directory, AfterMergeService service, CancellationToken ct) =>
        {
            ByoaRequest.RequireScope(http, ByoaScopes.ReviewsWrite);
            var isOperator = await directory.IsOperatorAsync(viewer.Login, ct);
            return Results.Ok(await service.DismissRollbackAsync(watchId, request ?? new RollbackDecisionRequest(), viewer, isOperator, ct));
        }).WithTags("Team home");

        app.MapPost("/api/after-merge/reaches/{id:guid}/seen", async (Guid id, HttpContext http, ReviewViewer viewer, PersonDirectory directory,
            AfterMergeService service, CancellationToken ct) =>
        {
            ByoaRequest.RequireScope(http, ByoaScopes.ReviewsWrite);
            await service.MarkSeenAsync(id, viewer, await directory.IsOperatorAsync(viewer.Login, ct), ct);
            return Results.NoContent();
        }).WithTags("Team home");

        app.MapPost("/api/after-merge/reaches/{id:guid}/send-to-fix", async (Guid id, HttpContext http, ReviewViewer viewer,
            PersonDirectory directory, AfterMergeService service, CancellationToken ct) =>
        {
            ByoaRequest.RequireScope(http, ByoaScopes.ReviewsWrite);
            ByoaRequest.RequireScope(http, ByoaScopes.AgentsWrite);
            return Results.Ok(await service.SendToFixAsync(id, viewer, await directory.IsOperatorAsync(viewer.Login, ct), ct));
        }).WithTags("Team home");
    }

    /// <summary>Who reported: <c>operator</c> for the operator token (scripts), else the signed-in person or key owner.</summary>
    private static string Reporter(HttpContext http, PhoneHomeRunnerSettings runner)
    {
        if (OperatorCredential.HeaderMatches(http, runner))
            return "operator";
        ByoaRequest.RequireScope(http, ByoaScopes.ReviewsWrite);
        return http.RequestServices.GetRequiredService<ReviewViewer>().Login is { Length: > 0 } login ? login : "api";
    }
}
