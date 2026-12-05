using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #88 (CARD-2217): a dry run never approves, updates or merges; <c>Review:Policy:DryRun</c> on a repo makes its runs
/// dry; "publish now" posts the recorded review exactly once, also after a failed approval or under two concurrent calls,
/// and refuses a run that is still walking. Each case has its own PR number (the scripted host is shared).
/// </summary>
public partial class ReviewEndToEndApiTests
{
    /// <summary>The repo whose entry sets <c>Review:Policy:Repos:&lt;repo&gt;:DryRun</c>.</summary>
    private const string ShadowRepo = "acme/shadow";

    [Test]
    public async Task A_clean_dry_run_stops_at_the_merge_gate_and_can_publish_the_recorded_review_and_approval()
    {
        const int number = 2380;
        var pr = OpenMinorPr(number);
        pr.MoveBase(MovedBaseSha, "docs/CHANGELOG.md");
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            policy.Approval = new() { BlockAtLeast = "major" };
            var id = await StartDryRunAsync(client, "acme/widgets", number);
            var run = await WaitForAsync(client, id, "Closed");

            Node(run, 1, "merge-gate").GetProperty("summary").GetString()!.ShouldStartWith("Dry run: would wait for a person at merge-gate");
            Node(run, 1, "merge-gate").GetProperty("outcome").GetString().ShouldBe("would-wait");
            Outcomes(run, 1).ShouldNotContain(n => n.Node == "base-moved");
            run.GetProperty("gates").GetArrayLength().ShouldBe(0);
            WriteKinds(run).ShouldBe(["review", "approve"], ignoreOrder: true);
            pr.Read(p => (p.Reviews.Count, p.Approvals.Count, p.BranchUpdates.Count, p.Merges.Count, p.State))
                .ShouldBe((0, 0, 0, 0, CodeHostPullRequestState.Open), "a dry run sends no review, approval, update or merge");

            using var published = await client.PostAsync($"/api/review-runs/{id}/publish-dry-run?approve=true", null);
            published.StatusCode.ShouldBe(HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
            pr.Read(p => (p.Reviews.Count, p.Merges.Count)).ShouldBe((1, 0), "publish posts the review, never the merge");
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha], "approve=true posts the recorded approval");
            WriteKinds(await published.Content.ReadFromJsonAsync<JsonElement>()).ShouldContain("published");

