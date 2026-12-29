using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2410: a push must not close an open bot-round-limit human-review gate.
/// The executor stays off, so a decision only records the transition.
/// </summary>
[Category("Integration")]
[ClassDataSource<ReviewBotRoundLimitGateHoldTests.Factory>(Shared = SharedType.PerClass)]
public sealed class ReviewBotRoundLimitGateHoldTests(ReviewBotRoundLimitGateHoldTests.Factory factory)
{
    private const string Repo = "acme/hold";
    private const string CommandRepo = "acme/gate-commands";
    private static readonly CodeHostRepositoryIdentity CommandIdentity = new(new Uri("https://github.example/api/v3/"), 25703);
    private const string HoldDescription = "Human review is still required; a push does not close this gate";
    private static readonly string BaseSha = new('a', 40);
    private static readonly string ReviewedHead = new('b', 40);
    private static readonly string PushedHead = new('c', 40);
    private static readonly string SecondHead = new('d', 40);
    private static readonly DateTime SeedTime = new(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
    private static int _nextPr = 241000;
    private static readonly SemaphoreSlim RevisionGate = new(1, 1);

    [Test]
    public async Task C2554_pause_and_resume_leave_the_bot_limit_gate_status_intact(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        var key = new CodeHostRepositoryIdentity(new Uri("https://github.example/api/v3/"), 2554).Key;
        var seeded = await SeedAsync(ct, repositoryKey: key);
        var path = $"/api/review-runs/{seeded.RunId}";
        (await client.PostAsJsonAsync($"{path}/pause", new { }, ct)).EnsureSuccessStatusCode();
        seeded.Pr.Push(PushedHead, [], "");
        (await client.PostAsync($"{path}/refresh", null, ct)).EnsureSuccessStatusCode();
        seeded.Pr.Status(ReviewWalk.ApprovalStatusContext, PushedHead).ShouldNotBeNull().Description.ShouldBe(HoldDescription);
        (await client.PostAsync($"{path}/resume", null, ct)).EnsureSuccessStatusCode();
        var status = seeded.Pr.Status(ReviewWalk.ApprovalStatusContext, PushedHead).ShouldNotBeNull();
        status.State.ShouldBe(CodeHostStatusState.Pending);
        status.Description.ShouldBe(HoldDescription);
        (await GateAsync(seeded.RunId, ct)).Status.ShouldBe(ReviewQueueItemStatus.Unassigned);
    }

    [Test]
    public async Task Push_while_the_bot_round_limit_gate_is_open_leaves_it_open(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        var seeded = await SeedAsync(ct);
        seeded.Pr.Push(PushedHead, [], "");
        using var response = await client.PostAsync($"/api/review-runs/{seeded.RunId}/refresh", null, ct);
        var refreshBody = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode != HttpStatusCode.Accepted)
            throw new InvalidOperationException(refreshBody);

        var gate = await GateAsync(seeded.RunId, ct);
        gate.Status.ShouldBe(ReviewQueueItemStatus.Unassigned);
        gate.Decision.ShouldBeNull();
        gate.DecidedBy.ShouldBeNull();
        gate.Reasons.ShouldNotContain(reason => reason.StartsWith("superseded:", StringComparison.Ordinal));
        var run = await RunAsync(seeded.RunId, ct);
        run.Nodes.Single(node => node.NodeId == "human-review" && node.ItemKey == null).Status.ShouldBe(ReviewNodeStatus.Waiting);
        run.Round.ShouldBe(3);
        run.BotOnlyRounds.ShouldBe(3);
        run.Iterations.Count.ShouldBe(1);
        run.Status.ShouldBe(ReviewRunStatus.AtGate);
        run.BehindHeadSha.ShouldBe(PushedHead);
        run.BehindSince.ShouldNotBeNull();
        run.Subject.HeadSha.ShouldBe(ReviewedHead);
        var shortHead = ReviewIntake.Short(PushedHead);
        shortHead.ShouldBe("ccccccc");
        gate.Reasons.ShouldContain($"head now {shortHead}");
        var status = seeded.Pr.Status(ReviewWalk.ApprovalStatusContext, PushedHead).ShouldNotBeNull();
        status.Description.ShouldBe(HoldDescription);
        ReviewService.BotRoundLimitHoldDescription.ShouldBe(HoldDescription);
        status.State.ShouldBe(CodeHostStatusState.Pending);
        AnnouncesBehind(seeded.Pr).ShouldBeFalse();
        var replies = seeded.Pr.Read(pr => pr.ConversationReplies.Count);
        replies.ShouldBe(1);
        seeded.Pr.Read(pr => pr.ConversationReplies.Single()).ShouldContain("Another round");

        seeded.Pr.Push(SecondHead, [], "");
        using var again = await client.PostAsync($"/api/review-runs/{seeded.RunId}/refresh", null, ct);
        again.StatusCode.ShouldBe(HttpStatusCode.Accepted, await again.Content.ReadAsStringAsync(ct));
        var after = await RunAsync(seeded.RunId, ct);
        after.Iterations.Count.ShouldBe(1);
        after.Round.ShouldBe(3);
        after.BotOnlyRounds.ShouldBe(3);
        after.BehindHeadSha.ShouldBe(SecondHead);
        after.Status.ShouldBe(ReviewRunStatus.AtGate);
        (await GateAsync(seeded.RunId, ct)).Status.ShouldBe(ReviewQueueItemStatus.Unassigned);
        seeded.Pr.Read(pr => pr.ConversationReplies.Count).ShouldBe(replies);
        seeded.Pr.Status(ReviewWalk.ApprovalStatusContext, SecondHead).ShouldNotBeNull().Description.ShouldBe(HoldDescription);

        var updateOnly = await SeedAsync(ct);
        updateOnly.Pr.Push(PushedHead, [], "");
        var fresh = await factory.Host.GetPullRequestAsync(new CodeHostTarget("github", ReviewHost.GitHub, Repo, updateOnly.Number), ct);
        // The poller calls this outside a request. A raw scope has no HTTP user, so ReviewViewer cannot resolve.
        await using (var scope = ReviewSystemViewer.CreateScope(factory.Services.GetRequiredService<IServiceScopeFactory>(), "antiphon"))
        {
            var service = scope.ServiceProvider.GetRequiredService<ReviewService>();
            await service.RefreshAsync(updateOnly.RunId, null, ct, fresh: fresh, updateOnly: true);
        }

        (await GateAsync(updateOnly.RunId, ct)).Status.ShouldBe(ReviewQueueItemStatus.Unassigned);
        AnnouncesBehind(updateOnly.Pr).ShouldBeFalse();
        (await RunAsync(updateOnly.RunId, ct)).BehindHeadSha.ShouldBe(PushedHead);
    }

