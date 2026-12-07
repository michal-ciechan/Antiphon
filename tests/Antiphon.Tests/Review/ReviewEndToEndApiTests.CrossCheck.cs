using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private const string TryAnchor = "try { await _db.SaveChangesAsync(ct); }";
    private const string LockTitle = "The lock is released before the flush completes";
    private const string LockTitleAgain = "The lock is released before the flush has completed";

    /// <summary>
    /// GitHub #89 end to end: the security check (flag security) and the concurrency check find one defect a line apart. One finding
    /// is posted noting both checks, it keeps the folded check's security flag (so it bypasses the round bar), and the folded
    /// candidate is listed as dropped, merged into the kept one.
    /// </summary>
    [Test]
    public async Task Two_checks_on_one_defect_post_one_finding_noting_both_and_keeping_the_folded_checks_flags()
    {
        const int number = 2330;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, LockTitle, "The release runs while the flush is pending."));
        factory.Reviewer.Script(number, 1, "security",
            new ScriptedFinding("SEED-0002", "minor", 0.8, "src/Lease.cs", TryAnchor, LockTitleAgain, "Seen from the security check."));
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await WaitForAsync(client, id, "AwaitingFixes");

        var finding = (await FindingsAsync(client, id)).Values.ShouldHaveSingleItem();
        finding.GetProperty("checkId").GetString().ShouldBe("SEED-0004");
        finding.GetProperty("body").GetString()!.ShouldEndWith("_Also raised by: SEED-0002._");
        finding.GetProperty("flags").EnumerateArray().Select(f => f.GetString()).ShouldContain("security", "SEED-0002's check-level flag");
        finding.GetProperty("bypassesRoundBar").GetBoolean().ShouldBeTrue();
        pr.Read(p => p.Reviews.ShouldHaveSingleItem().Comments.ShouldHaveSingleItem()).Body.ShouldContain("Also raised by: SEED-0002");

        var dropped = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings/dropped")).GetProperty("items")
            .EnumerateArray().ToList().ShouldHaveSingleItem();
        dropped.GetProperty("checkId").GetString().ShouldBe("SEED-0002");
        dropped.GetProperty("reason").GetString().ShouldBe("merged into SEED-0004 at src/Lease.cs:13 (same file, 1 lines apart, similar title)");
    }

    /// <summary>GitHub #89: a repo's own <c>CrossCheckDedupeLines: -1</c> turns the merge off for that repo.</summary>
    [Test]
    public async Task A_repo_override_of_minus_one_posts_both_checks_findings()
    {
        const int number = 2331;
        const string repo = "acme/nodedupe";
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, LockTitle, "The release runs while the flush is pending."),
            new ScriptedFinding("SEED-0001", "minor", 0.8, "src/Lease.cs", TryAnchor, LockTitleAgain, "Seen from the correctness check."));
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            policy.Repos[repo] = new() { CrossCheckDedupeLines = -1 };
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo, prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitForAsync(client, id, "AwaitingFixes");

            var findings = await FindingsAsync(client, id);
            findings.Values.Select(f => f.GetProperty("checkId").GetString()).ShouldBe(["SEED-0004", "SEED-0001"], ignoreOrder: true);
            findings.Values.ShouldAllBe(f => !f.GetProperty("body").GetString()!.Contains("Also raised by"));
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings/dropped")).GetProperty("items").GetArrayLength().ShouldBe(0);
        }
        finally
        {
            policy.Repos.Remove(repo);
        }
    }

    /// <summary>
    /// CARD-2202: on a re-review, another check's copy of a defect already open from round 1 is not posted again: it is dropped
    /// as a duplicate of the open finding by the cross-check rule, though its anchor differs. The dropped list is newest
    /// iteration first.
    /// </summary>
    [Test]
    public async Task A_re_review_drops_another_checks_copy_of_an_open_finding()
    {
        const int number = 2332;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2).Yes("still_present_f1", 0.9);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, LockTitle, "The release runs while the flush is pending."),
            new ScriptedFinding("SEED-0006", "nit", 0.8, "tests/LeaseTests.cs", "public void Missing() { }", "The test is missing", "Not at the head."));
        factory.Reviewer.Script(number, 2, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, LockTitle, "Still there."),
            new ScriptedFinding("SEED-0001", "minor", 0.8, "src/Lease.cs", TryAnchor, LockTitleAgain, "The correctness check sees it now."));
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await WaitForAsync(client, id, "AwaitingFixes");
        (await FindingsAsync(client, id)).Keys.ShouldBe(["F1"]);

        pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
        (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await WaitForNodeAsync(client, id, 2, "publish");

        var findings = await FindingsAsync(client, id);
        findings.Keys.ToList().ShouldBe(new List<string> { "F1" }, "SEED-0001's copy of F1 is not a new finding");
        findings["F1"].GetProperty("status").GetString().ShouldBe("Open");
        pr.Read(p => p.Reviews.Sum(r => r.Comments.Count)).ShouldBe(1, "no second thread for the same defect");

        var dropped = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings/dropped")).GetProperty("items").EnumerateArray()
            .Select(d => (Iteration: d.GetProperty("iteration").GetInt32(), Check: d.GetProperty("checkId").GetString(), Reason: d.GetProperty("reason").GetString()!))
            .ToList();
        dropped.Select(d => (d.Iteration, d.Check)).ShouldBe([(2, "SEED-0004"), (2, "SEED-0001"), (1, "SEED-0006")]);
        dropped[0].Reason.ShouldBe("duplicate of open finding F1");
        dropped[1].Reason.ShouldStartWith("duplicate of open finding F1 (cross-check:");
        dropped[2].Reason.ShouldBe("anchor not found at the reviewed head");

        // GitHub #200: route counts the round-1 finding it carries and lists it with its fix verdict, as the summaries do.
        var routed = Node(await WaitForNodeAsync(client, id, 2, "route"), 2, "route");
        routed.GetProperty("outcome").GetString().ShouldBe("findings");
        routed.GetProperty("summary").GetString()!.ShouldContain("Round 2: 1 open findings above the bar (F1 major); carried from round 1: F1 major, ");
    }

    /// <summary>
    /// CARD-2212: two checks may each keep an open finding on the same file and anchor (titles too different to merge). A
    /// re-review must still collate: each check's repeat is dropped as a duplicate of its own open finding, instead of the
    /// open-finding lookup throwing on the shared fingerprint and failing collate on every later iteration.
    /// </summary>
    [Test]
    public async Task A_re_review_collates_when_two_open_findings_of_different_checks_share_one_anchor()
    {
        const int number = 2333;
        const string swallowTitle = "A failed save is swallowed by the finally";
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2).Yes("still_present_f1", 0.9).Yes("still_present_f2", 0.9);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, LockTitle, "The release runs while the flush is pending."),
            new ScriptedFinding("SEED-0001", "minor", 0.8, "src/Lease.cs", LeaseAnchor, swallowTitle, "The exception never reaches the caller."));
        factory.Reviewer.Script(number, 2, MixedGroup,
            new ScriptedFinding("SEED-0001", "minor", 0.8, "src/Lease.cs", LeaseAnchor, swallowTitle, "Still there."),
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, LockTitle, "Still there."));
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await WaitForAsync(client, id, "AwaitingFixes");
        var round1 = await FindingsAsync(client, id);
        round1.Count.ShouldBe(2, "different checks on one anchor with unrelated titles are two findings");
        var keyOf = round1.ToDictionary(f => f.Value.GetProperty("checkId").GetString()!, f => f.Key);

        pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
        (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await WaitForNodeAsync(client, id, 2, "publish");

        (await FindingsAsync(client, id)).Keys.ShouldBe(round1.Keys, ignoreOrder: true, "no new findings for the repeats");
        var dropped = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings/dropped")).GetProperty("items").EnumerateArray()
            .Where(d => d.GetProperty("iteration").GetInt32() == 2)
            .Select(d => (Check: d.GetProperty("checkId").GetString()!, Reason: d.GetProperty("reason").GetString()!))
            .ToList();
        dropped.ShouldBe([("SEED-0001", $"duplicate of open finding {keyOf["SEED-0001"]}"), ("SEED-0004", $"duplicate of open finding {keyOf["SEED-0004"]}")],
            ignoreOrder: true, "each repeat names its own check's open finding");
    }

    /// <summary>Polls the run until node <paramref name="nodeId"/> of <paramref name="iteration"/> has succeeded.</summary>
    private static async Task<JsonElement> WaitForNodeAsync(HttpClient client, string id, int iteration, string nodeId)
    {
        var deadline = DateTime.UtcNow + StepTimeout;
        while (true)
        {
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            var node = run.GetProperty("nodes").EnumerateArray().LastOrDefault(n => n.GetProperty("iteration").GetInt32() == iteration
                && n.GetProperty("nodeId").GetString() == nodeId && n.GetProperty("itemKey").ValueKind == JsonValueKind.Null);
            if (node.ValueKind == JsonValueKind.Object && node.GetProperty("status").GetString() == "Succeeded")
                return run;
            if (run.GetProperty("status").GetString() == "Failed")
                throw new InvalidOperationException($"Run {id} failed while waiting for {nodeId} of iteration {iteration}: {Failure(run)}");
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Run {id} did not finish {nodeId} of iteration {iteration} within {StepTimeout}: {run}");
            await Task.Delay(100);
        }
    }
}
