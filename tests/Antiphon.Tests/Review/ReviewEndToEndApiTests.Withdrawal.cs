using System.Net;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GH-59: a re-review of an approved run sets <c>antiphon/approval</c> back to pending with the run
    /// link built as Publish builds it (<see cref="ReviewRunUrl"/>); an absent or invalid base omits
    /// the link and the status text stays the legacy bytes.
    /// </summary>
    [Test]
    [Arguments(21180, " https://ANTIPHON.test/review-base/// ", "https://antiphon.test/review-base/reviews/")]
    [Arguments(21181, null, null)]
    [Arguments(21182, "http://localhost:17263", null)]
    [Arguments(21183, "not a url", null)]
    public async Task C2110_GH59_Withdrawal_status_links_the_run_as_Publish_does(int number, string? baseUrl, string? expectedPrefix)
    {
        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        var pr = factory.Host.Open(number, "Withdrawal fixture", "dana", BaseSha, HeadSha, Files, Diff);
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var publicBaseUrl = settings.PublicBaseUrl;
        settings.PublicBaseUrl = baseUrl;
        Guid runId;
        try
        {
            var run = await SeedPublishAsync(number, PublishGraph(new Dictionary<string, object?>()), [], hasPr: true,
                r => r.Status = ReviewRunStatus.Approved, ct);
            runId = run.Id;
            using var client = factory.CreateClient();
            using (var request = Request(HttpMethod.Post, $"/api/review-runs/{runId}/rounds", "lee", new { }))
            using (var response = await client.SendAsync(request, ct))
                response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));

            // The new iteration walks on; let it park before the next case resets the database.
            await using var reader = factory.Services.CreateAsyncScope();
            var states = reader.ServiceProvider.GetRequiredService<AppDbContext>().ReviewRuns.AsNoTracking().Where(r => r.Id == runId);
            while (await states.Select(r => r.Status).SingleAsync(ct) is ReviewRunStatus.Queued or ReviewRunStatus.Running)
                await Task.Delay(25, ct);
        }
        finally
        {
            settings.PublicBaseUrl = publicBaseUrl;
        }

        var withdrawn = pr.Read(p => p.Statuses
            .Where(s => s.Sha == HeadSha && s.Status.Context == ReviewWalk.ApprovalStatusContext && s.Status.State == CodeHostStatusState.Pending
                && s.Status.Description.StartsWith("Re-review requested", StringComparison.Ordinal))
            .Select(s => s.Status).ToList()).ShouldHaveSingleItem();
        withdrawn.Description.ShouldBe("Re-review requested by lee");
        withdrawn.TargetUrl.ShouldBe(expectedPrefix is null ? null : $"{expectedPrefix}{runId:D}");
        withdrawn.TargetUrl.ShouldBe(ReviewRunUrl.Create(baseUrl, runId));
    }
}
