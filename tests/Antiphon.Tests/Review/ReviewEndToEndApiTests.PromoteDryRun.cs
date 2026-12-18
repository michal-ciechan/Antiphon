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

/// <summary>
/// GitHub #145 item 3: <c>POST /api/review-runs/{id}/promote-dry-run</c> turns a dry run into a live run on the same head: it posts
/// what the dry run recorded, then the executor runs the step the dry run stopped at live and the workflow goes on from there.
/// It respects the one-open-run-per-PR rule, a moved or closed PR, and a recorded approval (which needs approve=true).
/// </summary>
public partial class ReviewEndToEndApiTests
{
    [Test]
    public async Task Promoting_a_dry_run_posts_its_review_and_status_and_parks_it_live_at_the_wait_it_stopped_at()
    {
        const int number = 2460;
        var pr = OpenMajorPr(number);
        using var client = factory.CreateClient();
        var id = await StartDryRunAsync(client, "acme/widgets", number);
        var dry = await WaitForAsync(client, id, "Closed");
        Node(dry, 1, "await-fixes").GetProperty("outcome").GetString().ShouldBe("would-wait");
        var reviewedNodes = dry.GetProperty("nodes").GetArrayLength();

        using var promoted = await client.PostAsync($"/api/review-runs/{id}/promote-dry-run", null);
        promoted.StatusCode.ShouldBe(HttpStatusCode.OK, await promoted.Content.ReadAsStringAsync());
        (await promoted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("dryRun").GetBoolean().ShouldBeFalse();

        var live = await WaitForAsync(client, id, "AwaitingFixes");
        live.GetProperty("dryRun").GetBoolean().ShouldBeFalse();
        Node(live, 1, "await-fixes").GetProperty("status").GetString().ShouldBe("Waiting", "the wait it stopped at now parks the run live");
        live.GetProperty("nodes").GetArrayLength().ShouldBe(reviewedNodes, "no earlier step ran again");
        WriteKinds(live).ShouldContain("published");
        WriteKinds(live).ShouldContain("promoted");
        var review = pr.Read(p => p.Reviews.ShouldHaveSingleItem());
        review.CommitSha.ShouldBe(HeadSha);
        review.Comments.ShouldHaveSingleItem().Body.ShouldContain("Released before the save");
        pr.Status("antiphon/review", HeadSha).ShouldNotBeNull("the recorded review status is posted").State.ShouldBe(CodeHostStatusState.Failure);
        (await FindingsAsync(client, id))["F1"].GetProperty("externalThreadUrl").GetString().ShouldNotBeNull("the posted thread is the finding's");

        using var again = await client.PostAsync($"/api/review-runs/{id}/promote-dry-run", null);
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await again.Content.ReadAsStringAsync()).ShouldContain("review_not_a_dry_run");
        pr.Read(p => p.Reviews.Count).ShouldBe(1);
    }

    [Test]
    public async Task Promoting_a_dry_run_that_approved_needs_approve_and_then_opens_the_merge_gate_live()
    {
        const int number = 2461;
        var pr = OpenMinorPr(number);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            policy.Approval = new() { BlockAtLeast = "major" };
            var id = await StartDryRunAsync(client, "acme/widgets", number);
            var dry = await WaitForAsync(client, id, "Closed");
            Node(dry, 1, "merge-gate").GetProperty("outcome").GetString().ShouldBe("would-wait");
            WriteKinds(dry).ShouldContain("approve");

            using var refused = await client.PostAsync($"/api/review-runs/{id}/promote-dry-run", null);
            refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await refused.Content.ReadAsStringAsync()).ShouldContain("review_dry_run_approval_required");
            pr.Read(p => (p.Reviews.Count, p.Approvals.Count)).ShouldBe((0, 0), "a refused promotion posts nothing");

