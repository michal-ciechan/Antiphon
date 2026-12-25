using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GH-59 (S59-A): every walk status (<c>antiphon/review</c> here; <c>antiphon/approval</c> shares
    /// <see cref="ReviewWalk.SetStatusAsync"/>) links the run through <see cref="ReviewRunUrl"/>, as Publish
    /// and the withdrawal status do: a padded, upper-case base is normalised, and a loopback or absent
    /// base gives no link.
    /// </summary>
    [Test]
    [Arguments(21190, " https://ANTIPHON.test/review-base/// ", "https://antiphon.test/review-base/reviews/")]
    [Arguments(21191, "http://localhost:17263", null)]
    [Arguments(21192, null, null)]
    public async Task GH59_Walk_statuses_link_the_run_as_Publish_does(int number, string? baseUrl, string? expectedPrefix)
    {
        var pr = factory.Host.Open(number, "Bump web to 7.1.287", "dana", BaseSha, HeadSha,
            [new(ValuesPath, CodeHostFileStatus.Modified, 1, 1)],
            $"diff --git a/{ValuesPath} b/{ValuesPath}\n--- a/{ValuesPath}\n+++ b/{ValuesPath}\n@@ -2 +2 @@\n-  tag: 7.1.275\n+  tag: 7.1.287\n");
        factory.Host.FileContents[(BaseSha, ValuesPath)] = "image:\n  repository: registry/web\n  tag: 7.1.275\n";
        factory.Host.FileContents[(HeadSha, ValuesPath)] = "image:\n  repository: registry/web\n  tag: 7.1.287\n";
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var publicBaseUrl = settings.PublicBaseUrl;
        settings.PublicBaseUrl = baseUrl;
        string id;
        try
        {
            using var client = factory.CreateClient();
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = DeploymentsRepo, prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

            // The simple-change walk posts antiphon/review (pending at intake, then success) and parks at the merge gate.
            await WaitForGateAsync(client, id, "MergeGate");
        }
        finally
        {
            settings.PublicBaseUrl = publicBaseUrl;
        }

        var runId = Guid.Parse(id);
        var statuses = pr.Read(p => p.Statuses.Select(s => s.Status).ToList());
        statuses.Select(s => s.Context).ShouldContain(ReviewWalk.ReviewStatusContext);
        foreach (var status in statuses)
        {
            status.TargetUrl.ShouldBe(expectedPrefix is null ? null : $"{expectedPrefix}{runId:D}", $"{status.Context} {status.State}");
            status.TargetUrl.ShouldBe(ReviewRunUrl.Create(baseUrl, runId), $"{status.Context} {status.State}");
        }
    }
}