    /// <summary>
    /// GitHub #310 (was CARD-2410's review_run_at_gate): after a push at the bot-round-limit gate, a person's round request (the run page's
    /// Review latest changes, a queue row) decides the gate as Another round, as them, with the steer: one round on the latest head. The
    /// author, who may not decide the gate, gets 403 with the reason and nothing is decided; a comment command (not a person's click)
    /// still gets review_run_at_gate, and its message names the way.
    /// </summary>
    [Test]
    public async Task C310_a_persons_round_request_after_a_push_on_the_bot_round_limit_gate_decides_it_as_another_round(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        var seeded = await SeedAsync(ct);
        seeded.Pr.Push(PushedHead, [], "");
        using (var refresh = await client.PostAsync($"/api/review-runs/{seeded.RunId}/refresh", null, ct))
            refresh.StatusCode.ShouldBe(HttpStatusCode.Accepted, await refresh.Content.ReadAsStringAsync(ct));

        using (var asAuthor = seeded.Click())
        {
            asAuthor.Headers.Add("X-Review-Viewer", "author");
            using var refused = await client.SendAsync(asAuthor, ct);
            await AssertProblemAsync(refused, HttpStatusCode.Forbidden, "review_gate_not_decider");
        }
        (await GateAsync(seeded.RunId, ct)).Status.ShouldBe(ReviewQueueItemStatus.Unassigned);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, new ReviewViewer("ops", null, []));
            var command = await Should.ThrowAsync<ConflictException>(() => service.RequestRoundAsync(seeded.RunId, null, "ops", "comment:310", ct));
            command.Code.ShouldBe("review_run_at_gate");
            command.Message.ShouldContain("Another round");
        }
        (await GateAsync(seeded.RunId, ct)).Status.ShouldBe(ReviewQueueItemStatus.Unassigned);

        using var response = await client.SendAsync(seeded.Click("Check the new commits"), ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        var gate = await GateAsync(seeded.RunId, ct);
        (gate.Status, gate.Decision, gate.DecidedBy, gate.SteerPrompt)
            .ShouldBe((ReviewQueueItemStatus.Done, (ReviewGateDecision?)ReviewGateDecision.AnotherRound, "ops", "Check the new commits"));
        var run = await RunAsync(seeded.RunId, ct);
        run.BotOnlyRounds.ShouldBe(0);
        run.BehindHeadSha.ShouldBeNull();
        run.Iterations.ShouldContain(iteration => iteration.Trigger == "another-round");
        run.Status.ShouldBe(ReviewRunStatus.Queued);

        await IntakeAsync(seeded, await AssertQueuedAsync(seeded, "Check the new commits", ct), ct);

        // Not behind, parked at the gate: a person's request is the gate's Another round too.
        var parked = await SeedAsync(ct);
        using var again = await client.SendAsync(parked.Click(), ct);
        again.StatusCode.ShouldBe(HttpStatusCode.OK, await again.Content.ReadAsStringAsync(ct));
        (await GateAsync(parked.RunId, ct)).Decision.ShouldBe(ReviewGateDecision.AnotherRound);
    }

    [Test]
    [NotInParallel("card-2410-hold-seam")]
    public async Task C2570_approval_click_decides_and_intakes(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        var key = new CodeHostRepositoryIdentity(new Uri("https://github.example/api/v3/"), 25701).Key;
        var seeded = await ApprovalAsync(ct, key);
        var pause = await PauseAsync(client, seeded, key, ct);
        var head = new string('1', 40);
        await BehindAsync(seeded, ct, head, pause);
        await HoldAsync(seeded, head, ct);
        var before = await RunAsync(seeded.RunId, ct);
        before.BehindCommits.ShouldBe(3);
        var notice = before.BehindNoticeCommentId.ShouldNotBeNull();
        notice.ShouldNotBeEmpty();
        using var response = await client.SendAsync(seeded.Click("  Review this change  "), ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        var queued = await AssertQueuedAsync(seeded, "Review this change", ct);
        (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("paused").GetProperty("by").GetString().ShouldBe("ops");
        using var busy = await client.SendAsync(seeded.Click("  Review this change  "), ct);
        await AssertProblemAsync(busy, HttpStatusCode.Conflict, "review_run_busy");
        var stillQueued = await AssertQueuedAsync(seeded, "Review this change", ct);
        AssertSameWork(queued, stillQueued);
        await IntakeAsync(seeded, queued, ct, restart: true, notice: notice);

        // After intake, park the same run at the same node in a later iteration. Replay the original HTTP request.
        var later = Guid.NewGuid();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var run = await db.ReviewRuns.Include(r => r.Nodes).SingleAsync(r => r.Id == seeded.RunId, ct);
            run.Status = ReviewRunStatus.AtGate;
            run.Stage = ReviewStage.HumanGate;
            run.WaitingOn = ReviewWaitingOn.Humans;
            db.ReviewNodeExecutions.Add(new ReviewNodeExecution
            {
                Id = Guid.NewGuid(), RunId = run.Id, NodeId = "human-approve", Kind = ReviewNodeKind.Gate, Iteration = 2,
                Sequence = run.Nodes.Max(n => n.Sequence) + 1, Status = ReviewNodeStatus.Waiting, StartedAt = SeedTime.AddDays(2),
            });
            db.ReviewGates.Add(new ReviewGate
            {
                Id = later, RunId = run.Id, NodeId = "human-approve", Kind = ReviewGateKind.ApprovalGate, Iteration = 2,
                Status = ReviewQueueItemStatus.Unassigned, OpenedAt = SeedTime.AddDays(2),
            });
            await db.SaveChangesAsync(ct);
        }
        var waiting = await RunAsync(seeded.RunId, ct);
        using var replay = await client.SendAsync(seeded.Click("  Review this change  "), ct);
        (await AssertProblemAsync(replay, HttpStatusCode.Conflict, "review_gate_changed")).ShouldContain("gate");
        using var missing = await client.PostAsJsonAsync(seeded.Rounds, new { }, ct);
        await AssertProblemAsync(missing, HttpStatusCode.Conflict, "review_gate_changed");
        var after = await RunAsync(seeded.RunId, ct);
        after.Status.ShouldBe(ReviewRunStatus.AtGate);
        after.Round.ShouldBe(4);
        AssertSameWork(waiting, after);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var gate = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewGates.SingleAsync(g => g.Id == later, ct);
            gate.Status.ShouldBe(ReviewQueueItemStatus.Unassigned);
            gate.Decision.ShouldBeNull();
            gate.DecidedBy.ShouldBeNull();
        }
        DecisionPosts(seeded).Length.ShouldBe(1);

        // The gate and its work must roll back together, even after EF sent the writes.
        var failed = await ApprovalAsync(ct);
        var original = await BehindAsync(failed, ct);
        factory.Cut.RunId = failed.RunId;
        try
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await Should.ThrowAsync<EnqueueFailure>(() =>
                AsOps(scope.ServiceProvider).RequestRoundFromViewerAsync(failed.RunId, null, "ops", failed.GateId, ct));
            factory.Cut.Failures.ShouldBe(1);
        }
        finally
        {
            factory.Cut.RunId = null;
        }
        await AssertUnchangedAsync(failed, original, ct);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IReviewWorkflowExecutorStore>();
            (await store.ClaimableRunIdsAsync(SeedTime, ct)).ShouldNotContain(failed.RunId);
        }
        using var retry = await client.SendAsync(failed.Click(), ct);
        retry.StatusCode.ShouldBe(HttpStatusCode.OK, await retry.Content.ReadAsStringAsync(ct));
        await IntakeAsync(failed, await AssertQueuedAsync(failed, null, ct), ct, notice: original.Run.BehindNoticeCommentId.ShouldNotBeNull());

        // A competing Close commits between the read and the locked decision.
        var race = await ApprovalAsync(ct);
        var parked = await BehindAsync(race, ct);
        var entered = 0;
        ReviewService.BeforeDecideWriteLockAsync = async (gateId, token) =>
        {
            if (gateId != race.GateId || Interlocked.Exchange(ref entered, 1) != 0)
                return;
            using var close = await client.PostAsJsonAsync($"/api/review-gates/{gateId}/decision", new { decision = "Close" }, token);
            close.StatusCode.ShouldBe(HttpStatusCode.OK, await close.Content.ReadAsStringAsync(token));
        };
        try
        {
            using var loser = await client.SendAsync(race.Click(), ct);
            await AssertProblemAsync(loser, HttpStatusCode.Conflict, "review_gate_decided");
        }
        finally
        {
            ReviewService.BeforeDecideWriteLockAsync = null;
        }
        (await GateAsync(race.RunId, ct)).Decision.ShouldBe(ReviewGateDecision.Close);
        var closed = await RunAsync(race.RunId, ct);
        closed.Status.ShouldBe(ReviewRunStatus.Closed);
        AssertSameWork(parked.Run, closed);
        DecisionPosts(race).Single().ShouldContain("closed by ops");
    }

    [Test]
    public async Task C2570_review_gate_refuses_unauthorized_rounds(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        var review = await SeedAsync(ct, routeOutcome: "findings");
        var original = await BehindAsync(review, ct);
        foreach (var (viewer, code, reason) in new[]
        {
            ("author", "review_gate_not_decider", "You are the author"),
            ("reader", "review_gate_repo_permission", "needs write permission"),
        })
        {
            using var request = review.Click();
            request.Headers.Add("X-Review-Viewer", viewer);
            using var refused = await client.SendAsync(request, ct);
            (await AssertProblemAsync(refused, HttpStatusCode.Forbidden, code)).ShouldContain(reason);
            await AssertUnchangedAsync(review, original, ct);
        }

        var restricted = await ApprovalAsync(ct, restricted: true);
        var blocked = await BehindAsync(restricted, ct);
        using var conflict = await client.SendAsync(restricted.Click(), ct);
        var message = await AssertProblemAsync(conflict, HttpStatusCode.Conflict, "review_run_at_gate");
        foreach (var text in new[] { message, BehindComment(restricted), Status(restricted, PushedHead) })
        {
            text.ShouldContain("gate");
            text.ShouldNotContain("Another round", Case.Insensitive);
            text.ShouldNotContain("/antiphon recheck");
        }
        await AssertUnchangedAsync(restricted, blocked, ct);
        using var allowed = await client.SendAsync(review.Click(), ct);
        allowed.StatusCode.ShouldBe(HttpStatusCode.OK, await allowed.Content.ReadAsStringAsync(ct));
        await AssertQueuedAsync(review, null, ct);

        using var agent = factory.CreateClient();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var keys = scope.ServiceProvider.GetRequiredService<ByoaKeyService>();
            var key = await keys.CreateAsync(new("ops", "ops", null, null, null), new("round writer", [ByoaScopes.ReviewsWrite]), ct);
            agent.DefaultRequestHeaders.Add(ByoaAuth.HeaderName, key.Secret);
        }
        var approval = await ApprovalAsync(ct);
        var ordinary = await SeedAsync(ct, routeOutcome: "findings");
        var approvalBefore = await BehindAsync(approval, ct);
        var reviewBefore = await BehindAsync(ordinary, ct);
        using var approvalAttempt = await agent.SendAsync(approval.Click(), ct);
        using var reviewAttempt = await agent.SendAsync(ordinary.Click(), ct);
        (approvalAttempt.StatusCode, reviewAttempt.StatusCode).ShouldBe((HttpStatusCode.Forbidden, HttpStatusCode.Forbidden));
        await AssertProblemAsync(approvalAttempt, HttpStatusCode.Forbidden, "byoa_key_not_allowed");
        await AssertProblemAsync(reviewAttempt, HttpStatusCode.Forbidden, "byoa_key_not_allowed");
        await AssertUnchangedAsync(approval, approvalBefore, ct);
        await AssertUnchangedAsync(ordinary, reviewBefore, ct);

        // A write-only key can still request a recheck away from a human gate.
        var merge = await MergeAsync(ct);
        await BehindAsync(merge, ct);
        using var stale = await client.SendAsync((merge with { GateId = review.GateId }).Click(), ct);
        await AssertProblemAsync(stale, HttpStatusCode.Conflict, "review_gate_changed");
        using var recheck = await agent.PostAsJsonAsync(merge.Rounds, new { }, ct);
        recheck.StatusCode.ShouldBe(HttpStatusCode.OK, await recheck.Content.ReadAsStringAsync(ct));
        (await RunAsync(merge.RunId, ct)).Iterations.Single(i => i.Iteration == 2).Trigger.ShouldBe("recheck");

        // Neither half of the parked identity alone confers decision authority.
        foreach (var mismatch in new[] { "node", "iteration", "merge" })
        {
            var other = mismatch == "merge" ? await MergeAsync(ct) : await ApprovalAsync(ct);
            await BehindAsync(other, ct);
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var gate = await db.ReviewGates.SingleAsync(g => g.Id == other.GateId, ct);
                if (mismatch == "node")
                    gate.NodeId = "human-review";
                if (mismatch == "iteration")
                    gate.Iteration++;
                await db.SaveChangesAsync(ct);
            }
            using var plain = await client.PostAsJsonAsync(other.Rounds, new { }, ct);
            plain.StatusCode.ShouldBe(HttpStatusCode.OK, await plain.Content.ReadAsStringAsync(ct));
            var superseded = await GateAsync(other.RunId, ct);
            superseded.Decision.ShouldBeNull(mismatch);
            superseded.DecidedBy.ShouldBeNull();
            superseded.Status.ShouldBe(ReviewQueueItemStatus.Done);
            (await RunAsync(other.RunId, ct)).Iterations.Single(i => i.Iteration == 2).Trigger.ShouldBe("recheck");
            DecisionPosts(other).ShouldBeEmpty();
        }
    }

    [Test]
    public async Task C2570_commands_and_notices_explain_the_gate(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        var seeded = await ApprovalAsync(ct, CommandIdentity.Key, repo: CommandRepo);
        var refusal = await PauseAsync(client, seeded, CommandIdentity.Key, ct);
        var head = new string('2', 40);
        var before = await BehindAsync(seeded, ct, head, refusal);
        foreach (var marker in new[] { "comment:2570", ReviewCommand.RequestPrefix + "ops", null })
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var conflict = await Should.ThrowAsync<ConflictException>(() =>
                AsOps(scope.ServiceProvider).RequestRoundAsync(seeded.RunId, null, "ops", marker, ct));
            conflict.Code.ShouldBe("review_run_at_gate");
            AssertGuidance(conflict.Message);
            await AssertUnchangedAsync(seeded, before, ct);
        }
        var notice = before.Run.BehindNoticeCommentId.ShouldNotBeNull();
        var body = BehindComment(seeded);
        AssertGuidance(body);
        body.ShouldContain(refusal);
        body.ShouldContain("3 new commits");
        body.ShouldContain(head[..7]);
        var paused = Status(seeded, head);
        AssertGuidance(paused);
        paused.ShouldContain("paused by ops");
        using var resume = await client.PostAsync($"/api/review-runs/{seeded.RunId}/resume", null, ct);
        resume.EnsureSuccessStatusCode();
        var resumed = Status(seeded, head);
        AssertGuidance(resumed);
        resumed.ShouldNotContain("paused");
        var again = await PauseAsync(client, seeded, CommandIdentity.Key, ct);
        AssertGuidance(Status(seeded, head));
        Status(seeded, head).ShouldContain("paused by ops");
        var next = new string('3', 40);
        var updated = await BehindAsync(seeded, ct, next, again);
        updated.Run.BehindNoticeCommentId.ShouldBe(notice);
        var edit = seeded.Pr.Read(pr => pr.ConversationEdits.Single());
        edit.CommentId.ShouldBe(notice);
        edit.Body.ShouldBe(BehindComment(seeded));
        AssertGuidance(edit.Body);
        edit.Body.ShouldContain(next[..7]);
        edit.Body.ShouldContain(again);
        await AssertCommandDeliveryAsync(seeded, ct);
        await AssertUnchangedAsync(seeded, updated, ct);

        var missed = await SeedAsync(ct, routeOutcome: "findings");
        missed.Pr.Push(PushedHead, [], "");
        (await RunAsync(missed.RunId, ct)).BehindHeadSha.ShouldBeNull();
        for (var i = 0; i < 2; i++)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await AsOps(scope.ServiceProvider).AnnounceMissedRoundAsync(missed.RunId, PushedHead, ct);
        }
        var failure = BehindComment(missed);
        failure.ShouldContain("the automatic round for these commits did not start");
        AssertGuidance(failure);
        AssertGuidance(Status(missed, PushedHead));
        missed.Pr.Read(pr => pr.ConversationEdits.Count).ShouldBe(0);
    }

    [Test]
    public async Task C2570_list_projects_selected_gate_rights(CancellationToken ct)
    {
        var review = await SeedAsync(ct, routeOutcome: "findings");
        var pending = await ApprovalAsync(ct);
        var restricted = await ApprovalAsync(ct, restricted: true);
        var idle = await ApprovalAsync(ct);
        var merge = await MergeAsync(ct);
        await BehindAsync(review, ct);
        await HoldAsync(pending, PushedHead, ct);
        (await RunAsync(pending.RunId, ct)).BehindHeadSha.ShouldBeNull();
        await BehindAsync(restricted, ct);
        await BehindAsync(merge, ct);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ReviewGates.Add(new ReviewGate
            {
                Id = Guid.NewGuid(), RunId = restricted.RunId, Kind = ReviewGateKind.ReviewGate, NodeId = "human-review", Iteration = 1,
                Status = ReviewQueueItemStatus.Unassigned, OpenedAt = SeedTime.AddMinutes(-1),
            });
            await db.SaveChangesAsync(ct);
        }

        foreach (var viewer in new[] { "ops", "author", "reader" })
        {
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Review-Viewer", viewer);
            var list = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs?repo={Repo}", ct);
            JsonElement Open(Seeded seed)
            {
                var gate = list.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == seed.RunId).GetProperty("openGate");
                gate.GetProperty("id").GetGuid().ShouldBe(seed.GateId);
                return gate;
            }

            var eligible = new[] { restricted, review, pending };
            foreach (var seed in eligible)
            {
                var gate = Open(seed);
                gate.TryGetProperty("allowedDecisions", out var decisions).ShouldBeTrue();
                decisions.EnumerateArray().Select(d => d.GetString()).ShouldBe(seed == restricted
                    ? new[] { "Approve", "Close" } : new[] { "Approve", "AnotherRound", "Close" });
                gate.GetProperty("viewerCanDecide").GetBoolean().ShouldBe(viewer == "ops");
                var reason = Reason(gate);
                if (viewer == "author")
                    reason.ShouldBe("You are the author");
                else if (viewer == "reader")
                    reason.ShouldNotBeNull().ShouldContain("needs write permission");
                else
                    reason.ShouldBeNull();
            }
            foreach (var seed in new[] { idle, merge })
                foreach (var field in new[] { "allowedDecisions", "viewerCanDecide", "viewerCannotDecideReason" })
                    (Open(seed).TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.Null).ShouldBeFalse(field);

            factory.ListCalls[viewer].ShouldBe(1);
            foreach (var seed in eligible)
            {
                var detail = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{seed.RunId}", ct);
                var full = detail.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("id").GetGuid() == seed.GateId);
                var summary = Open(seed);
                summary.GetProperty("allowedDecisions").GetRawText().ShouldBe(full.GetProperty("allowedDecisions").GetRawText());
                summary.GetProperty("viewerCanDecide").GetBoolean().ShouldBe(full.GetProperty("viewerCanDecide").GetBoolean());
                Reason(summary).ShouldBe(Reason(full));
            }
        }
        static string? Reason(JsonElement gate) => gate.TryGetProperty("viewerCannotDecideReason", out var reason) ? reason.GetString() : null;
    }

    [Test]
    public async Task Approve_after_a_push_on_the_bot_round_limit_gate_is_review_gate_head_moved(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        var seeded = await SeedAsync(ct);
        seeded.Pr.Push(PushedHead, [], "");
        using var refresh = await client.PostAsync($"/api/review-runs/{seeded.RunId}/refresh", null, ct);
        refresh.StatusCode.ShouldBe(HttpStatusCode.Accepted, await refresh.Content.ReadAsStringAsync(ct));

        using var response = await client.PostAsJsonAsync($"/api/review-gates/{seeded.GateId}/decision", new { decision = "Approve" }, ct);
        await AssertProblemAsync(response, HttpStatusCode.Conflict, "review_gate_head_moved");
    }

    [Test]
    public async Task Another_round_after_a_push_starts_intake_and_resets_bot_only_rounds(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        var seeded = await SeedAsync(ct);
        seeded.Pr.Push(PushedHead, [], "");
        using (var refresh = await client.PostAsync($"/api/review-runs/{seeded.RunId}/refresh", null, ct))
            refresh.StatusCode.ShouldBe(HttpStatusCode.Accepted, await refresh.Content.ReadAsStringAsync(ct));

        using var another = await client.PostAsJsonAsync($"/api/review-gates/{seeded.GateId}/decision", new { decision = "AnotherRound" }, ct);
        another.StatusCode.ShouldBe(HttpStatusCode.OK, await another.Content.ReadAsStringAsync(ct));
        var run = await RunAsync(seeded.RunId, ct);
        (await GateAsync(seeded.RunId, ct)).Decision.ShouldBe(ReviewGateDecision.AnotherRound);
        run.BotOnlyRounds.ShouldBe(0);
        run.BehindHeadSha.ShouldBeNull();
        run.BehindSince.ShouldBeNull();
        run.Iterations.ShouldContain(iteration => iteration.Trigger == "another-round");
        run.Status.ShouldBe(ReviewRunStatus.Queued);

        var closing = await SeedAsync(ct);
        closing.Pr.Push(PushedHead, [], "");
        using (var refresh = await client.PostAsync($"/api/review-runs/{closing.RunId}/refresh", null, ct))
            refresh.StatusCode.ShouldBe(HttpStatusCode.Accepted, await refresh.Content.ReadAsStringAsync(ct));
        var before = (await RunAsync(closing.RunId, ct)).Iterations.Count;
        using var close = await client.PostAsJsonAsync($"/api/review-gates/{closing.GateId}/decision", new { decision = "Close" }, ct);
        close.StatusCode.ShouldBe(HttpStatusCode.OK, await close.Content.ReadAsStringAsync(ct));
        var closed = await RunAsync(closing.RunId, ct);
        (await GateAsync(closing.RunId, ct)).Decision.ShouldBe(ReviewGateDecision.Close);
        closed.Status.ShouldBe(ReviewRunStatus.Closed);
        closed.BehindHeadSha.ShouldBeNull();
        closed.BehindSince.ShouldBeNull();
        closed.Iterations.Count.ShouldBe(before);
    }

    /// <summary>
    /// GitHub #308: a debounced push at the bot-round-limit gate holds no pending round (a push starts no round there), so no timer shows
    /// a round that will not come; an approval gate (which a push supersedes) still holds one.
    /// </summary>
    [Test]
    public async Task C308_a_debounced_push_at_the_bot_round_limit_gate_holds_no_pending_round(CancellationToken ct)
    {
        var held = await SeedAsync(ct);
        var approval = await SeedAsync(ct, nodeId: "human-approve", kind: ReviewGateKind.ApprovalGate, routeOutcome: "clean");
        await using var scope = factory.Services.CreateAsyncScope();
        var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, new ReviewViewer("ops", null, []));
        var now = DateTime.UtcNow;

        (await service.HoldRoundAsync(held.RunId, PushedHead, now, "author", 14400, null, ct)).ShouldBeNull();
        var run = await RunAsync(held.RunId, ct);
        (run.PendingRoundHead, run.PendingRoundDueAt).ShouldBe((null, null));

        (await service.HoldRoundAsync(approval.RunId, PushedHead, now, "author", 14400, null, ct)).ShouldNotBeNull().DueAt.ShouldBe(now.AddHours(4));
        (await RunAsync(approval.RunId, ct)).PendingRoundHead.ShouldBe(PushedHead);
    }

    /// <summary>
    /// GitHub #308 (follow-up): the event consumer can fall behind (#321), so a push event may be handled after the round on its head has
    /// started. A push of the head the run already took holds no round, and a hold recorded for a head before a round took it goes when
    /// that late event comes, so no second round waits for the same head.
    /// </summary>
    [Test]
    public async Task C308_a_late_push_event_for_the_head_the_run_already_took_holds_no_round(CancellationToken ct)
    {
        var approval = await SeedAsync(ct, nodeId: "human-approve", kind: ReviewGateKind.ApprovalGate, routeOutcome: "clean");
        var now = DateTime.UtcNow;
        ReviewPendingRoundRow admission;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, new ReviewViewer("ops", null, []));
            (await service.HoldRoundAsync(approval.RunId, ReviewedHead, now, "author", 14400, null, ct)).ShouldBeNull();
            (await RunAsync(approval.RunId, ct)).PendingRoundHead.ShouldBeNull();
            admission = (await service.HoldRoundAsync(approval.RunId, PushedHead, now, "author", 14400, null, ct)).ShouldNotBeNull();
            admission.DueAt.ShouldBe(now.AddHours(4));
        }

        // A round takes the pushed head before its (late) push event is handled.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var subject = await db.ReviewRuns.Where(run => run.Id == approval.RunId).Select(run => run.SubjectId).SingleAsync(ct);
            await db.ReviewSubjects.Where(row => row.Id == subject).ExecuteUpdateAsync(row => row.SetProperty(s => s.HeadSha, PushedHead), ct);
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, new ReviewViewer("ops", null, []));
            (await service.RoundStillPendingAsync(admission, ct)).ShouldBeFalse("its timer starts no second round");
            (await service.HoldRoundAsync(approval.RunId, PushedHead, now.AddMinutes(2), "author", 14400, null, ct)).ShouldBeNull();
        }

        var after = await RunAsync(approval.RunId, ct);
        (after.PendingRoundHead, after.PendingRoundDueAt, after.PendingRoundPushes).ShouldBe(((string?)null, (DateTime?)null, 0));
    }

    [Test]
    public async Task Push_while_an_approval_gate_is_open_still_supersedes_it(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        var approval = await SeedAsync(ct, "human-approve", ReviewGateKind.ApprovalGate, "clean");
        approval.Pr.Push(PushedHead, [], "");
        using var response = await client.PostAsync($"/api/review-runs/{approval.RunId}/refresh", null, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(ct));
        await AssertSupersededAsync(approval.RunId, "superseded: a push moved the head", ct);

        var overflow = await SeedAsync(ct, "human-review", ReviewGateKind.ReviewGate, "findings");
        overflow.Pr.Push(PushedHead, [], "");
        using var overflowResponse = await client.PostAsync($"/api/review-runs/{overflow.RunId}/refresh", null, ct);
        overflowResponse.StatusCode.ShouldBe(HttpStatusCode.Accepted, await overflowResponse.Content.ReadAsStringAsync(ct));
        await AssertSupersededAsync(overflow.RunId, "superseded: a push moved the head", ct);
    }

    [Test]
    public async Task A_closed_pull_request_still_supersedes_the_bot_round_limit_gate(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        var closed = await SeedAsync(ct);
        closed.Pr.Close();
        using var response = await client.PostAsync($"/api/review-runs/{closed.RunId}/refresh", null, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(ct));
        (await GateAsync(closed.RunId, ct)).Status.ShouldBe(ReviewQueueItemStatus.Done);
        (await GateAsync(closed.RunId, ct)).Reasons.ShouldContain(reason => reason.StartsWith("superseded: the PR was closed", StringComparison.Ordinal));
        (await RunAsync(closed.RunId, ct)).Status.ShouldBe(ReviewRunStatus.Closed);

        var merged = await SeedAsync(ct);
        merged.Pr.Merge();
        using var mergeResponse = await client.PostAsync($"/api/review-runs/{merged.RunId}/refresh", null, ct);
        mergeResponse.StatusCode.ShouldBe(HttpStatusCode.Accepted, await mergeResponse.Content.ReadAsStringAsync(ct));
        (await GateAsync(merged.RunId, ct)).Status.ShouldBe(ReviewQueueItemStatus.Done);
        (await GateAsync(merged.RunId, ct)).Reasons.ShouldContain(reason => reason.StartsWith("superseded: the PR was merged", StringComparison.Ordinal));
        (await RunAsync(merged.RunId, ct)).Status.ShouldBe(ReviewRunStatus.Merged);
    }

    /// <summary>
    /// The hold commits after <see cref="ReviewService.DecideAsync"/> has read a null
    /// <c>BehindHeadSha</c> and before <see cref="ReviewService.BeforeDecideWriteLockAsync"/> returns
    /// into the run write lock. Seam: <see cref="ReviewService.BeforeDecideWriteLockAsync"/>.
    /// </summary>
    [Test]
    [NotInParallel("card-2410-hold-seam")]
    public async Task Approve_that_races_the_hold_commit_is_review_gate_head_moved(CancellationToken ct)
    {
        var seeded = await SeedAsync(ct);
        seeded.Pr.Push(PushedHead, [], "");
        var fresh = await factory.Host.GetPullRequestAsync(new CodeHostTarget("github", ReviewHost.GitHub, Repo, seeded.Number), ct);
        ReviewService.BeforeDecideWriteLockAsync = async (gateId, token) =>
        {
            if (gateId != seeded.GateId)
                return;
            await RefreshUpdateOnlyAsync(seeded.RunId, fresh, token);
        };
        try
        {
            using var client = factory.CreateClient();
            using var response = await client.PostAsJsonAsync($"/api/review-gates/{seeded.GateId}/decision", new { decision = "Approve" }, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            var gate = await GateAsync(seeded.RunId, ct);
            var run = await RunAsync(seeded.RunId, ct);
            response.StatusCode.ShouldBe(HttpStatusCode.Conflict,
                $"body={body}; gateStatus={gate.Status}; gateDecision={gate.Decision}; runStatus={run.Status}");
            response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
            var problem = JsonSerializer.Deserialize<JsonElement>(body);
            problem.GetProperty("code").GetString().ShouldBe("review_gate_head_moved");
            gate.Status.ShouldBe(ReviewQueueItemStatus.Unassigned);
            gate.Decision.ShouldBeNull();
            run.Status.ShouldBe(ReviewRunStatus.AtGate);
        }
        finally
        {
            ReviewService.BeforeDecideWriteLockAsync = null;
        }
    }

    /// <summary>
    /// Two update-only pushes both reach <see cref="ReviewService.BeforeHoldReasonSaveAsync"/> after
    /// their locked saves. Each <c>head now</c> reason has to survive the other push.
    /// </summary>
    [Test]
    [NotInParallel("card-2410-hold-seam")]
    public async Task Overlapping_update_only_pushes_keep_both_head_now_reasons(CancellationToken ct)
    {
        var seeded = await SeedAsync(ct);
        seeded.Pr.Push(PushedHead, [], "");
        var first = await factory.Host.GetPullRequestAsync(new CodeHostTarget("github", ReviewHost.GitHub, Repo, seeded.Number), ct);
        seeded.Pr.Push(SecondHead, [], "");
        var second = await factory.Host.GetPullRequestAsync(new CodeHostTarget("github", ReviewHost.GitHub, Repo, seeded.Number), ct);

        using var barrier = CancellationTokenSource.CreateLinkedTokenSource(ct);
        barrier.CancelAfter(TimeSpan.FromSeconds(30));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        ReviewService.BeforeHoldReasonSaveAsync = async (runId, token) =>
        {
            if (runId != seeded.RunId)
                return;
            if (Interlocked.Increment(ref entered) == 1)
                await release.Task.WaitAsync(token);
            else
                release.TrySetResult();
        };
        try
        {
            await Task.WhenAll(
                RefreshUpdateOnlyAsync(seeded.RunId, first, barrier.Token),
                RefreshUpdateOnlyAsync(seeded.RunId, second, barrier.Token));
        }
        finally
        {
            ReviewService.BeforeHoldReasonSaveAsync = null;
        }

        var gate = await GateAsync(seeded.RunId, ct);
        gate.Status.ShouldBe(ReviewQueueItemStatus.Unassigned);
        gate.Reasons.ShouldContain($"head now {ReviewIntake.Short(PushedHead)}");
        gate.Reasons.ShouldContain($"head now {ReviewIntake.Short(SecondHead)}");
    }

    [Test]
    public async Task Approve_with_no_new_head_still_accepts(CancellationToken ct)
    {
        using var client = factory.CreateClient();
        var seeded = await SeedAsync(ct);
        using var response = await client.PostAsJsonAsync($"/api/review-gates/{seeded.GateId}/decision", new { decision = "Approve" }, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        var run = await RunAsync(seeded.RunId, ct);
        run.BotOnlyRounds.ShouldBe(0);
        run.Status.ShouldBe(ReviewRunStatus.Queued);
    }

    /// <summary>
    /// <see cref="ReviewService.BehindDescription"/> is not a substring of the recheck comment
    /// (that comment wraps the command in backticks). Either text is the behind announcement.
    /// </summary>
    private static bool AnnouncesBehind(ScriptedPr pr) => pr.Read(item => item.ConversationReplies.Any(reply =>
        reply.Contains(ReviewService.BehindDescription, StringComparison.Ordinal)
        || reply.Contains("/antiphon recheck", StringComparison.Ordinal)));

    private async Task AssertSupersededAsync(Guid runId, string reasonPrefix, CancellationToken ct)
    {
        var gate = await GateAsync(runId, ct);
        gate.Status.ShouldBe(ReviewQueueItemStatus.Done);
        gate.Reasons.ShouldContain(reason => reason.StartsWith(reasonPrefix, StringComparison.Ordinal));
        var run = await RunAsync(runId, ct);
        run.Round.ShouldBe(4);
        run.Iterations.ShouldContain(iteration => iteration.Trigger == "push");
    }

    private static ReviewService AsOps(IServiceProvider services) =>
        ActivatorUtilities.CreateInstance<ReviewService>(services, new ReviewViewer("ops", null, []));

    private Task<Seeded> ApprovalAsync(CancellationToken ct, string? key = null, bool restricted = false, string repo = Repo) =>
        SeedAsync(ct, "human-approve", ReviewGateKind.ApprovalGate, "clean", key, restricted, repo);

    private Task<Seeded> MergeAsync(CancellationToken ct) =>
        SeedAsync(ct, "merge-gate", ReviewGateKind.MergeGate, "clean");

    private async Task<string> PauseAsync(HttpClient client, Seeded seed, string key, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync($"/api/review-runs/{seed.RunId}/pause", new { reason = "pairing" }, ct);
        response.EnsureSuccessStatusCode();
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var pause = ReviewPause.Of(await store.ActiveOverridesAsync(key, seed.Number, ct)).ShouldNotBeNull();
        pause.Actor.ShouldBe("ops");
        pause.Reason.ShouldBe("pairing");
        return ReviewPause.Describe(pause);
    }

    private async Task<(ReviewRun Run, ReviewGate Gate)> BehindAsync(Seeded seed, CancellationToken ct, string? countedHead = null,
        string? refusal = null)
    {
        var head = countedHead ?? PushedHead;
        seed.Pr.Push(head, [], "");
        var fresh = await factory.Host.GetPullRequestAsync(new CodeHostTarget("github", ReviewHost.GitHub, seed.Repo, seed.Number), ct);
        var key = (seed.Repo, ReviewedHead, head);
        if (countedHead is not null)
            factory.Host.PrComparisons[key] = new(ReviewedHead, head, ReviewedHead, 3, 0, []);
        try
        {
            await RefreshUpdateOnlyAsync(seed.RunId, fresh, ct, refusal);
        }
        finally
        {
            if (countedHead is not null)
                factory.Host.PrComparisons.TryRemove(key, out _);
        }
        var run = await RunAsync(seed.RunId, ct);
        var gate = await GateAsync(seed.RunId, ct);
        gate.Id.ShouldBe(seed.GateId);
        gate.Status.ShouldBe(ReviewQueueItemStatus.Unassigned);
        run.Status.ShouldBe(ReviewRunStatus.AtGate);
        run.Nodes.Single(n => n.ItemKey is null && n.NodeId == gate.NodeId && n.Iteration == gate.Iteration)
            .Status.ShouldBe(ReviewNodeStatus.Waiting);
        run.Subject.HeadSha.ShouldBe(ReviewedHead);
        run.BehindHeadSha.ShouldBe(head);
        run.BehindSince.ShouldNotBeNull();
        run.Iterations.Single().Round.ShouldBe(3);
        run.Round.ShouldBe(3);
        return (run, gate);
    }

    private async Task HoldAsync(Seeded seed, string head, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var due = (await AsOps(scope.ServiceProvider).HoldRoundAsync(seed.RunId, head, SeedTime, "author", 60, 120, ct)).ShouldNotBeNull().DueAt;
        due.ShouldBe(SeedTime.AddMinutes(1));
        var run = await RunAsync(seed.RunId, ct);
        run.PendingRoundHead.ShouldBe(head);
        run.PendingRoundDueAt.ShouldBe(due);
        run.PendingRoundPushes.ShouldBe(1);
    }

    private static void AssertSameWork(ReviewRun before, ReviewRun after)
    {
        after.Iterations.Select(i => i.Id).Order().ShouldBe(before.Iterations.Select(i => i.Id).Order());
        after.Nodes.Select(n => n.Id).Order().ShouldBe(before.Nodes.Select(n => n.Id).Order());
    }

    private async Task AssertUnchangedAsync(Seeded seed, (ReviewRun Run, ReviewGate Gate) before, CancellationToken ct)
    {
        var gate = await GateAsync(seed.RunId, ct);
        gate.Status.ShouldBe(ReviewQueueItemStatus.Unassigned);
        gate.Id.ShouldBe(seed.GateId);
        gate.Reasons.ShouldBe(before.Gate.Reasons);
        gate.Decision.ShouldBeNull();
        gate.DecidedAt.ShouldBeNull();
        gate.DecidedBy.ShouldBeNull();
        gate.SteerPrompt.ShouldBeNull();
        var run = await RunAsync(seed.RunId, ct);
        run.Status.ShouldBe(ReviewRunStatus.AtGate);
        run.Nodes.Single(n => n.NodeId == before.Gate.NodeId && n.Iteration == before.Gate.Iteration).Status.ShouldBe(ReviewNodeStatus.Waiting);
        run.Subject.HeadSha.ShouldBe(ReviewedHead);
        (run.Round, run.BotOnlyRounds).ShouldBe((3, 3));
        static object State(ReviewRun r) => new
        {
            r.BehindHeadSha, r.BehindSince, r.BehindCommits, r.BehindNoticeCommentId, r.PendingRoundHead, r.PendingRoundDueAt,
            r.PendingRoundDebounceSeconds, r.PendingRoundMaxDueAt, r.PendingRoundPushes, r.PendingRoundFirstPushAt,
            r.PendingRoundLastPushAt, r.PendingRoundLastPushBy, r.SteerPrompt,
        };
        State(run).ShouldBe(State(before.Run));
        AssertSameWork(before.Run, run);
        DecisionPosts(seed).ShouldBeEmpty();
    }

    private static string[] DecisionPosts(Seeded seed) => seed.Pr.Read(pr => pr.ConversationReplies.Where(b => b.Contains(" decided: ")).ToArray());

    private async Task<ReviewRun> AssertQueuedAsync(Seeded seed, string? steer, CancellationToken ct)
    {
        var gate = await GateAsync(seed.RunId, ct);
        gate.Id.ShouldBe(seed.GateId);
        gate.Decision.ShouldBe(ReviewGateDecision.AnotherRound);
        gate.Status.ShouldBe(ReviewQueueItemStatus.Done);
        gate.DecidedBy.ShouldBe("ops");
        gate.DecidedAt.ShouldNotBeNull();
        gate.SteerPrompt.ShouldBe(steer);
        gate.Reasons.ShouldNotContain(r => r.StartsWith("superseded:", StringComparison.Ordinal));
        var run = await RunAsync(seed.RunId, ct);
        var waiting = run.Nodes.Single(n => n.NodeId == gate.NodeId && n.Iteration == gate.Iteration);
        waiting.Status.ShouldBe(ReviewNodeStatus.Succeeded);
        waiting.Outcome.ShouldBe("another-round");
        run.Round.ShouldBe(4);
        run.BotOnlyRounds.ShouldBe(0);
        run.Status.ShouldBe(ReviewRunStatus.Queued);
        run.Stage.ShouldBe(ReviewStage.Intake);
        run.WaitingOn.ShouldBe(ReviewWaitingOn.Bot);
        run.SteerPrompt.ShouldBe(steer);
        run.PendingRoundHead.ShouldBeNull();
        run.PendingRoundDueAt.ShouldBeNull();
        run.PendingRoundMaxDueAt.ShouldBeNull();
        run.PendingRoundFirstPushAt.ShouldBeNull();
        run.PendingRoundLastPushAt.ShouldBeNull();
        run.PendingRoundLastPushBy.ShouldBeNull();
        run.PendingRoundDebounceSeconds.ShouldBeNull();
        run.PendingRoundPushes.ShouldBe(0);
        run.BehindHeadSha.ShouldBeNull();
        run.BehindSince.ShouldBeNull();
        run.BehindCommits.ShouldBeNull();
        run.Iterations.Count.ShouldBe(2);
        var next = run.Iterations.Single(i => i.Iteration == 2);
        next.Round.ShouldBe(4);
        next.Trigger.ShouldBe("another-round");
        next.HeadSha.ShouldBeNull();
        var intake = run.Nodes.Single(n => n.Iteration == 2);
        intake.NodeId.ShouldBe(ReviewIntake.NodeId);
        intake.ItemKey.ShouldBeNull();
        intake.Status.ShouldBe(ReviewNodeStatus.Pending);
        var post = DecisionPosts(seed).Single();
        post.ShouldContain("ops");
        post.ShouldContain("another round (round 4)");
        return run;
    }

    private async Task IntakeAsync(Seeded seed, ReviewRun queued, CancellationToken ct, bool restart = false, string? notice = null)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(SeedTime.AddDays(1)));
        var lease = TimeSpan.FromSeconds(Math.Max(30, factory.Services.GetRequiredService<IOptions<ReviewExecutorSettings>>().Value.LeaseSeconds));
        async Task ClaimAsync(bool busy)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IReviewWorkflowExecutorStore>();
            var now = clock.GetUtcNow().UtcDateTime;
            if (!busy)
                (await store.ClaimableRunIdsAsync(now - lease, ct)).ShouldContain(seed.RunId);
            (await store.ClaimAsync(seed.RunId, Guid.NewGuid(), now, now - lease, ct)).ShouldBe(busy ? 0 : 1);
        }
        await ClaimAsync(busy: false);
        if (restart)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await ClaimAsync(busy: true);
            clock.Advance(lease);
            await ClaimAsync(busy: false);
        }

        seed.Pr.Push(SecondHead, [], "");
        var nextId = queued.Iterations.Single(i => i.Iteration == 2).Id;
        var intakeId = queued.Nodes.Single(n => n.Iteration == 2).Id;
        await using (var scope = ReviewSystemViewer.CreateScope(factory.Services.GetRequiredService<IServiceScopeFactory>(), "antiphon"))
        {
            var services = scope.ServiceProvider;
            var run = await services.GetRequiredService<IReviewWorkflowExecutorStore>().TrackedWalkRunAsync(seed.RunId, ct);
            run.Status.ShouldBe(ReviewRunStatus.Running);
            var iteration = run.Iterations.MaxBy(i => i.Iteration).ShouldNotBeNull();
            iteration.Id.ShouldBe(nextId);
            var workflow = await services.GetRequiredService<ReviewWorkflowService>()
                .LoadPinnedAsync(services.GetRequiredService<IReviewStore>(), run.WorkflowRevisionId, ct);
            var walk = new ReviewWalk(services, services.GetRequiredService<IReviewWalkStore>(), services.GetRequiredService<IUnitOfWork>(),
                run, iteration, workflow, clock);
            var frontier = walk.Frontier().ShouldNotBeNull();
            frontier.Id.ShouldBe(intakeId);
            frontier.Status.ShouldBe(ReviewNodeStatus.Pending);
            var result = await ReviewIntakeSteps.IntakeAsync(walk, workflow.Node(ReviewIntake.NodeId).ShouldNotBeNull(), frontier, ct);
            result.Kind.ShouldBe(NodeResultKind.Succeeded);
            (await walk.SaveIfOpenAsync(ct)).ShouldBeTrue();
        }
        var saved = await RunAsync(seed.RunId, ct);
        AssertSameWork(queued, saved);
        saved.Nodes.Single(n => n.Id == intakeId).Status.ShouldBe(ReviewNodeStatus.Succeeded);
        saved.Iterations.Single(i => i.Id == nextId).HeadSha.ShouldBe(SecondHead);
        saved.Iterations.Single(i => i.Iteration == 1).HeadSha.ShouldBe(ReviewedHead);
        saved.Subject.HeadSha.ShouldBe(SecondHead);
        saved.Round.ShouldBe(4);
        saved.BehindNoticeCommentId.ShouldBeNull();
        if (notice is not null)
        {
            var edit = seed.Pr.Read(pr => pr.ConversationEdits.Single(e => e.CommentId == notice));
            edit.Body.ShouldContain("Round 4 is reviewing");
            edit.Body.ShouldContain(SecondHead[..7]);
        }
    }

    private static string Status(Seeded seed, string head)
    {
        var status = seed.Pr.Status(ReviewWalk.ApprovalStatusContext, head).ShouldNotBeNull();
        status.State.ShouldBe(CodeHostStatusState.Pending);
        return status.Description;
    }

    private static string BehindComment(Seeded seed) =>
        seed.Pr.Read(pr => pr.ConversationReplies.Single(b => b.Contains("Antiphon review is behind")));

    private static void AssertGuidance(string text)
    {
        text.ShouldContain("Another round");
        text.ShouldContain("gate");
        text.ShouldNotContain("/antiphon recheck");
    }

    private async Task AssertCommandDeliveryAsync(Seeded seed, CancellationToken ct)
    {
        var host = factory.Host;
        var clock = new FakeTimeProvider(new DateTimeOffset(SeedTime.AddDays(1)));
        var repo = new ReviewPollingRepo { Repo = CommandRepo };
        ReviewPoller Start() => new(factory.Services.GetRequiredService<IServiceScopeFactory>(), new ReviewPollingState(),
            Options.Create(new ReviewPollingSettings()), clock, NullLogger<ReviewPoller>.Instance);
        async Task<ReviewPollingCommandClaim> ClaimAsync(string id)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var claim = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<ReviewPollingCommandClaim>().AsNoTracking()
                .SingleAsync(c => c.RepositoryKey == CommandIdentity.Key && c.PrNumber == seed.Number && c.CommentId == id, ct);
            var reply = claim.Reply.ShouldNotBeNull();
            reply.ShouldContain(ReviewCommand.AnswerTag(id));
            reply.ShouldContain("Not queued");
            AssertGuidance(reply);
            return claim;
        }
        string[] Received(string id) => seed.Pr.Read(pr => pr.ConversationReplies.Where(b => b.Contains(ReviewCommand.AnswerTag(id))).ToArray());

        const string review = "257001", recheck = "257002";
        using var poller = Start();
        const int otherPr = 25709;
        const string postingLogin = "review-app[bot]";
        host.PostingLogin = target => target.Repo == CommandRepo ? postingLogin : null;
        host.ContainsPullRequest = (target, number) => target.Repo == CommandRepo && (number == seed.Number || number == otherPr);
        try
        {
            host.Comment(seed.Number, review, "ops", "MEMBER", "/antiphon review", clock.GetUtcNow().UtcDateTime);
            (await poller.PollRepositoryAsync(repo, "test", ct)).Error.ShouldBeNull();
            var delivered = await ClaimAsync(review);
            Received(review).Single().ShouldBe(delivered.Reply);
            delivered.AcknowledgedAt.ShouldNotBeNull();

            clock.Advance(TimeSpan.FromSeconds(1));
            host.Comment(seed.Number, recheck, "ops", "MEMBER", "/antiphon recheck", clock.GetUtcNow().UtcDateTime);
            using var barrier = CancellationTokenSource.CreateLinkedTokenSource(ct);
            barrier.CancelAfter(TimeSpan.FromSeconds(30));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.BeforeConversationReply = async (target, token) =>
            {
                if (target.PrNumber != seed.Number || !entered.TrySetResult())
                    return;
                await release.Task.WaitAsync(token);
                throw new CodeHostException(CodeHostFailureKind.Rejected, "synthetic loss before posting the answer");
            };
            var pass = poller.PollRepositoryAsync(repo, "test", barrier.Token);
            ReviewPollingCommandClaim committed;
            try
            {
                (await Task.WhenAny(entered.Task, pass).WaitAsync(barrier.Token)).ShouldBe(entered.Task);
                committed = await ClaimAsync(recheck);
                committed.AcknowledgedAt.ShouldBeNull();
                Received(recheck).ShouldBeEmpty();
            }
            finally
            {
                release.TrySetResult();
                await pass;
            }
            host.BeforeConversationReply = null;
            (await pass).Error.ShouldBeNull();
            (await ClaimAsync(recheck)).AcknowledgedAt.ShouldBeNull();
            Received(recheck).ShouldBeEmpty();
            // None of these is a receipt. Each matches two of the PR, posting login and full stored reply.
            var now = clock.GetUtcNow().UtcDateTime;
            host.Comment(otherPr, "copy", postingLogin, "NONE", committed.Reply!, now);
            host.Comment(seed.Number, "impostor", "review-app", "NONE", committed.Reply!, now);
            host.Comment(seed.Number, "quote", postingLogin, "NONE", "Quoted: " + committed.Reply, now);
            // A copied tag cannot suppress the command before a durable claim exists either.
            const string third = "257003";
            host.Comment(seed.Number, "forged", "other", "NONE", ReviewCommand.AnswerTag(third), now);
            host.Comment(seed.Number, third, "ops", "MEMBER", "/antiphon review", now);
            using var restarted = Start();
            (await restarted.PollRepositoryAsync(repo, "test", ct)).Error.ShouldBeNull();
            Received(recheck).Single().ShouldBe(committed.Reply);
            (await ClaimAsync(recheck)).AcknowledgedAt.ShouldNotBeNull();
            Received(review).Single().ShouldBe(delivered.Reply);
            Received(third).Single().ShouldBe((await ClaimAsync(third)).Reply);

            // A post that succeeded before the stamp was lost must not be sent again.
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var claim = await db.Set<ReviewPollingCommandClaim>().SingleAsync(c => c.RepositoryKey == CommandIdentity.Key && c.CommentId == review, ct);
                claim.AcknowledgedAt = null;
                await db.SaveChangesAsync(ct);
            }
            host.Comment(seed.Number, "genuine", postingLogin, "NONE", delivered.Reply + $"\n\n<!-- antiphon-write:{Guid.NewGuid():N} -->", now);
            (await restarted.PollRepositoryAsync(repo, "test", ct)).Error.ShouldBeNull();
            (await ClaimAsync(review)).AcknowledgedAt.ShouldNotBeNull();
            Received(review).Single().ShouldBe(delivered.Reply);
        }
        finally
        {
            host.BeforeConversationReply = null;
            host.ContainsPullRequest = null;
            host.PostingLogin = null;
        }
    }

    private async Task RefreshUpdateOnlyAsync(Guid runId, CodeHostPullRequest fresh, CancellationToken ct, string? refusal = null)
    {
        await using var scope = ReviewSystemViewer.CreateScope(factory.Services.GetRequiredService<IServiceScopeFactory>(), "antiphon");
        var service = scope.ServiceProvider.GetRequiredService<ReviewService>();
        await service.RefreshAsync(runId, null, ct, fresh: fresh, updateOnly: true, refusal: refusal);
    }

    private static async Task<string> AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(status, body);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        var problem = JsonSerializer.Deserialize<JsonElement>(body);
        problem.GetProperty("code").GetString().ShouldBe(code);
        return problem.GetProperty("detail").GetString().ShouldNotBeNull();
    }

    /// <summary>
    /// GitHub #333: a run held behind at the bot-round-limit gate kept "CI unknown" from a read error (a 404 on branch protection, before
    /// the fix). A sync now reads the reviewed head's checks again, and the new head's beside them, so the run's checks, its clean mark and
    /// the team digest no longer show the old error.
    /// </summary>
    [Test]
    public async Task GH333_a_sync_reads_the_checks_of_a_run_held_behind_again_and_the_new_heads_beside_them(CancellationToken ct)
    {
        var newHead = new string('e', 40);
        factory.Host.Checks[newHead] = [new CodeHostCheck("build", CodeHostCheckState.Passed)];
        factory.Host.RequiredChecks = ["build"];
        try
        {
            using var client = factory.CreateClient();
            var seeded = await SeedAsync(ct);
            var stale = ReviewWalk.ToJson(new ReviewRunChecksDto(ReviewedHead, "pending", 0, 0,
                "CI unknown: cannot read the required checks (GET branches/main/protection: HTTP 404)", SeedTime, []));
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewRuns.Where(run => run.Id == seeded.RunId)
                    .ExecuteUpdateAsync(set => set.SetProperty(run => run.ChecksJson, stale), ct);
            }

            seeded.Pr.Push(newHead, [], "");
            using var sync = await client.PostAsync($"/api/review-runs/{seeded.RunId}/refresh", null, ct);
            sync.StatusCode.ShouldBe(HttpStatusCode.Accepted, await sync.Content.ReadAsStringAsync(ct));

            var run = await RunAsync(seeded.RunId, ct);
            run.BehindHeadSha.ShouldBe(newHead);
            var checks = ReviewChecksWait.Snapshot(run.ChecksJson, ReviewedHead).ShouldNotBeNull();
            (checks.State, checks.Unknown).ShouldBe(("none", false), "the reviewed head is read again: the host reports no checks there, not a 404");
            var latest = checks.Latest.ShouldNotBeNull();
            (latest.HeadSha, latest.State, latest.Passed, latest.Total).ShouldBe((newHead, "passed", 1, 1));

            var listed = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs?q={Uri.EscapeDataString("repo:" + Repo + " behind:true")}", ct);
            var row = listed.GetProperty("items").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == seeded.RunId);
            row.GetProperty("checks").GetProperty("latest").GetProperty("headSha").GetString().ShouldBe(newHead);
            row.GetProperty("checks").GetProperty("unknown").GetBoolean().ShouldBeFalse();
        }
        finally
        {
            factory.Host.Checks.TryRemove(newHead, out _);
            factory.Host.RequiredChecks = null;
        }
    }

    private async Task<Seeded> SeedAsync(CancellationToken ct, string nodeId = "human-review",
        ReviewGateKind kind = ReviewGateKind.ReviewGate, string routeOutcome = ReviewRoundsPolicy.RouteBotRoundLimit, string? repositoryKey = null,
        bool restricted = false, string repo = Repo)
    {
        var number = Interlocked.Increment(ref _nextPr);
        var pr = factory.Host.Open(number, "Hold gate", "author", BaseSha, ReviewedHead, [], "");
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var definition = ReviewWorkflowYaml.LoadDefault();
        if (restricted)
        {
            var approval = definition.Node("human-approve")!;
            var parameters = new Dictionary<string, object?>(approval.Params) { ["decisions"] = new[] { "approve", "close" } };
            definition = definition with
            {
                Nodes = definition.Nodes.Select(n => n == approval ? n with { Params = parameters } : n).ToArray(),
                Edges = definition.Edges.Where(e => e.From != approval.Id || e.Label != "another-round").ToArray(),
            };
        }
        var hash = definition.Hash();
        await RevisionGate.WaitAsync(ct);
        ReviewWorkflowRevision revision;
        try
        {
            revision = await db.ReviewWorkflowRevisions.SingleOrDefaultAsync(row => row.Hash == hash, ct);
            if (revision is null)
            {
                revision = new ReviewWorkflowRevision
                {
                    Id = Guid.NewGuid(), Name = definition.Name, Hash = hash, CreatedAt = SeedTime,
                    GraphJson = JsonSerializer.SerializeToNode(ReviewWorkflowService.ToDto(definition, null), ReviewWorkflowService.GraphJsonOptions)!.ToJsonString(),
                };
                db.ReviewWorkflowRevisions.Add(revision);
                await db.SaveChangesAsync(ct);
            }
        }
        finally
        {
            RevisionGate.Release();
        }

        var runId = Guid.NewGuid();
        var gateId = Guid.NewGuid();
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = repo, PrNumber = number, Title = "Hold gate", ProviderRepositoryKey = repositoryKey,
            AuthorLogin = "author", BaseRef = "main", HeadRef = $"fix/pr-{number}", BaseSha = BaseSha, HeadSha = ReviewedHead,
            CreatedAt = SeedTime,
        };
        var run = new ReviewRun
        {
            Id = runId, Subject = subject, SubjectId = subject.Id, Status = ReviewRunStatus.AtGate, Stage = ReviewStage.HumanGate,
            WaitingOn = ReviewWaitingOn.Humans, Round = 3, BotOnlyRounds = 3, BehindHeadSha = null,
            GitHubRepositoryKey = repositoryKey, GitHubPrNumber = repositoryKey is null ? null : number,
            WorkflowRevisionId = revision.Id, WorkflowHash = hash, WorkflowName = definition.Name,
            StartedAt = SeedTime, UpdatedAt = SeedTime,
            Iterations =
            [
                new ReviewIteration
                {
                    Id = Guid.NewGuid(), RunId = runId, Iteration = 1, Round = 3, Trigger = "push",
                    HeadSha = ReviewedHead, BaseSha = BaseSha, StartedAt = SeedTime,
                },
            ],
            Nodes =
            [
                new ReviewNodeExecution
                {
                    Id = Guid.NewGuid(), RunId = runId, NodeId = ReviewIntake.NodeId, Kind = ReviewNodeKind.Code, Iteration = 1,
                    Sequence = 1, Status = ReviewNodeStatus.Succeeded, StartedAt = SeedTime, CompletedAt = SeedTime,
                },
                new ReviewNodeExecution
                {
                    Id = Guid.NewGuid(), RunId = runId, NodeId = "route", Kind = ReviewNodeKind.Code, Iteration = 1, Sequence = 2,
                    Status = ReviewNodeStatus.Succeeded, Outcome = routeOutcome, StartedAt = SeedTime, CompletedAt = SeedTime,
                },
                new ReviewNodeExecution
                {
                    Id = Guid.NewGuid(), RunId = runId, NodeId = nodeId, Kind = ReviewNodeKind.Gate, Iteration = 1, Sequence = 3,
                    Status = ReviewNodeStatus.Waiting, StartedAt = SeedTime,
                },
            ],
        };
        db.ReviewRuns.Add(run);
        db.ReviewGates.Add(new ReviewGate
        {
            Id = gateId, RunId = runId, Kind = kind, NodeId = nodeId, Iteration = 1,
            Status = ReviewQueueItemStatus.Unassigned, OpenedAt = SeedTime,
        });
        await db.SaveChangesAsync(ct);
        return new Seeded(runId, gateId, number, pr, repo);
    }

    private async Task<ReviewGate> GateAsync(Guid runId, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.ReviewGates.AsNoTracking().SingleAsync(gate => gate.RunId == runId, ct);
    }

    private async Task<ReviewRun> RunAsync(Guid runId, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.ReviewRuns.AsNoTracking()
            .Include(run => run.Subject)
            .Include(run => run.Iterations)
            .Include(run => run.Nodes)
            .SingleAsync(run => run.Id == runId, ct);
    }

    private sealed record Seeded(Guid RunId, Guid GateId, int Number, ScriptedPr Pr, string Repo)
    {
        public string Rounds => $"/api/review-runs/{RunId}/rounds";

        public HttpRequestMessage Click(string? steer = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, Rounds)
            {
                Content = steer is null ? JsonContent.Create(new { }) : JsonContent.Create(new { steerPrompt = steer }),
            };
            request.Headers.Add("X-Review-Gate-Id", GateId.ToString());
            return request;
        }
    }

    private sealed class RepoAccess(IHttpContextAccessor http, ConcurrentDictionary<string, int> listCalls) : IReviewRepoAccess
    {
        public Task<ReviewRepositoryPermission?> GetPermissionAsync(string repo, GitHubSignInUser user, CancellationToken ct) =>
            Task.FromResult<ReviewRepositoryPermission?>(null);

        public Task<string?> GetLoginPermissionAsync(string repo, string login, CancellationToken ct)
        {
            // The shared factory also serves the behind:true search. Count only the gate-rights list request.
            var request = http.HttpContext?.Request;
            if (repo == Repo && request?.Path == "/api/review-runs" && request.Query["repo"] == Repo)
                listCalls.AddOrUpdate(login, 1, (_, count) => count + 1);
            return Task.FromResult<string?>(login switch { "ops" or "author" => "write", "reader" => "read", _ => null });
        }
    }

    private sealed class EnqueueFailure : Exception;

    internal sealed class EnqueueCut : SaveChangesInterceptor
    {
        internal Guid? RunId { get; set; }
        internal int Failures { get; private set; }
        private DbContext? _saving;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (RunId is { } id && eventData.Context!.ChangeTracker.Entries<ReviewIteration>().Any(e =>
                    e.State == EntityState.Added && e.Entity.RunId == id && e.Entity.Trigger == "another-round"))
                _saving = eventData.Context;
            return base.SavingChangesAsync(eventData, result, ct);
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken ct = default)
        {
            if (_saving is not null && _saving == eventData.Context)
            {
                _saving = null;
                Failures++;
                throw new EnqueueFailure();
            }
            return base.SavedChangesAsync(eventData, result, ct);
        }
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        internal EnqueueCut Cut { get; } = new();
        internal ConcurrentDictionary<string, int> ListCalls { get; } = new();
        internal ScriptedCodeHost Host { get; } = new()
        {
            RefuseReusedNumbers = true,
            RepositoryIdentity = target => target.Repo == CommandRepo ? CommandIdentity : target.Repository,
        };

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(Cut));
            services.RemoveAll<IReviewRepoAccess>();
            services.AddSingleton<IReviewRepoAccess>(sp => new RepoAccess(sp.GetRequiredService<IHttpContextAccessor>(), ListCalls));
            services.PostConfigure<ReviewPolicySettings>(options => options.AuthorMayDecideRepos.Clear());
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
            services.PostConfigure<ReviewExecutorSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewPollingSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewSettings>(options =>
            {
                options.AllowViewerHeader = true;
                options.DefaultViewerLogin = "ops";
                options.HeaderViewerRequiredRepoPermission = "write";
            });
        }
    }
}
