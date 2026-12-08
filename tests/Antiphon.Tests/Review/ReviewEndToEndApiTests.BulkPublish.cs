using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #145 item 2: <c>POST /api/review-runs/publish-dry-runs</c> publishes every unposted dry run whose PR is open and still at
/// the recorded head, the newest per PR, filtered by repo, age and outcome, and reports each run; <c>preview=true</c> posts nothing.
/// The cases use their own repo, so other cases' dry runs in the shared database are never picked.
/// </summary>
public partial class ReviewEndToEndApiTests
{
    private const string BulkRepo = "acme/bulk-publish";

    [Test]
    public async Task Bulk_publish_previews_then_posts_the_current_dry_runs_and_reports_stale_closed_and_superseded_ones()
    {
        const int current = 2450, stale = 2451, closed = 2452, twice = 2453, clean = 2454;
        var currentPr = OpenMajorPr(current);
        var stalePr = OpenMajorPr(stale);
        var closedPr = OpenMajorPr(closed);
        var twicePr = OpenMajorPr(twice);
        var cleanPr = factory.Host.Open(clean, "Tidy the lease names", "dana", BaseSha, HeadSha, Files, Diff);
        using var client = factory.CreateClient();

        var currentRun = await StartDryRunAsync(client, BulkRepo, current);
        var staleRun = await StartDryRunAsync(client, BulkRepo, stale);
        var closedRun = await StartDryRunAsync(client, BulkRepo, closed);
        var olderRun = await StartDryRunAsync(client, BulkRepo, twice);
        var cleanRun = await StartDryRunAsync(client, BulkRepo, clean);
        foreach (var id in new[] { currentRun, staleRun, closedRun, olderRun, cleanRun })
            await WaitForAsync(client, id, "Closed");
        // GitHub #209: a second dry run on the same head is an explicit choice.
        var newerRun = await StartDryRunAsync(client, BulkRepo, twice, newRun: true);
        await WaitForAsync(client, newerRun, "Closed");
        stalePr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
        closedPr.State = CodeHostPullRequestState.Closed;

        // Preview: nothing is posted, and each run says what would happen.
        var preview = await BulkAsync(client, $"repo={BulkRepo}&preview=true");
        Results(preview).ShouldBe(new Dictionary<string, string>
        {
            [currentRun] = "would-publish",
            [staleRun] = "skipped-stale",
            [closedRun] = "skipped-closed",
            [newerRun] = "would-publish",
            [olderRun] = "skipped-superseded",
        }, ignoreOrder: true);
        preview.GetProperty("preview").GetBoolean().ShouldBeTrue();
        preview.GetProperty("wouldPublish").GetInt32().ShouldBe(2);
        Item(preview, currentRun).GetProperty("writes").EnumerateArray().Select(w => w.GetString()).ShouldBe(["review with 1 inline comments"]);
        Item(preview, currentRun).GetProperty("outcome").GetString().ShouldBe("findings");
        foreach (var pr in new[] { currentPr, stalePr, closedPr, twicePr, cleanPr })
            pr.Read(p => (p.Reviews.Count, p.Approvals.Count)).ShouldBe((0, 0), "a preview posts nothing");

        // Publish: only the current dry runs are posted, once each.
        var published = await BulkAsync(client, $"repo={BulkRepo}");
        Results(published)[currentRun].ShouldBe("published");
        Results(published)[newerRun].ShouldBe("published");
        Results(published)[staleRun].ShouldBe("skipped-stale");
        Results(published)[closedRun].ShouldBe("skipped-closed");
        published.GetProperty("published").GetInt32().ShouldBe(2);
        currentPr.Read(p => p.Reviews.Count).ShouldBe(1);
        twicePr.Read(p => p.Reviews.Count).ShouldBe(1, "only the newest dry run of a PR is published");
        stalePr.Read(p => p.Reviews.Count).ShouldBe(0);
        closedPr.Read(p => p.Reviews.Count).ShouldBe(0);
        cleanPr.Read(p => p.Approvals.Count).ShouldBe(0, "approvals are posted only with approve=true");
        WriteKinds(await WaitForAsync(client, currentRun, "Closed")).ShouldContain("published");

        // Again: what was published is not listed; the stale and closed ones still are.
        var again = await BulkAsync(client, $"repo={BulkRepo}&preview=true");
        Results(again).Keys.ShouldNotContain(currentRun);
        Results(again).Keys.ShouldNotContain(newerRun);
        Results(again)[staleRun].ShouldBe("skipped-stale");
    }

    [Test]
    public async Task Bulk_publish_filters_by_outcome_and_age_and_posts_clean_runs_approvals_only_when_asked()
    {
        const int withFindings = 2455, clean = 2456, old = 2457;
        const string repo = BulkRepo + "-filters";
        var findingsPr = OpenMajorPr(withFindings);
        var cleanPr = factory.Host.Open(clean, "Tidy the lease names", "dana", BaseSha, HeadSha, Files, Diff);
        OpenMajorPr(old);
        using var client = factory.CreateClient();
        var findingsRun = await StartDryRunAsync(client, repo, withFindings);
        var cleanRun = await StartDryRunAsync(client, repo, clean);
        var oldRun = await StartDryRunAsync(client, repo, old);
        foreach (var id in new[] { findingsRun, cleanRun, oldRun })
            await WaitForAsync(client, id, "Closed");
        await SetStartedAtAsync(Guid.Parse(oldRun), DateTime.UtcNow.AddDays(-3));

        // A clean run recorded only an approval: without approve=true it has nothing to post.
        Results(await BulkAsync(client, $"repo={repo}&preview=true&outcome=clean")).ShouldBeEmpty();
        var cleanPreview = await BulkAsync(client, $"repo={repo}&preview=true&outcome=clean&approve=true");
        Results(cleanPreview).ShouldBe(new Dictionary<string, string> { [cleanRun] = "would-publish" }, ignoreOrder: true);
        Item(cleanPreview, cleanRun).GetProperty("writes").EnumerateArray().Select(w => w.GetString()).ShouldBe(["approval"]);

        var recent = await BulkAsync(client, $"repo={repo}&preview=true&outcome=findings&maxAgeDays=2");
        // The old dry run started three days ago, outside maxAgeDays=2.
        Results(recent).ShouldBe(new Dictionary<string, string> { [findingsRun] = "would-publish" }, ignoreOrder: true);

        var approved = await BulkAsync(client, $"repo={repo}&outcome=clean&approve=true");
        Results(approved)[cleanRun].ShouldBe("published");
        cleanPr.Read(p => p.Reviews.Count).ShouldBe(0, "a clean run recorded no review");
        cleanPr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);
        findingsPr.Read(p => p.Reviews.Count).ShouldBe(0, "outcome=clean leaves runs with findings alone");

        using var refused = await client.PostAsync($"/api/review-runs/publish-dry-runs?repo={repo}&outcome=maybe", null);
        refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }

    private static async Task<JsonElement> BulkAsync(HttpClient client, string query)
    {
        using var response = await client.PostAsync("/api/review-runs/publish-dry-runs?" + query, null);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static Dictionary<string, string> Results(JsonElement report) => report.GetProperty("items").EnumerateArray()
        .ToDictionary(i => i.GetProperty("runId").GetString()!, i => i.GetProperty("result").GetString()!);

    private static JsonElement Item(JsonElement report, string runId) =>
        report.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("runId").GetString() == runId);

    private async Task SetStartedAtAsync(Guid runId, DateTime startedAt)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.ReviewRuns.Where(r => r.Id == runId).ExecuteUpdateAsync(s => s.SetProperty(r => r.StartedAt, startedAt));
    }
}
