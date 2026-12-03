using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>GitHub #88: a dry run reads the real PR and runs through the first wait, but records its writes instead of sending them.</summary>
    [Test]
    public async Task A_dry_run_posts_nothing_and_records_the_review_and_statuses_it_would_have_sent()
    {
        const int number = 115;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save",
                "The lease is released before SaveChanges."));
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number, dryRun = true });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var run = await WaitForAsync(client, id, "Closed");

        var wait = Node(run, 1, "await-fixes");
        wait.GetProperty("outcome").GetString().ShouldBe("would-wait");
        wait.GetProperty("summary").GetString()!.ShouldContain("would wait at await-fixes for push");
        run.GetProperty("dryRun").GetBoolean().ShouldBeTrue();
        pr.Read(p => p.Reviews.Count).ShouldBe(0, "a dry run posts no review");
        pr.Read(p => p.Statuses.Count).ShouldBe(0, "a dry run sets no status");
        var writes = run.GetProperty("dryRunWrites").EnumerateArray().ToList();
        var review = writes.Single(w => w.GetProperty("kind").GetString() == "review");
        review.GetProperty("sha").GetString().ShouldBe(HeadSha);
        review.GetProperty("comments").EnumerateArray().ShouldHaveSingleItem().GetProperty("body").GetString()!.ShouldContain("Released before the save");
        writes.Where(w => w.GetProperty("kind").GetString() == "status").Select(w => w.GetProperty("summary").GetString())
            .ShouldContain(s => s!.StartsWith("antiphon/review: failure"));
        var finding = (await FindingsAsync(client, id)).Values.ShouldHaveSingleItem();
        finding.GetProperty("externalThreadUrl").ValueKind.ShouldBe(JsonValueKind.Null, "no thread on the code host");
    }
}
