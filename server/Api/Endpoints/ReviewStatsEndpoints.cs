using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Stats;
using Microsoft.AspNetCore.Mvc;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// GitHub #298: the review stats pages' numbers (a team's or a person's, over a period against the previous one) and the preview of a
/// stats digest. The numbers are over the runs the viewer may read, by the runs list's scope.
/// </summary>
public static class ReviewStatsEndpoints
{
    public static void MapReviewStatsEndpoints(this WebApplication app)
    {
        // This window spans every repository on the instance. Keep it outside the repository-scoped group.
        app.MapGet("/api/review-stats/code-host", (string? endpoint, string? caller, long? before,
            CodeHostCallStats calls, ReviewReadScope reads, ReviewViewer viewer, HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            // With sign-in off the default viewer can satisfy IsOperator without a credential.
            if (!viewer.IsAuthenticated)
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!reads.IsOperator(viewer))
                throw new ForbiddenException("Code host calls require review operator access.", "review_operator_required");
            return Results.Ok(calls.Read(endpoint, caller, before));
        }).WithTags("Review engine");

        // GitHub #324: the daily reconcile of event-enrolled pull requests: its last report, and a pass now.
        app.MapGet("/api/review-stats/reconcile", async ([FromServices] ReviewPoller poller, ReviewReadScope reads, ReviewViewer viewer, HttpContext http,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!viewer.IsAuthenticated)
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!reads.IsOperator(viewer))
                throw new ForbiddenException("The reconcile report requires review operator access.", "review_operator_required");
            return Results.Ok(new ReviewPrReconcileStatus(await poller.LastReconcileAsync(ct)));
        }).WithTags("Review engine");

        app.MapPost("/api/review-stats/reconcile", async ([FromServices] ReviewPoller poller, ReviewReadScope reads, ReviewViewer viewer, HttpContext http,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!viewer.IsAuthenticated)
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!reads.IsOperator(viewer))
                throw new ForbiddenException("A reconcile pass requires review operator access.", "review_operator_required");
            return Results.Ok(await poller.ReconcileDailyAsync("operator", ct));
        }).WithTags("Review engine");

        var group = app.MapGroup("/api/review-stats").WithTags("Review engine")
            .WithMetadata(new RepositoryReviewEndpoint());

        group.MapGet("/teams/{org}/{team}", async (string org, string team, int? days, DateTime? since, DateTime? until, ReviewStatsQuery query,
            CancellationToken ct) => Results.Ok(await query.TeamAsync($"{org}/{team}", days, since, until, ct)));

        // GitHub #358: each check's selection, spend, findings, outcomes and value; ?team=org/team&repo=owner/name narrow the runs.
        group.MapGet("/checks", async (string? team, string? repo, int? days, DateTime? since, DateTime? until, ReviewStatsQuery query,
            [FromServices] IReviewCheckValueStore checks, IOptions<ReviewStatsCheckSettings> flags, CancellationToken ct) =>
            Results.Ok(await query.ChecksAsync(team, repo, days, since, until, checks, flags.Value, ct)));

        // GitHub #388: how often the reply classifier's first model was below the bar, and what the second judge made of those replies.
        group.MapGet("/replies", async (string? team, string? repo, int? days, DateTime? since, DateTime? until, ReviewStatsQuery query,
            [FromServices] IReviewReplyReadingStore replies, CancellationToken ct) =>
            Results.Ok(await query.RepliesAsync(team, repo, days, since, until, replies, ct)));

        group.MapGet("/people/{login}", async (string login, int? days, DateTime? since, DateTime? until, ReviewStatsQuery query,
            CancellationToken ct) => Results.Ok(await query.PersonalAsync(login, days, since, until, ct)));

        // The digest that would go out at its next time, not sent: ?team=org/team, or ?login= (default the viewer), and period=daily|weekly
        // (default weekly). A team the viewer is not in, or another person's digest, needs instance-wide access (as the chaser preview).
        app.MapGet("/api/review-stats-digests/preview", async (string? team, string? login, string? period, ReviewStatsService service,
            ReviewReadScope reads, ReviewViewer viewer, HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!string.IsNullOrWhiteSpace(team))
            {
                var key = ReviewTriggerSnapshot.NormalizeTeam(team) ?? throw new BadRequestException("team is org/team.");
                if (!viewer.Teams.Any(t => ReviewTriggerSnapshot.NormalizeTeam(t) == key))
                    RequireInstance(reads, viewer, "Another team's stats digest");
                return Results.Ok(await service.PreviewTeamAsync(key, period, ct));
            }

            var who = login?.Trim().TrimStart('@') is { Length: > 0 } named && !named.Equals("me", StringComparison.OrdinalIgnoreCase) ? named : viewer.Login;
            if (!who.Equals(viewer.Login, StringComparison.OrdinalIgnoreCase))
                RequireInstance(reads, viewer, "Another person's stats digest");
            return Results.Ok(await service.PreviewPersonalAsync(who, period, ct));
        }).WithTags("Review engine").WithMetadata(new RepositoryReviewEndpoint());
    }

    private static void RequireInstance(ReviewReadScope reads, ReviewViewer viewer, string resource)
    {
        if (!reads.HasInstanceScope(viewer))
            throw new ForbiddenException($"{resource} needs instance-wide review access.", "review_instance_scope_required");
    }
}
