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
    /// <summary>
    /// CARD-2219: a Refresh while the publish step is between posting the review and saving its findings syncs no threads: the
    /// run is mid-walk. Antiphon's just-posted thread (by its configured posting identity) and another reviewer's are not
    /// imported under keys the walk is about to save, and the walk ends as it would have.
    /// </summary>
    [Test]
    public async Task A_refresh_during_the_publish_step_imports_no_threads_and_the_walk_still_saves_its_findings()
    {
        const int number = 22191;
        var held = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        var posting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Host.PostingLogin = target => target.PrNumber == number ? "acme-reviewer[bot]" : null;
        held.BeforePostReview = async () =>
        {
            posting.TrySetResult();
            await release.Task.WaitAsync(StepTimeout);
        };
        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await posting.Task.WaitAsync(StepTimeout);

            // The threads GitHub shows once the review is up: Antiphon's own (GraphQL names the app bot by its slug) and erin's.
            factory.Host.Threads[number] =
            [
                new CodeHostReviewThread("t1", IsResolved: false, IsOutdated: false, "src/Lease.cs", 13,
                    [new CodeHostThreadComment("c1", "acme-reviewer", "**F1 · major** Released before the save", DateTime.UtcNow, null)]),
                new CodeHostReviewThread("T2", IsResolved: false, IsOutdated: false, "src/Lease.cs", 12,
                    [new CodeHostThreadComment("22191", "erin", "The save has no timeout.", DateTime.UtcNow, null)]),
            ];
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null).WaitAsync(StepTimeout)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            (await FindingsAsync(client, id)).ShouldBeEmpty("a run mid-walk syncs no threads");

            release.TrySetResult();
            await WaitForAsync(client, id, "AwaitingFixes");
            var findings = await FindingsAsync(client, id);
            findings.Keys.ToList().ShouldBe(new List<string> { "F1" });
            findings["F1"].GetProperty("checkId").GetString().ShouldBe("SEED-0001");

            // Once the walk has saved, a Refresh maps Antiphon's thread by its comment id and imports only erin's.
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            (await FindingsAsync(client, id)).Values.Select(f => f.GetProperty("checkId").GetString()!).OrderBy(c => c, StringComparer.Ordinal).ToList()
                .ShouldBe(new List<string> { "SEED-0001", "external:erin" });
        }
        finally
        {
            release.TrySetResult();
            held.BeforePostReview = null;
            factory.Host.PostingLogin = null;
        }
    }

    /// <summary>
    /// CARD-2220: two Refreshes that overlap on a merged PR finish the run once: one bot Fixed event per finding, one finish
    /// node, and with FinishComment one finish comment on the PR.
    /// </summary>
    [Test]
    public async Task Two_overlapping_refreshes_on_a_merged_pr_finish_the_run_once()
    {
        const int number = 22201;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitForAsync(client, id, "AwaitingFixes");

            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            factory.Host.FileContents[(FixedHeadSha, "src/Lease.cs")] = "namespace Leasing;\n\nawait _db.SaveChangesAsync(ct);\n_lock.Release();\n";
            policy.FinishComment = true;
            pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
            pr.Merge();
            var arrived = Barrier(number, 2);

            var refreshes = await Task.WhenAll(client.PostAsync($"/api/review-runs/{id}/refresh", null), client.PostAsync($"/api/review-runs/{id}/refresh", null));
            refreshes.ShouldAllBe(r => r.StatusCode == HttpStatusCode.Accepted);
            (await arrived).ShouldBe(2, "both refreshes read the run before either finished it");

            var run = await WaitForAsync(client, id, "Merged");
            var f1 = (await FindingsAsync(client, id))["F1"];
            f1.GetProperty("status").GetString().ShouldBe("Fixed");
            f1.GetProperty("events").EnumerateArray().Count(e => e.GetProperty("action").GetString() == "Fixed").ShouldBe(1, "one Fixed reply per finding");
            run.GetProperty("nodes").EnumerateArray().Count(n => n.GetProperty("nodeId").GetString() == "review-run-finish").ShouldBe(1);
            pr.Read(p => p.ConversationReplies.Count(r => r.StartsWith("**Antiphon review finished**", StringComparison.Ordinal))).ShouldBe(1);
        }
        finally
        {
            factory.Host.BeforeGetPullRequest = null;
            policy.FinishComment = false;
            factory.Host.Capabilities = capabilities;
        }
    }

    /// <summary>
    /// CARD-2220: a second reconcile at the same head whose model answers with another probability posts no second verdict
    /// reply, and two overlapping reconciles reply "still present" once.
    /// </summary>
    [Test]
    public async Task Reconciling_twice_at_the_same_head_replies_once_per_thread()
    {
        const int number = 22202;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        var capabilities = factory.Host.Capabilities;
        // CARD-2154: erin is a person, and the bots default gives a person no reply; this test counts replies, so it asks for all.
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        policy.OthersReplyAudience = ReviewOthersReplyAudience.All;
        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitForAsync(client, id, "AwaitingFixes");
            factory.Host.Threads[number] =
            [
                new CodeHostReviewThread("T9", IsResolved: false, IsOutdated: false, "src/Lease.cs", 3,
                    [new CodeHostThreadComment("22202", "erin", "The save has no timeout.", DateTime.UtcNow, null)]),
            ];
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            factory.Host.FileContents[(HeadSha, "src/Lease.cs")] = "namespace Leasing;\n\n" + LeaseAnchor + "\n";
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            var key = (await FindingsAsync(client, id)).Values.Single(f => f.GetProperty("checkId").GetString() == "external:erin").GetProperty("key").GetString()!;

            // Two overlapping reconciles: both read the findings before either saves.
            factory.Decisions.Yes($"addressed_{key.ToLowerInvariant()}", 0.1);
            var arrived = Barrier(number, 2);
            var both = await Task.WhenAll(client.PostAsync($"/api/review-runs/{id}/reconcile", null), client.PostAsync($"/api/review-runs/{id}/reconcile", null));
            both.ShouldAllBe(r => r.StatusCode == HttpStatusCode.OK);
            (await arrived).ShouldBe(2);
            factory.Host.BeforeGetPullRequest = null;

            // A later reconcile at the same head with a different probability.
            factory.Decisions.Yes($"addressed_{key.ToLowerInvariant()}", 0.15);
            (await client.PostAsync($"/api/review-runs/{id}/reconcile", null)).StatusCode.ShouldBe(HttpStatusCode.OK);

            var findings = await FindingsAsync(client, id);
            findings["F1"].GetProperty("events").EnumerateArray().Count(e => e.GetProperty("text").GetString() == "Still present in bbbbbbb at src/Lease.cs:3.")
                .ShouldBe(1, "still present once per head");
            findings[key].GetProperty("events").EnumerateArray().Count(e => e.GetProperty("text").GetString()!.StartsWith("Still open at bbbbbbb", StringComparison.Ordinal))
                .ShouldBe(1, "the verdict reply once per head, whatever the probability");
        }
        finally
        {
            policy.OthersReplyAudience = ReviewOthersReplyAudience.Bots;
            factory.Host.BeforeGetPullRequest = null;
            factory.Host.Capabilities = capabilities;
        }
    }

    /// <summary>
    /// Holds the next <paramref name="count"/> pull request reads of PR <paramref name="number"/> until all have arrived (or ten
    /// seconds pass), so the callers overlap; the task gives how many arrived.
    /// </summary>
    /// <summary>
    /// GitHub #328: a push's refresh read the run parked at await-fixes; before it saved, a person's recheck took the wait and the next
    /// round started. The refresh saves nothing over it: the wait keeps "recheck", no third iteration starts, and no step of the round
    /// is stopped or interrupted by the run being set back to Queued.
    /// </summary>
    [Test]
    public async Task C328_a_refresh_that_read_the_parked_run_before_a_recheck_took_its_wait_does_not_requeue_the_round()
    {
        const int number = 32801;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitForAsync(client, id, "AwaitingFixes");

            pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
            var reads = 0;
            factory.Host.BeforeGetPullRequest = async (target, ct) =>
            {
                if (target.PrNumber != number || Interlocked.Increment(ref reads) != 1)
                    return;
                // The refresh has read the parked run. A person's recheck takes the wait and its round starts.
                using var round = await client.PostAsJsonAsync($"/api/review-runs/{id}/rounds", new { steerPrompt = (string?)null }, ct);
                round.StatusCode.ShouldBe(HttpStatusCode.OK, await round.Content.ReadAsStringAsync(ct));
                await WaitForIterationAsync(client, id, 2);
            };
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null).WaitAsync(StepTimeout)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            reads.ShouldBeGreaterThanOrEqualTo(1);

            var deadline = DateTime.UtcNow + StepTimeout;
            JsonElement run;
            while ((run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("status").GetString() is "Queued" or "Running")
            {
                DateTime.UtcNow.ShouldBeLessThan(deadline, "the round did not settle");
                await Task.Delay(50);
            }

            var wait = Node(run, 1, "await-fixes");
            (wait.GetProperty("status").GetString(), wait.GetProperty("outcome").GetString()).ShouldBe(("Succeeded", "recheck"),
                "the recheck took the wait; the stale refresh did not complete it again with push");
            // Seen once under load (3 iterations); the message names each round's trigger and head so a repeat says which round it was.
            var rounds = string.Join("; ", run.GetProperty("iterations").EnumerateArray().Select(i =>
                $"it{i.GetProperty("iteration").GetInt32()} {i.GetProperty("trigger").GetString()} at {i.GetProperty("headSha").GetString()?[..7]}"));
            run.GetProperty("iterations").GetArrayLength().ShouldBe(2, $"the stale push started no other round ({rounds})");
            run.GetProperty("iterations").EnumerateArray().Single(i => i.GetProperty("iteration").GetInt32() == 2)
                .GetProperty("trigger").GetString().ShouldBe("recheck");
            run.GetProperty("nodes").EnumerateArray().Where(n => n.GetProperty("iteration").GetInt32() == 2)
                .Select(n => n.GetProperty("summary").GetString() ?? "")
                .ShouldNotContain(s => s.StartsWith("stopped: the run is", StringComparison.Ordinal) || s.StartsWith("interrupted:", StringComparison.Ordinal));
        }
        finally
        {
            factory.Host.BeforeGetPullRequest = null;
        }
    }

    private Task<int> Barrier(int number, int count)
    {
        var arrivals = 0;
        var all = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Host.BeforeGetPullRequest = async (target, ct) =>
        {
            if (target.PrNumber != number)
                return;
            var arrival = Interlocked.Increment(ref arrivals);
            if (arrival > count)
                return;
            if (arrival == count)
                all.TrySetResult(count);
            try
            {
                await all.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            catch (TimeoutException)
            {
                all.TrySetResult(Volatile.Read(ref arrivals));
            }
        };
        return all.Task.WaitAsync(StepTimeout);
    }
}