            using var again = await client.PostAsync($"/api/review-runs/{id}/publish-dry-run?approve=true", null);
            again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await again.Content.ReadAsStringAsync()).ShouldContain("review_dry_run_published");
            pr.Read(p => (p.Reviews.Count, p.Approvals.Count)).ShouldBe((1, 1));
        }
        finally
        {
            policy.Approval = null;
        }
    }

    [Test]
    [Arguments(22781, new[] { "reviews.dryrun" }, false, false, "reviews.write")]
    [Arguments(22782, new[] { "reviews.write" }, false, true, "reviews.approve")]
    [Arguments(22783, new[] { "reviews.read", "reviews.dryrun", "reviews.write" }, true, true, "reviews.approve")]
    public async Task An_underscoped_byoa_key_cannot_publish_or_approve_a_dry_run(
        int number, string[] scopes, bool oneOff, bool approve, string missingScope)
    {
        using var client = factory.CreateClient();
        var (id, pr) = await PreparePublishableDryRunAsync(client, number);
        var key = await CreatePublicationKeyAsync(client, scopes, oneOff);

        using var response = await PublishWithKeyAsync(client, id, key, approve);

        (response.StatusCode, PublicationWrites(pr)).ShouldBe((HttpStatusCode.Forbidden, (0, 0, 0, 0, 0)));
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("code").GetString().ShouldBe("byoa_scope_required");
        problem.GetProperty("detail").GetString().ShouldContain(missingScope);
    }

    [Test]
    [Arguments(22784, new[] { "reviews.write" }, false)]
    [Arguments(22785, new[] { "reviews.write", "reviews.approve" }, true)]
    public async Task A_byoa_key_with_the_required_scopes_publishes_once(int number, string[] scopes, bool approve)
    {
        using var client = factory.CreateClient();
        var (id, pr) = await PreparePublishableDryRunAsync(client, number);
        var key = await CreatePublicationKeyAsync(client, scopes, oneOff: false);
        var expectedWrites = (1, approve ? 1 : 0, 0, 0, 0);

        using var response = await PublishWithKeyAsync(client, id, key, approve);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        PublicationWrites(pr).ShouldBe(expectedWrites);
        pr.Read(p => p.Reviews.Single().Comments.Count).ShouldBe(1);
        if (approve)
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);

        using var repeat = await PublishWithKeyAsync(client, id, key, approve);
        repeat.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        PublicationWrites(pr).ShouldBe(expectedWrites);
    }

    private async Task<(string Id, ScriptedPr Pr)> PreparePublishableDryRunAsync(HttpClient client, int number)
    {
        var pr = OpenMinorPr(number);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var originalApproval = policy.Approval;
        try
        {
            policy.Approval = new() { BlockAtLeast = "major" };
            var id = await StartDryRunAsync(client, "acme/widgets", number);
            var run = await WaitForAsync(client, id, "Closed");
            WriteKinds(run).ShouldBe(["review", "approve"], ignoreOrder: true);
            PublicationWrites(pr).ShouldBe((0, 0, 0, 0, 0));
            return (id, pr);
        }
        finally
        {
            policy.Approval = originalApproval;
        }
    }

    private static (int Reviews, int Approvals, int Statuses, int Updates, int Merges) PublicationWrites(ScriptedPr pr) =>
        pr.Read(p => (p.Reviews.Count, p.Approvals.Count, p.Statuses.Count, p.BranchUpdates.Count, p.Merges.Count));

    private static async Task<string> CreatePublicationKeyAsync(HttpClient client, string[] scopes, bool oneOff)
    {
        using var created = await client.PostAsJsonAsync("/api/byoa/keys", new { name = "publication test", scopes, oneOff });
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;
    }

    private static async Task<HttpResponseMessage> PublishWithKeyAsync(HttpClient client, string id, string key, bool approve)
    {
        var path = $"/api/review-runs/{id}/publish-dry-run";
        using var request = new HttpRequestMessage(HttpMethod.Post, approve ? path + "?approve=true" : path);
        request.Headers.Add(ByoaAuth.HeaderName, key);
        return await client.SendAsync(request);
    }

    [Test]
    [Arguments(2386, true, CodeHostPullRequestState.Merged, "Merged", "merged")]
    [Arguments(2387, false, CodeHostPullRequestState.Closed, "Closed", "closed")]
    public async Task A_finished_pull_request_stops_at_intake(int number, bool dryRun, CodeHostPullRequestState state, string status, string outcome)
    {
        var pr = factory.Host.Open(number, "Finished pull request", "dana", BaseSha, HeadSha, Files, Diff);
        pr.State = state;
        using var client = factory.CreateClient();

        var id = dryRun ? await StartDryRunAsync(client, "acme/widgets", number) : await StartAsync(client, "acme/widgets", number);
        var run = await WaitForAsync(client, id, status);

        Outcomes(run, 1).ShouldBe([("intake", "Succeeded", outcome)]);
        Node(run, 1, "intake").GetProperty("summary").GetString().ShouldBe($"PR is {outcome}.");
        run.GetProperty("stage").GetString().ShouldBe("Done");
        pr.Read(p => (p.Reviews.Count, p.Statuses.Count)).ShouldBe((0, 0));
    }

    [Test]
    public async Task A_repo_with_policy_dry_run_makes_its_runs_dry()
    {
        const int number = 2381;
        var pr = factory.Host.Open(number, "Tidy the lease names", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            policy.Repos[ShadowRepo] = new() { DryRun = true };
            var id = await StartAsync(client, ShadowRepo, number);
            var run = await WaitForAsync(client, id, "Closed");

            run.GetProperty("dryRun").GetBoolean().ShouldBeTrue("the repo entry makes the run dry without dryRun on the request");
            WriteKinds(run).ShouldContain("approve");
            WriteKinds(run).ShouldNotContain("merge");
            pr.Read(p => (p.Reviews.Count, p.Statuses.Count, p.Approvals.Count, p.Merges.Count)).ShouldBe((0, 0, 0, 0));

            // Nothing was reviewed, so there is nothing to publish.
            using var refused = await client.PostAsync($"/api/review-runs/{id}/publish-dry-run", null);
            refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await refused.Content.ReadAsStringAsync()).ShouldContain("review_dry_run_nothing_recorded");
        }
        finally
        {
            policy.Repos.Remove(ShadowRepo);
        }
    }

    [Test]
    public async Task Publishing_a_live_run_is_refused()
    {
        const int number = 2382;
        OpenMajorPr(number);
        using var client = factory.CreateClient();
        var id = await StartAsync(client, "acme/widgets", number);
        await WaitForAsync(client, id, "AwaitingFixes");

        using var refused = await client.PostAsync($"/api/review-runs/{id}/publish-dry-run", null);
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync()).ShouldContain("review_not_a_dry_run");
        factory.Host.Pr(number).Read(p => p.Reviews.Count).ShouldBe(1, "only the live run's own review");
    }

    /// <summary>
    /// CARD-2217 item 1: the review posts, then the approval fails. The review and its thread links are kept, so the retry
    /// posts no second review and only approves.
    /// </summary>
    [Test]
    public async Task A_failed_approval_after_publishing_keeps_the_review_and_the_retry_only_approves()
    {
        const int number = 2383;
        var pr = OpenMinorPr(number);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            policy.Approval = new() { BlockAtLeast = "major" };
            var id = await StartDryRunAsync(client, "acme/widgets", number);
            await WaitForAsync(client, id, "Closed");

            var failures = 1;
            pr.ApproveFailure = () => Interlocked.Decrement(ref failures) >= 0
                ? new CodeHostException(CodeHostFailureKind.Rejected, "GitHub POST reviews: HTTP 422: Can not approve your own pull request", 422)
                : null;
            using var failed = await client.PostAsync($"/api/review-runs/{id}/publish-dry-run?approve=true", null);
            failed.IsSuccessStatusCode.ShouldBeFalse();
            pr.Read(p => (p.Reviews.Count, p.Approvals.Count)).ShouldBe((1, 0));
            (await FindingsAsync(client, id))["F1"].GetProperty("externalThreadUrl").GetString()
                .ShouldNotBeNull("the posted review's thread is linked even though the approval failed");

            using var retried = await client.PostAsync($"/api/review-runs/{id}/publish-dry-run?approve=true", null);
            retried.StatusCode.ShouldBe(HttpStatusCode.OK, await retried.Content.ReadAsStringAsync());
            pr.Read(p => p.Reviews.Count).ShouldBe(1, "the retry posts no second review");
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha], "the retry only approves");
        }
        finally
        {
            policy.Approval = null;
        }
    }

    /// <summary>CARD-2217 item 1: two publishes at once post one review; the other is refused as published.</summary>
    [Test]
    public async Task Two_concurrent_publishes_post_one_review()
    {
        const int number = 2384;
        var pr = OpenMajorPr(number);
        using var client = factory.CreateClient();
        var id = await StartDryRunAsync(client, "acme/widgets", number);
        await WaitForAsync(client, id, "Closed");

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        pr.BeforePostReview = () =>
        {
            Interlocked.Increment(ref attempts);
            return release.Task;
        };
        var first = client.PostAsync($"/api/review-runs/{id}/publish-dry-run", null);
        var second = client.PostAsync($"/api/review-runs/{id}/publish-dry-run", null);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (Volatile.Read(ref attempts) == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Volatile.Read(ref attempts).ShouldBe(1, "one publish reached the code host");
        // Give the other call the time to reach the code host too, were it not held back.
        await Task.Delay(TimeSpan.FromSeconds(2));
        var reached = Volatile.Read(ref attempts);
        release.SetResult();
        using var a = await first;
        using var b = await second;

        reached.ShouldBe(1, "the second publish waited for the first instead of posting alongside it");
        new[] { a.StatusCode, b.StatusCode }.ShouldBe([HttpStatusCode.OK, HttpStatusCode.Conflict], ignoreOrder: true);
        pr.Read(p => p.Reviews.Count).ShouldBe(1);
    }

    /// <summary>CARD-2217 item 1: a run the executor may still be walking is not published (its save would drop the record).</summary>
    [Test]
    public async Task Publishing_a_running_dry_run_is_refused()
    {
        const int number = 2385;
        var pr = OpenMajorPr(number);
        using var client = factory.CreateClient();
        var id = await StartDryRunAsync(client, "acme/widgets", number);
        await WaitForAsync(client, id, "Closed");

        var runId = Guid.Parse(id);
        await SetRunStatusAsync(runId, ReviewRunStatus.Running);
        try
        {
            using var refused = await client.PostAsync($"/api/review-runs/{id}/publish-dry-run", null);
            refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await refused.Content.ReadAsStringAsync()).ShouldContain("review_dry_run_in_progress");
            pr.Read(p => p.Reviews.Count).ShouldBe(0);
        }
        finally
        {
            await SetRunStatusAsync(runId, ReviewRunStatus.Closed);
        }
    }

    private ScriptedPr OpenMajorPr(int number)
    {
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        return pr;
    }

    private static async Task<string> StartDryRunAsync(HttpClient client, string repo, int number)
    {
        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo, prNumber = number, dryRun = true });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private static List<string> WriteKinds(JsonElement run) =>
        run.GetProperty("dryRunWrites").EnumerateArray().Select(w => w.GetProperty("kind").GetString()!).Where(k => k != "status").ToList();

    private async Task SetRunStatusAsync(Guid runId, ReviewRunStatus status)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        await db.ReviewRuns.Where(r => r.Id == runId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, status).SetProperty(r => r.UpdatedAt, now));
    }
}
