using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #212: a GitHub case that pins baseSha/headSha reviews that range after the author pushed a fix and the PR merged: the intake
    /// says it was pinned and names the PR's head, the reviewers get the pinned head's diff, and the score shows the reviewed head, the PR's
    /// head and that it moved. A case without a pin still reads the PR as it is now (merged, so its run ends at intake).
    /// </summary>
    [Test]
    public async Task A_github_eval_case_pinned_to_a_head_reviews_that_head_after_the_author_pushes_and_the_score_shows_the_move()
    {
        const int number = 21291;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        using var client = factory.CreateClient();
        using var root = new EvalRoot(EvalSettings);
        const string expect = """
            expect:
              mustFind:
                - file: src/Lease.cs
                  phrases: [released before the save]
                  minSeverity: major
            """;
        root.Write("pins", "pinned", $"host: GitHub\nrepo: acme/widgets\nprNumber: {number}\nbaseSha: {BaseSha}\nheadSha: {HeadSha}\n{expect}");
        root.Write("pins", "unpinned", $"host: GitHub\nrepo: acme/widgets\nprNumber: {number}\n{expect}");

        // The author pushes the fix after the case was written, and the PR merges; the defect's head is still in the repository.
        pr.Read(p => p.Heads[HeadSha] = (Files, Diff));
        pr.Push(FixedHeadSha, [new CodeHostChangedFile("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
        pr.Read(p => p.Diff = FixDiff);
        pr.Merge();

        using var started = await client.PostAsJsonAsync("/api/review-evals/runs", new { suite = "pins" });
        started.StatusCode.ShouldBe(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync());
        var body = await started.Content.ReadFromJsonAsync<JsonElement>();
        var evalId = body.GetProperty("evalId").GetString()!;
        var runs = body.GetProperty("cases").EnumerateArray().ToDictionary(c => c.GetProperty("case").GetString()!, c => c.GetProperty("runId").GetString()!);

        var pinned = await WaitForAsync(client, runs["pinned"], "Closed");
        pinned.GetProperty("iterations").EnumerateArray().First().GetProperty("headSha").GetString().ShouldBe(HeadSha);
        Node(pinned, 1, "intake").GetProperty("summary").GetString()!
            .ShouldContain($"head {HeadSha[..7]} (pinned by the eval case; the pull request's head is now {FixedHeadSha[..7]})");
        var requests = factory.Reviewer.Requests.Where(r => r.RunId.ToString() == runs["pinned"]).ToList();
        requests.ShouldNotBeEmpty();
        requests.ShouldAllBe(r => r.HeadSha == HeadSha && r.Pack.Contains("_released = true") && !r.Pack.Contains("await _flush"));

        // Without a pin the run reads the PR as it is now: merged, so it ends at intake on the fixed head.
        var unpinned = await WaitForAsync(client, runs["unpinned"], "Merged");
        unpinned.GetProperty("iterations").EnumerateArray().First().GetProperty("headSha").GetString().ShouldBe(FixedHeadSha);

        var score = await client.GetFromJsonAsync<JsonElement>($"/api/review-evals/runs/{evalId}");
        score.GetProperty("headsMoved").GetInt32().ShouldBe(1);
        var cases = score.GetProperty("cases").EnumerateArray().ToDictionary(c => c.GetProperty("case").GetString()!);
        var pinnedScore = cases["pinned"];
        pinnedScore.GetProperty("passed").GetBoolean().ShouldBeTrue(pinnedScore.ToString());
        (pinnedScore.GetProperty("reviewedHeadSha").GetString(), pinnedScore.GetProperty("pullRequestHeadSha").GetString(),
            pinnedScore.GetProperty("headMoved").GetBoolean()).ShouldBe((HeadSha, FixedHeadSha, true));
        var headCheck = pinnedScore.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("expectation").GetString() == $"reviews the pinned head {HeadSha[..7]}");
        headCheck.GetProperty("passed").GetBoolean().ShouldBeTrue();
        headCheck.GetProperty("detail").GetString().ShouldBe($"reviewed {HeadSha[..7]}; the pull request's head is now {FixedHeadSha[..7]}");

        var unpinnedScore = cases["unpinned"];
        (unpinnedScore.GetProperty("reviewedHeadSha").GetString(), unpinnedScore.GetProperty("pullRequestHeadSha").GetString())
            .ShouldBe((FixedHeadSha, FixedHeadSha));
        unpinnedScore.GetProperty("headMoved").ValueKind.ShouldBe(JsonValueKind.Null, "the case pins no head");
        unpinnedScore.GetProperty("passed").GetBoolean().ShouldBeFalse("the merged PR's run ended at intake and found nothing");
    }
}
