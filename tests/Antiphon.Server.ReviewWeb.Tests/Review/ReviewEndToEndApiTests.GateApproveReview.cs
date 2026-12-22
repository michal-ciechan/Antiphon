using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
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
    /// GitHub #343: with <c>GateApprovePostsReview</c> <c>review</c>, a person's Approve at the approval gate posts one approving review by
    /// the bot at the reviewed head that names the person, the gate and why it asked; so on a branch that requires one approving review
    /// the merge gate shows nothing missing and its Merge succeeds.
    /// </summary>
    [Test]
    public async Task C343_a_gate_approve_posts_one_approving_review_naming_the_person_so_a_protected_branch_merges()
    {
        const int number = 3430;
        var pr = factory.Host.Open(number, "Change the lease contract", "dana", BaseSha, HeadSha, Files, Diff);
        pr.RequiredApprovals = 1;
        factory.Decisions.Categorise(externalContract: 0.9);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var configured = policy.GateApprovePostsReview;
        using var client = factory.CreateClient();
        try
        {
            policy.GateApprovePostsReview = ReviewGateApprovalReview.Review;
            var id = await StartRunAsync(client, number);
            var run = await WaitForGateAsync(client, id, "ApprovalGate");
            await DecideAsync(client, OpenGate(run, "ApprovalGate"), "lee");

            run = await WaitForGateAsync(client, id, "MergeGate");
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha], "one approving review, at the reviewed head");
            var body = pr.Read(p => p.ApprovalBodies.ShouldHaveSingleItem());
            body.ShouldStartWith($"Approved in Antiphon by lee at the approval gate ([view the review in Antiphon](<https://antiphon.test/reviews/{id}>)).");
            body.ShouldContain($"The gate asked a person because:\n- {ReviewSummaryRenderer.Literal(ExternalContractReason)}");
            OpenGate(run, "MergeGate").GetProperty("reasons").EnumerateArray().Select(r => r.GetString()!)
                .ShouldNotContain(r => r.Contains("still needs", StringComparison.Ordinal), "the bot's review satisfies the branch");
            (await ApprovalRecordAsync(Guid.Parse(id))).GateReview.ShouldBe("posted");

            await DecideAsync(client, OpenGate(run, "MergeGate"), "lee");
            await WaitForAsync(client, id, "AwaitingMerge");
            pr.Read(p => p.Merges.ToList()).ShouldBe([(HeadSha, "rebase")]);
        }
        finally
        {
            policy.GateApprovePostsReview = configured;
        }
    }

    /// <summary>
    /// GitHub #343: with <c>none</c> (the default) the gate approval posts no review, so on a branch that requires one the merge gate says
    /// GitHub still needs an approving review before anyone presses Merge (a reason on the gate and a run warning); a Merge pressed anyway is
    /// refused with GitHub's 405, and the run and the PR say why instead of parking silently.
    /// </summary>
    [Test]
    public async Task C343_without_a_gate_review_the_merge_gate_says_github_needs_one_and_a_refused_merge_is_explained()
    {
        const int number = 3431;
        var pr = factory.Host.Open(number, "Change the lease contract", "dana", BaseSha, HeadSha, Files, Diff);
        pr.RequiredApprovals = 1;
        factory.Decisions.Categorise(externalContract: 0.9);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();

        var id = await StartRunAsync(client, number);
        var run = await WaitForGateAsync(client, id, "ApprovalGate");
        await DecideAsync(client, OpenGate(run, "ApprovalGate"), "lee");
        run = await WaitForGateAsync(client, id, "MergeGate");
        pr.Read(p => p.Approvals.Count).ShouldBe(0, "none posts no review");
        (await ApprovalRecordAsync(Guid.Parse(id))).GateReview.ShouldBeNull();
        var needs = $"GitHub still needs 1 approving review from someone with write access before it will merge (https://github.test/acme/widgets/pull/{number})";
        OpenGate(run, "MergeGate").GetProperty("reasons").EnumerateArray().Select(r => r.GetString()!).ShouldContain(r => r.StartsWith(needs, StringComparison.Ordinal));
        (await NodeAsync(Guid.Parse(id), "merge-gate")).Warnings.ShouldNotBeNull().ShouldContain(w => w.StartsWith(needs, StringComparison.Ordinal));

        await DecideAsync(client, OpenGate(run, "MergeGate"), "lee");
        await WaitForAsync(client, id, "AwaitingMerge");
        pr.Read(p => p.Merges.Count).ShouldBe(0);
        var merge = await NodeAsync(Guid.Parse(id), "merge");
        merge.Summary.ShouldNotBeNull().ShouldContain("GitHub needs an approving review before it merges (GitHub PUT repos/acme/widgets/pulls/3431/merge: "
            + "HTTP 405: At least 1 approving review is required by reviewers with write access)");
        merge.Warnings.ShouldNotBeNull().ShouldContain(w => w.Contains("Review:Policy:GateApprovePostsReview to review", StringComparison.Ordinal));
        pr.Read(p => p.ConversationReplies.Last()).ShouldStartWith("**Antiphon review** · merge: GitHub needs an approving review before it merges");
    }

    [Test]
    public async Task C2609_skipped_gate_posts_no_approval(CancellationToken ct)
    {
        var pr = OpenContractPr(26090);
        pr.RequiredApprovals = 1;
        using var client = factory.CreateClient();
        using var created = await client.PostAsJsonAsync("/api/review-runs", new
        {
            host = "GitHub", repo = "acme/widgets", prNumber = pr.Number,
            workflowOverlay = """
                extends: pr-review
                set:
                  "human-approve.params.optional": true
                """,
            policyOverrides = new
            {
                gateApprovePostsReview = "review",
                acceptHostApproval = "approve",
                gatesOff = new Dictionary<string, string[]> { ["human-approve"] = ["acme/widgets"] },
            },
        }, ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(ct));
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();
        var parked = await WaitForGateAsync(client, id.ToString(), "MergeGate");
        Node(parked, 1, "needs-human-approval").GetProperty("outcome").GetString().ShouldBe("yes", "skip-route");
        var node = Node(parked, 1, "human-approve");
        (node.GetProperty("status").GetString(), node.GetProperty("outcome").GetString()).ShouldBe(("Succeeded", "approve"), "skip-edge");
        node.GetProperty("summary").GetString()!.ShouldContain("passed without a person", Case.Sensitive, "skip-summary");

        await using var scope = factory.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        var run = await db.ReviewRuns.AsNoTracking().Include(r => r.Subject).Include(r => r.Iterations).SingleAsync(r => r.Id == id, ct);
        ReviewPolicyLayering.LayeredPolicyOf(run.EffectivePolicy).ShouldNotBeNull("skip-stamp").GateApprovePostsReview.ShouldBe("review", "skip-mode");
        (await db.ReviewGates.AnyAsync(g => g.RunId == id && g.Kind == ReviewGateKind.ApprovalGate, ct)).ShouldBeFalse("skip-row");
        pr.Read(p => p.Approvals.Count).ShouldBe(0, "skip-votes");
        pr.Read(p => p.ApprovalBodies.Count).ShouldBe(0, "skip-bodies");
        pr.Status("antiphon/approval", HeadSha).ShouldNotBeNull().State.ShouldBe(CodeHostStatusState.Success, "skip-status");
        var saved = await NodeAsync(id, "human-approve");
        var approval = ReviewWalk.Output<ApprovalRecord>(saved).ShouldNotBeNull("skip-record");
        approval.ApprovedSha.ShouldBe(HeadSha, "skip-sha");
        approval.GateReview.ShouldBeNull("skip-result");
        await AssertUnmetAsync(parked, pr.Number);

        // Replay the saved node, then vary one piece of approval evidence at a time without waking the parked run.
        var walk = new ReviewWalk(sp, sp.GetRequiredService<IReviewWalkStore>(), sp.GetRequiredService<IUnitOfWork>(),
            run, run.Iterations.Single(), sp.GetRequiredService<ReviewWorkflowService>().Default, TimeProvider.System);
        int StatusWrites() => pr.Read(p => p.Statuses.Count(s => s.Status.Context == "antiphon/approval"));
        var writes = StatusWrites();
        var output = saved.OutputJson;
        await ReviewDecideSteps.ApplyGateApprovalAsync(walk, saved, ct);
        (StatusWrites() - writes).ShouldBe(0, "replay-status-delta");
        pr.Read(p => p.Approvals.Count).ShouldBe(0, "replay-votes");
        saved.OutputJson.ShouldBe(output, "replay-output");

        var gate = new ReviewGate
        {
            Id = Guid.NewGuid(), RunId = id, NodeId = saved.NodeId, Iteration = saved.Iteration, Kind = ReviewGateKind.ApprovalGate,
            Status = ReviewQueueItemStatus.Done, OpenedAt = walk.Now(), DecidedAt = walk.Now(), DecidedBy = "lee",
            Decision = ReviewGateDecision.Close,
        };
        db.ReviewGates.Add(gate);
        await CheckAsync("closed", gate.Id);
        gate.Decision = ReviewGateDecision.Approve;
        await CheckAsync("foreign", Guid.NewGuid());
        gate.DecidedBy = "   ";
        await CheckAsync("blank", gate.Id);
        gate.DecidedBy = "lee";
        gate.HostApprovalJson = ReviewHostApproval.Serialize(new("lee", "93401", HeadSha, walk.Now(), ReviewHostApproval.Approved, HeadSha, 0, walk.Now()));
        await CheckAsync("host", gate.Id);
        pr.Status("antiphon/approval", HeadSha).ShouldNotBeNull().Description.ShouldBe("Approved by lee on GitHub (review 93401)", "host-attribution");

        // Keep the queued state private to this transaction so the dismissal always precedes the next executor call.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        gate.HostApprovalJson = ReviewHostApproval.Serialize(new("lee", "93402", HeadSha, walk.Now(), ReviewHostApproval.Approved, HeadSha, 0, walk.Now()));
        await db.SaveChangesAsync(ct);
        await db.ReviewRuns.Where(r => r.Id == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ReviewRunStatus.Queued), ct);
        var service = ActivatorUtilities.CreateInstance<ReviewService>(sp, new ReviewViewer("ops", null, []));
        var dismissal = await service.PlanHostApprovalAsync(id, new("93402", "lee", "dismissed", HeadSha, "dismissed", "MEMBER"), ct);
        dismissal.Changed.ShouldBeTrue("host-dismissal");
        ReviewHostApproval.Read(gate.HostApprovalJson).ShouldNotBeNull().DismissedAt.ShouldNotBeNull("host-dismissed-at");
        await db.ReviewRuns.Where(r => r.Id == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ReviewRunStatus.AtGate), ct);
        // The status sender observes only decisions committed by the owning transaction.
        await transaction.CommitAsync(ct);
        writes = StatusWrites();
        await CheckAsync("dismissed-host", gate.Id);
        (StatusWrites() - writes).ShouldBe(1, "dismissed-host-status");
        pr.Status("antiphon/approval", HeadSha).ShouldNotBeNull().Description.ShouldBe("Approved by lee on GitHub (review 93402)", "dismissed-host-attribution");

        gate.HostApprovalJson = null;
        try
        {
            lock (pr)
                pr.HeadSha = FixedHeadSha;
            await CheckAsync("moved", gate.Id, "not posted: the head moved from the reviewed bbbbbbb to ccccccc");
        }
        finally
        {
            lock (pr)
                pr.HeadSha = HeadSha;
        }

        async Task CheckAsync(string scenario, Guid outputId, string? expected = null)
        {
            await db.SaveChangesAsync(ct);
            var execution = new ReviewNodeExecution
            {
                Id = Guid.NewGuid(), RunId = id, NodeId = saved.NodeId, Iteration = saved.Iteration, Kind = ReviewNodeKind.Gate,
                Status = ReviewNodeStatus.Succeeded, Outcome = "approve", OutputJson = ReviewWalk.ToJson(new GateOutput(outputId, [])),
            };
            await ReviewDecideSteps.ApplyGateApprovalAsync(walk, execution, ct);
            pr.Read(p => p.Approvals.Count).ShouldBe(0, $"{scenario}-votes");
            pr.Read(p => p.ApprovalBodies.Count).ShouldBe(0, $"{scenario}-bodies");
            ReviewWalk.Output<ApprovalRecord>(execution).ShouldNotBeNull($"{scenario}-record").GateReview.ShouldBe(expected, $"{scenario}-result");
        }
    }

    [Test]
    public async Task C2609_round_limit_approval()
    {
        const string reason = "1 bot-only rounds without a human (limit 1)";
        var pr = OpenMinorPr(26091, "blocker");
        using var client = factory.CreateClient();
        var id = await StartWithOverridesAsync(client, pr.Number, new { gateApprovePostsReview = "review", humanGateAfterBotOnlyRounds = 1 });
        var run = await WaitForGateAsync(client, id, "ReviewGate");
        var route = Node(run, 1, "route");
        route.GetProperty("outcome").GetString().ShouldBe("bot-round-limit", "limit-route");
        route.GetProperty("summary").GetString()!.ShouldContain("1 open findings above the bar (F1 blocker)", Case.Sensitive, "limit-blocker");
        var gate = OpenGate(run, "ReviewGate");
        gate.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).ShouldContain(reason, "limit-gate-reason");
        var (_, record) = await ApproveToMergeAsync(client, id, gate, pr, "human-review", assignee: "LeE");
        pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha], "limit-votes");
        var body = pr.Read(p => p.ApprovalBodies.ShouldHaveSingleItem("limit-body")).ReplaceLineEndings("\n");
        body.ShouldStartWith($"Approved in Antiphon by lee at the review gate ([view the review in Antiphon](<https://antiphon.test/reviews/{id}>)).", Case.Sensitive, "limit-by");
        body.ShouldContain($"The gate asked a person because:\n- {ReviewSummaryRenderer.Literal(reason)}", Case.Sensitive, "limit-reason");
        record.GateReview.ShouldBe("posted", "limit-result");
    }

    [Test]
    public async Task C2609_existing_bot_approval()
    {
        var pr = OpenContractPr(26092);
        using var client = factory.CreateClient();
        var id = await StartWithOverridesAsync(client, pr.Number, new { gateApprovePostsReview = "review" });
        var gate = OpenGate(await WaitForGateAsync(client, id, "ApprovalGate"), "ApprovalGate");
        var attempts = 0;
        lock (pr)
        {
            pr.Approvals.Add(HeadSha);
            pr.ApproveFailure = () => { attempts++; return null; };
        }
        var (_, record) = await ApproveToMergeAsync(client, id, gate, pr, "human-approve");
        pr.Read(_ => attempts).ShouldBe(0, "reuse-attempts");
        pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha], "reuse-votes");
        pr.Read(p => p.ApprovalBodies.Count).ShouldBe(0, "reuse-bodies");
        record.GateReview.ShouldBe("not posted: the bot already approved bbbbbbb", "reuse-result");
    }

    [Test]
    public async Task C2609_review_forbidden()
    {
        const string refusal = "HTTP 403: review-machine cannot approve this PR";
        var pr = OpenContractPr(26093);
        pr.RequiredApprovals = 1;
        var attempts = 0;
        pr.ApproveFailure = () => { attempts++; return new CodeHostException(CodeHostFailureKind.Rejected, refusal, 403); };
        using var client = factory.CreateClient();
        var id = await StartWithOverridesAsync(client, pr.Number, new { gateApprovePostsReview = "review" });
        var gate = OpenGate(await WaitForGateAsync(client, id, "ApprovalGate"), "ApprovalGate");
        var (parked, record) = await ApproveToMergeAsync(client, id, gate, pr, "human-approve");
        pr.Read(_ => attempts).ShouldBe(1, "refused-attempts");
        pr.Read(p => p.Approvals.Count).ShouldBe(0, "refused-votes");
        pr.Read(p => p.ApprovalBodies.Count).ShouldBe(0, "refused-bodies");
        record.GateReview.ShouldBe($"not posted: {refusal}", "refused-result");
        await AssertUnmetAsync(parked, pr.Number);

        // Both decisions are permitted locally. Neither person can authorize a vote on the PR.
        var other = OpenContractPr(26094);
        var otherId = await StartWithOverridesAsync(client, other.Number, new { gateApprovePostsReview = "review" });
        var otherGate = OpenGate(await WaitForGateAsync(client, otherId, "ApprovalGate"), "ApprovalGate");
        await ApproveToMergeAsync(client, otherId, otherGate, other, "human-approve", assignee: "kim");

        var author = OpenContractPr(26095);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var previous = policy.AuthorMayDecideRepos;
        try
        {
            policy.AuthorMayDecideRepos = [.. previous, "acme/widgets"];
            var authorId = await StartWithOverridesAsync(client, author.Number, new { gateApprovePostsReview = "review" });
            var authorGate = OpenGate(await WaitForGateAsync(client, authorId, "ApprovalGate"), "ApprovalGate");
            await ApproveToMergeAsync(client, authorId, authorGate, author, "human-approve", by: "DANA");
        }
        finally
        {
            policy.AuthorMayDecideRepos = previous;
        }
        (other.Read(p => p.Approvals.Count), author.Read(p => p.Approvals.Count)).ShouldBe((0, 0), "non-assignee and PR author votes");
        (other.Read(p => p.ApprovalBodies.Count), author.Read(p => p.ApprovalBodies.Count)).ShouldBe((0, 0), "non-assignee and PR author bodies");

        await AssertStalePassCannotAuthorizeVoteAsync(client);
    }

    private async Task AssertStalePassCannotAuthorizeVoteAsync(HttpClient client)
    {
        var pr = OpenContractPr(26096);
        var executor = factory.Services.GetRequiredService<IOptions<ReviewExecutorSettings>>().Value;
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var enabled = executor.Enabled;
        var permission = settings.HeaderViewerRequiredRepoPermission;
        try
        {
            // Pause subsequent polls from inside the first walk. The queued approval must wait for the pass to finish.
            factory.Decisions.BeforeDecision = _ => executor.Enabled = false;
            var id = await StartWithOverridesAsync(client, pr.Number, new { gateApprovePostsReview = "review" });
            var gate = OpenGate(await WaitForGateAsync(client, id, "ApprovalGate"), "ApprovalGate");
            executor.Enabled.ShouldBeFalse("pause-before-approval");
            var gateId = gate.GetProperty("id").GetGuid();
            using var assigned = await client.PostAsJsonAsync($"/api/review-gates/{gateId}/assign", new { login = "kim" });
            assigned.StatusCode.ShouldBe(HttpStatusCode.OK, await assigned.Content.ReadAsStringAsync());

            // PassAsync has read Kim's open gate when it asks for permission. Commit Lee's decision in a separate request.
            settings.HeaderViewerRequiredRepoPermission = "write";
            factory.RepoAccess.LoginPermission = async login =>
            {
                if (login == "kim")
                    await DecideAsync(client, gate, "lee");
                return "write";
            };
            using var request = Request(HttpMethod.Post, $"/api/review-gates/{gateId}/pass", "kim", new { reason = "Away" });
            using var passed = await client.SendAsync(request);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var saved = await db.ReviewGates.AsNoTracking().Include(g => g.Passes).SingleAsync(g => g.Id == gateId);
            saved.Decision.ShouldBe(ReviewGateDecision.Approve, "concurrent-decision");
            saved.DecidedBy.ShouldBe("lee", "concurrent-decider");

            executor.Enabled = enabled;
            factory.Services.GetRequiredService<ReviewExecutorSignal>().Wake();
            await WaitForGateAsync(client, id, "MergeGate");
            pr.Read(p => p.Approvals.Count).ShouldBe(0, "stale-pass-votes");
            var record = await ApprovalRecordAsync(saved.RunId);
            (record.ApprovedSha, record.By).ShouldBe((HeadSha, "lee"), "concurrent-approval");
            record.GateReview.ShouldBeNull("stale-pass-review");
            passed.StatusCode.ShouldBe(HttpStatusCode.Conflict, "stale-pass-conflict");
            (await passed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().ShouldBe("review_gate_decided");
            (saved.Status, saved.AssigneeLogin).ShouldBe((ReviewQueueItemStatus.Done, "kim"), "decision-assignee");
            saved.Passes.ShouldBeEmpty("no-late-pass");
        }
        finally
        {
            factory.Decisions.BeforeDecision = null;
            factory.RepoAccess.LoginPermission = null;
            settings.HeaderViewerRequiredRepoPermission = permission;
            executor.Enabled = enabled;
        }
    }

    private ScriptedPr OpenContractPr(int number)
    {
        var pr = factory.Host.Open(number, "Change the lease contract", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.9);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        return pr;
    }

    private async Task<(JsonElement Parked, ApprovalRecord Record)> ApproveToMergeAsync(HttpClient client, string id,
        JsonElement gate, ScriptedPr pr, string nodeId, string by = "lee", string? assignee = null)
    {
        var gateId = gate.GetProperty("id").GetGuid();
        if (assignee is not null)
        {
            using var assigned = await client.PostAsJsonAsync($"/api/review-gates/{gateId}/assign", new { login = assignee });
            assigned.StatusCode.ShouldBe(HttpStatusCode.OK, await assigned.Content.ReadAsStringAsync());
        }
        await DecideAsync(client, gate, by);
        var parked = await WaitForGateAsync(client, id, "MergeGate");
        var runId = Guid.Parse(id);
        await using var scope = factory.Services.CreateAsyncScope();
        var decided = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewGates.AsNoTracking()
            .SingleAsync(g => g.RunId == runId && g.Id == gateId);
        (decided.NodeId, decided.Iteration, decided.Status).ShouldBe((nodeId, 1, ReviewQueueItemStatus.Done), "saved-gate");
        decided.Decision.ShouldBe(ReviewGateDecision.Approve, "saved-decision");
        decided.AssigneeLogin.ShouldBe(assignee, "saved-assignee");
        decided.DecidedBy.ShouldBe(by, "saved-person");
        pr.Status("antiphon/approval", HeadSha).ShouldNotBeNull().State.ShouldBe(CodeHostStatusState.Success, "approval-status");
        var record = ReviewWalk.Output<ApprovalRecord>(await NodeAsync(runId, nodeId)).ShouldNotBeNull("saved-approval");
        (record.ApprovedSha, record.By).ShouldBe((HeadSha, by), "approval-head-person");
        return (parked, record);
    }

    private async Task AssertUnmetAsync(JsonElement parked, int number)
    {
        var needs = $"GitHub still needs 1 approving review from someone with write access before it will merge (https://github.test/acme/widgets/pull/{number})";
        OpenGate(parked, "MergeGate").GetProperty("reasons").EnumerateArray().Select(r => r.GetString()!)
            .ShouldContain(r => r.StartsWith(needs, StringComparison.Ordinal), "unmet-reason");
        (await NodeAsync(parked.GetProperty("id").GetGuid(), "merge-gate")).Warnings.ShouldNotBeNull()
            .ShouldContain(w => w.StartsWith(needs, StringComparison.Ordinal), "unmet-warning");
    }

    private static async Task DecideAsync(HttpClient client, JsonElement gate, string by)
    {
        using var request = Request(HttpMethod.Post, $"/api/review-gates/{gate.GetProperty("id").GetString()}/decision", by, new { decision = "Approve" });
        using var decided = await client.SendAsync(request);
        decided.StatusCode.ShouldBe(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());
    }

    private async Task<Antiphon.Server.Domain.Entities.ReviewNodeExecution> NodeAsync(Guid runId, string nodeId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewNodeExecutions.AsNoTracking()
            .Where(n => n.RunId == runId && n.NodeId == nodeId && n.ItemKey == null).OrderByDescending(n => n.Sequence).FirstAsync();
    }

    private async Task<ApprovalRecord> ApprovalRecordAsync(Guid runId) =>
        ReviewWalk.Output<ApprovalRecord>(await NodeAsync(runId, "human-approve")).ShouldNotBeNull();
}
