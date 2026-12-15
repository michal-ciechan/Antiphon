using System.Collections.Concurrent;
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
    /// head and that it moved. A case without a pin still reads the PR as it is now (merged, so its run ends at intake). GitHub #259: the fake
    /// answers whole-PR reads for the PR's current head unless the target is pinned, as GitHub's pull request endpoints do, so the pinned
    /// pack holds the pinned head's diff only when the run reads its range as pinned.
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

    /// <summary>
    /// GitHub #247: a server restart drops the reviewer calls in flight, so the next poll asks for a handle the server no longer knows.
    /// That call is started again once (same pack) instead of failing the run. A call lost a second time fails the run, and Refresh on
    /// that eval case run (its range pinned, its PR merged) re-reads the pinned range and reruns the review instead of ending it as Merged.
    /// </summary>
    [Test]
    public async Task A_lost_reviewer_call_is_started_again_once_and_refresh_reruns_a_failed_pinned_eval_case_on_a_merged_pr()
    {
        const int number = 24701;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        pr.Merge();
        using var client = factory.CreateClient();
        using var root = new EvalRoot(EvalSettings);
        var pinned = $"host: GitHub\nrepo: acme/widgets\nprNumber: {number}\nbaseSha: {BaseSha}\nheadSha: {HeadSha}\n"
            + "expect:\n  mustFind:\n    - file: src/Lease.cs\n      phrases: [released before the save]\n      minSeverity: major\n";
        root.Write("lost-once", "case", pinned);
        root.Write("lost-twice", "case", pinned);

        // A started call is held under a handle; asking for that handle again throws as a restarted server does. "lost-once" forgets
        // only each group's first handle; "lost-twice" forgets every handle until the run is refreshed.
        var forgetEvery = false;
        var issued = new ConcurrentDictionary<(Guid Run, string Group), int>();
        factory.Reviewer.Respond = request =>
        {
            if (request.Handle is { } handle)
                throw new ReviewAgentRunnerException($"Reviewer run {handle} for group {request.GroupKey} is not known to this server: it was lost "
                    + "(most likely in a server restart, or the reviewer transport changed). Refresh the run to rerun the review.") { Lost = true };
            var starts = issued.AddOrUpdate((request.RunId, request.GroupKey), 1, (_, n) => n + 1);
            return starts == 1 || forgetEvery ? ReviewAgentResult.Pending($"held-{request.GroupKey}-{starts}") : null;
        };

        var once = await StartCaseAsync(client, "lost-once");
        var finished = await WaitForAsync(client, once, "Closed");
        finished.GetProperty("iterations").GetArrayLength().ShouldBe(1);
        var onceCalls = factory.Reviewer.Requests.Where(r => r.RunId.ToString() == once && r.GroupKey == "correctness").Select(r => r.Handle).ToList();
        onceCalls.ShouldBe([null, "held-correctness-1", null], "started, polled after the restart, started again under a new handle");
        factory.Reviewer.Requests.Where(r => r.RunId.ToString() == once).ShouldAllBe(r => r.HeadSha == HeadSha);

        forgetEvery = true;
        var twice = await StartCaseAsync(client, "lost-twice");
        var failed = await WaitForAsync(client, twice, "Failed");
        Failure(failed).ShouldContain("is not known to this server");
        failed.GetProperty("iterations").GetArrayLength().ShouldBe(1);

        forgetEvery = false;
        using (var refreshed = await client.PostAsync($"/api/review-runs/{twice}/refresh", null))
            refreshed.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var rerun = await WaitForAsync(client, twice, "Closed");
        var iterations = rerun.GetProperty("iterations").EnumerateArray().ToList();
        iterations.Count.ShouldBe(2, "Refresh rechecked the failed run instead of ending it as Merged");
        (iterations[1].GetProperty("trigger").GetString(), iterations[1].GetProperty("headSha").GetString()).ShouldBe(("recheck", HeadSha));
        Node(rerun, 2, "intake").GetProperty("summary").GetString()!.ShouldContain("(pinned by the eval case, the pull request's head)");
    }

    private static async Task<string> StartCaseAsync(HttpClient client, string suite)
    {
        using var started = await client.PostAsJsonAsync("/api/review-evals/runs", new { suite });
        started.StatusCode.ShouldBe(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync());
        var body = await started.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("cases").EnumerateArray().Single().GetProperty("runId").GetString()!;
    }
}