            using var promoted = await client.PostAsync($"/api/review-runs/{id}/promote-dry-run?approve=true", null);
            promoted.StatusCode.ShouldBe(HttpStatusCode.OK, await promoted.Content.ReadAsStringAsync());
            var live = await WaitForAsync(client, id, "AtGate");
            live.GetProperty("gates").EnumerateArray().ShouldHaveSingleItem().GetProperty("kind").GetString().ShouldBe("MergeGate");
            pr.Read(p => p.Reviews.Count).ShouldBe(1);
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);
            pr.Read(p => p.Merges.Count).ShouldBe(0, "the merge gate waits for a person");
        }
        finally
        {
            policy.Approval = null;
        }
    }

    [Test]
    public async Task Promoting_a_dry_run_is_refused_once_the_pr_moved_or_closed()
    {
        const int moved = 2462, closed = 2463;
        var movedPr = OpenMajorPr(moved);
        var closedPr = OpenMajorPr(closed);
        using var client = factory.CreateClient();
        var movedRun = await StartDryRunAsync(client, "acme/widgets", moved);
        var closedRun = await StartDryRunAsync(client, "acme/widgets", closed);
        await WaitForAsync(client, movedRun, "Closed");
        await WaitForAsync(client, closedRun, "Closed");
        movedPr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
        closedPr.State = CodeHostPullRequestState.Closed;

        using var stale = await client.PostAsync($"/api/review-runs/{movedRun}/promote-dry-run", null);
        stale.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await stale.Content.ReadAsStringAsync()).ShouldContain("review_dry_run_stale");
        using var gone = await client.PostAsync($"/api/review-runs/{closedRun}/promote-dry-run", null);
        gone.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await gone.Content.ReadAsStringAsync()).ShouldContain("review_dry_run_pr_closed");

        (await WaitForAsync(client, movedRun, "Closed")).GetProperty("dryRun").GetBoolean().ShouldBeTrue("a refused promotion leaves the dry run as it was");
        movedPr.Read(p => p.Reviews.Count).ShouldBe(0);
        closedPr.Read(p => p.Reviews.Count).ShouldBe(0);
    }

    /// <summary>One open run per PR (GH-56): a dry run is not promoted beside a live run; once that run is closed it is, and it is then the open run.</summary>
    [Test]
    public async Task Promoting_a_dry_run_is_refused_while_a_live_run_is_open_on_the_pr()
    {
        const int number = 2464;
        // Its own repository name, with the identity for that name only: the identity is stored on the subject, and a keyed acme/widgets
        // subject would make every keyless acme/widgets run in this shared host look like a reused name (decks then leave those runs out).
        const string repo = "acme/promote-2464";
        var pr = OpenMajorPr(number);
        // The open-run rule keys on the repository identity the code host reports.
        var identity = new CodeHostRepositoryIdentity(new Uri("https://github.example/api/v3/"), 145);
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : null;
        using var client = factory.CreateClient();
        try
        {
            var liveId = await StartAsync(client, repo, number);
            await WaitForAsync(client, liveId, "AwaitingFixes");
            // GitHub #209: the live run is open on this head, so the dry run beside it is an explicit choice.
            var dryId = await StartDryRunAsync(client, repo, number, newRun: true);
            await WaitForAsync(client, dryId, "Closed");

            using var refused = await client.PostAsync($"/api/review-runs/{dryId}/promote-dry-run", null);
            refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
            problem.GetProperty("code").GetString().ShouldBe("review_open_run_exists");
            problem.GetProperty("openRunId").GetString().ShouldBe(liveId);
            pr.Read(p => p.Reviews.Count).ShouldBe(1, "only the live run's own review");

            using var closed = await client.PostAsJsonAsync($"/api/review-runs/{liveId}/close", new { reason = "superseded by the dry run" });
            closed.StatusCode.ShouldBe(HttpStatusCode.OK);
            using var promoted = await client.PostAsync($"/api/review-runs/{dryId}/promote-dry-run", null);
            promoted.StatusCode.ShouldBe(HttpStatusCode.OK, await promoted.Content.ReadAsStringAsync());
            await WaitForAsync(client, dryId, "AwaitingFixes");

            using var intake = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo, prNumber = number });
            intake.StatusCode.ShouldBe(HttpStatusCode.OK, "the promoted run is the PR's open run now");
            var existing = await intake.Content.ReadFromJsonAsync<JsonElement>();
            (existing.GetProperty("id").GetString(), existing.GetProperty("existing").GetBoolean()).ShouldBe((dryId, true));
        }
        finally
        {
            factory.Host.RepositoryIdentity = null;
        }
    }
}
