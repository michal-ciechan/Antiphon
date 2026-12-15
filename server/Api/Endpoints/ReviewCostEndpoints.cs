using System.Text;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Review;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// GitHub #276: review rounds and cost per PR author, team and repository over a window, as JSON or CSV, and one pull request's rounds.
/// The runs are those the viewer may read, by the runs list's scope.
/// </summary>
public static class ReviewCostEndpoints
{
    public static void MapReviewCostEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/review-costs").WithTags("Review engine")
            .WithMetadata(new RepositoryReviewEndpoint());

        group.MapGet("/runs/{runId:guid}", async (Guid runId, string? teamBy, int? rapidMinutes, ReviewCostReportQuery query,
            CancellationToken ct) => Results.Ok(await query.RunAsync(runId, teamBy, rapidMinutes, ct)));

        group.MapGet("/{view}", async (string view, int? days, DateTime? since, string? team, string? repo, bool? bots, string? teamBy,
            int? rapidMinutes, string? format, ReviewCostReportQuery query, CancellationToken ct) =>
        {
            var kind = format?.Trim().ToLowerInvariant();
            if (kind is not (null or "" or "json" or "csv"))
                throw new BadRequestException("format must be json or csv.");
            var report = await query.ReportAsync(view, new ReviewCostReportRequest(days, since, team, repo, bots, teamBy, rapidMinutes), ct);
            return kind == "csv"
                ? Results.File(Encoding.UTF8.GetBytes(ReviewCostReport.Csv(report)), "text/csv; charset=utf-8", $"review-costs-{report.By}.csv")
                : Results.Ok(report);
        });
    }
}
