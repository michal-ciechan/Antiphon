using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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

        using (var asAuthor = new HttpRequestMessage(HttpMethod.Post, $"/api/review-runs/{seeded.RunId}/rounds") { Content = JsonContent.Create(new { }) })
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

        using var response = await client.PostAsJsonAsync($"/api/review-runs/{seeded.RunId}/rounds", new { steerPrompt = "Check the new commits" }, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        var gate = await GateAsync(seeded.RunId, ct);
        (gate.Status, gate.Decision, gate.DecidedBy, gate.SteerPrompt)
            .ShouldBe((ReviewQueueItemStatus.Done, (ReviewGateDecision?)ReviewGateDecision.AnotherRound, "ops", "Check the new commits"));
        var run = await RunAsync(seeded.RunId, ct);
        run.BotOnlyRounds.ShouldBe(0);
        run.BehindHeadSha.ShouldBeNull();
        run.Iterations.ShouldContain(iteration => iteration.Trigger == "another-round");
        run.Status.ShouldBe(ReviewRunStatus.Queued);

        // Not behind, parked at the gate: a person's request is the gate's Another round too.
        var parked = await SeedAsync(ct);
        using var again = await client.PostAsJsonAsync($"/api/review-runs/{parked.RunId}/rounds", new { }, ct);
        again.StatusCode.ShouldBe(HttpStatusCode.OK, await again.Content.ReadAsStringAsync(ct));
        (await GateAsync(parked.RunId, ct)).Decision.ShouldBe(ReviewGateDecision.AnotherRound);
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

        (await service.HoldRoundAsync(approval.RunId, PushedHead, now, "author", 14400, null, ct)).ShouldBe(now.AddHours(4));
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
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, new ReviewViewer("ops", null, []));
            (await service.HoldRoundAsync(approval.RunId, ReviewedHead, now, "author", 14400, null, ct)).ShouldBeNull();
            (await RunAsync(approval.RunId, ct)).PendingRoundHead.ShouldBeNull();
            (await service.HoldRoundAsync(approval.RunId, PushedHead, now, "author", 14400, null, ct)).ShouldBe(now.AddHours(4));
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
            (await service.RoundStillPendingAsync(approval.RunId, PushedHead, ct)).ShouldBeFalse("its timer starts no second round");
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

    private async Task RefreshUpdateOnlyAsync(Guid runId, CodeHostPullRequest fresh, CancellationToken ct)
    {
        await using var scope = ReviewSystemViewer.CreateScope(factory.Services.GetRequiredService<IServiceScopeFactory>(), "antiphon");
        var service = scope.ServiceProvider.GetRequiredService<ReviewService>();
        await service.RefreshAsync(runId, null, ct, fresh: fresh, updateOnly: true);
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(status, body);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        var problem = JsonSerializer.Deserialize<JsonElement>(body);
        problem.GetProperty("code").GetString().ShouldBe(code);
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
        ReviewGateKind kind = ReviewGateKind.ReviewGate, string routeOutcome = ReviewRoundsPolicy.RouteBotRoundLimit, string? repositoryKey = null)
    {
        var number = Interlocked.Increment(ref _nextPr);
        var pr = factory.Host.Open(number, "Hold gate", "author", BaseSha, ReviewedHead, [], "");
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var definition = ReviewWorkflowYaml.LoadDefault();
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
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = Repo, PrNumber = number, Title = "Hold gate", ProviderRepositoryKey = repositoryKey,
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
        return new Seeded(runId, gateId, number, pr);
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

    private sealed record Seeded(Guid RunId, Guid GateId, int Number, ScriptedPr Pr);

    public sealed class Factory : AntiphonWebAppFactory
    {
        internal ScriptedCodeHost Host { get; } = new() { RefuseReusedNumbers = true, RepositoryIdentity = target => target.Repository };

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
            services.PostConfigure<ReviewExecutorSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewPollingSettings>(options => options.Enabled = false);
            services.PostConfigure<ReviewSettings>(options =>
            {
                options.AllowViewerHeader = true;
                options.DefaultViewerLogin = "ops";
            });
        }
    }
}
