using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.Tests.Review;

public sealed partial class ReviewApprovalPublicationTests
{
    private ReviewPolicySettings Policy => factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;

    private Task ExecuteAsync(Seed seed, CancellationToken ct) => ExecuteAsync(seed, ReviewRunStatus.Queued, ct);

    private async Task ExecuteAsync(Seed seed, ReviewRunStatus expected, CancellationToken ct)
    {
        // OnlyRuns narrows the first 20 candidates. Move an already claimable run ahead of older fixture histories.
        await using var scope = Scope();
        var settings = new ReviewExecutorSettings();
        var staleBefore = Now.AddSeconds(-settings.LeaseSeconds);
        (await Db(scope).ReviewRuns.Where(r => r.Id == seed.Id && r.Status == expected
                && (r.Status == ReviewRunStatus.Queued || r.Status == ReviewRunStatus.Running && r.UpdatedAt < staleBefore))
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.UpdatedAt, DateTime.UnixEpoch), ct)).ShouldBe(1, "already claimable");

        using var executor = new ReviewWorkflowExecutor(new OnlyRunsExecutorScopes(Scopes, seed.Id),
            factory.Services.GetRequiredService<ReviewExecutorSignal>(), Options.Create(settings), Clock,
            NullLogger<ReviewWorkflowExecutor>.Instance);
        (await executor.RunPendingAsync(ct)).ShouldBe(1);
    }

    private async Task<Seed> DecisionAsync(CancellationToken ct)
    {
        var seed = await SeedAsync(ct, ReviewRunStatus.Running);
        await using var scope = Scope();
        var db = Db(scope);
        var run = await db.ReviewRuns.Include(r => r.Gates).Include(r => r.Nodes).AsSplitQuery().SingleAsync(r => r.Id == seed.Id, ct);
        run.Status = ReviewRunStatus.Queued;
        run.Nodes.Single(n => n.NodeId == "human-approve").OutputJson = ReviewWalk.ToJson(new GateOutput(run.Gates.Single().Id, ["approval"]));
        await db.SaveChangesAsync(ct);
        return seed;
    }

    private async Task RequiredAsync(CancellationToken ct)
    {
        var prior = Policy.GateApprovePostsReview;
        Policy.GateApprovePostsReview = ReviewGateApprovalReview.Review;
        Policy.StatusesRequired = true;
        try
        {
            var seed = await DecisionAsync(ct);
            await using (var scope = Scope())
            {
                await using var transaction = await Db(scope).Database.BeginTransactionAsync(ct);
                await scope.ServiceProvider.GetRequiredService<IAdvisoryLocks>().AcquireAsync(
                    ReviewApprovalPublisher.SenderKey(Identity.Key, seed.Head), ct);
                await ExecuteAsync(seed, ct);
                var waiting = await ReadRunAsync(seed, ct);
                waiting.Nodes.MaxBy(n => n.Sequence)!.NodeId.ShouldBe("human-approve", "unfinished");
                waiting.Status.ShouldBe(ReviewRunStatus.Queued, "unfinished");
                seed.Pr.Approvals.ShouldBeEmpty();
                (await HistoryAsync(seed, ct)).ShouldHaveSingleItem().Attempts.ShouldBe(0);
            }
            await RecoverAsync(ct);
            seed.Current()!.Description.ShouldBe("Approved by kim");
            await ExecuteAsync(seed, ct);
            (await HistoryAsync(seed, ct)).Count.ShouldBe(1, "same-sequence");
            (await ReadRunAsync(seed, ct)).Nodes.MaxBy(n => n.Sequence)!.NodeId.ShouldBe("merge-gate");
            seed.Pr.Approvals.ShouldBe(new[] { seed.Head });
            seed.Pr.Statuses.Count(s => s.Status.Context == Context).ShouldBe(1);

            var refused = await DecisionAsync(ct);
            Host.RefuseStatuses = true;
            ReviewApprovalDelivery? atRefusal = null;
            factory.Cut.AfterResult = async () => atRefusal = (await HistoryAsync(refused, ct)).Single().Delivery;
            try { await ExecuteAsync(refused, ct); }
            finally { factory.Cut.AfterResult = null; }
            atRefusal.ShouldBe(ReviewApprovalDelivery.Superseded, "required-revoke");
            var failed = await ReadRunAsync(refused, ct);
            failed.Status.ShouldBe(ReviewRunStatus.Failed);
            failed.Nodes.Single(n => n.NodeId == "human-approve").Status.ShouldBe(ReviewNodeStatus.Failed);
            (await HistoryAsync(refused, ct)).Single().Delivery.ShouldBe(ReviewApprovalDelivery.Superseded, "required-revoke");
            Host.RefuseStatuses = false;
            await RecoverAsync(ct);
            refused.Current().ShouldBeNull();
            refused.Pr.Approvals.ShouldBeEmpty();

            Policy.StatusesRequired = false;
            var courtesy = await DecisionAsync(ct);
            Host.RefuseStatuses = true;
            await ExecuteAsync(courtesy, ct);
            var continuing = await ReadRunAsync(courtesy, ct);
            continuing.Status.ShouldBe(ReviewRunStatus.AtGate);
            continuing.Nodes.Single(n => n.NodeId == "human-approve").Warnings.ShouldNotBeNull("courtesy").Count(w => w.Contains(Context)).ShouldBe(1, "courtesy");
            Host.RefuseStatuses = false;
            await RecoverAsync(ct);
            courtesy.Current()!.State.ShouldBe(CodeHostStatusState.Success);
            courtesy.Pr.Approvals.Count.ShouldBe(1);
        }
        finally
        {
            Policy.GateApprovePostsReview = prior;
            Policy.StatusesRequired = false;
            Host.RefuseStatuses = false;
        }
    }

    private async Task TargetsAsync(Seed seed, string behind, CancellationToken ct)
    {
        var history = await HistoryAsync(seed, ct);
        history.Select(i => i.Sha).ShouldBe(new[] { behind, behind }, "pushed-head");
        history.Select(i => i.Description).ShouldBe(new[] { ReviewService.BehindDescription, ReviewPause.StatusDescription("lee") }, "pause-owner");
        var poller = factory.Services.GetRequiredService<ReviewPoller>();
        Task PauseAsync(Seed current, bool pause) => ServiceAsync(async service =>
            await poller.ChangePauseAsync(await service.GetRunAsync(current.Id, ct), pause, "editing", "lee", ct));
        async Task<ReviewTriggerOverride> PauseRowAsync()
        {
            await using var read = Scope();
            var overrides = read.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
            return ReviewPause.Of(await overrides.ActiveOverridesAsync(Identity.Key, seed.Number, ct)).ShouldNotBeNull();
        }
        var prior = await PauseRowAsync();
        factory.Cut.Arm("review_trigger_override", rollback: true);
        await Should.ThrowAsync<Interrupted>(() => PauseAsync(seed, false));
        factory.Cut.Hits.ShouldBe(1);
        var restored = await PauseRowAsync();
        (restored.Id, restored.Actor, restored.Reason, restored.RemovedAt).ShouldBe((prior.Id, "lee", "editing", (DateTimeOffset?)null));
        (await HistoryAsync(seed, ct)).Count.ShouldBe(2);
        seed.Current(behind)!.Description.ShouldBe(ReviewPause.StatusDescription("lee"));
        await PauseAsync(seed, false);
        seed.Current(behind)!.Description.ShouldBe(ReviewService.BehindDescription);
        var debounce = new string('3', 40);
        seed.Pr.Push(debounce, [], "");
        await ServiceAsync(service => service.RefreshAsync(seed.Id, null, ct, updateOnly: true, roundStartsIn: TimeSpan.FromSeconds(45)));
        (await HistoryAsync(seed, ct)).Single(i => i.Sha == debounce).Description
            .ShouldBe("New commits; the next review round starts in under a minute", "pushed-head");
        seed.Current(debounce)!.Description.ShouldContain("under a minute");

        var held = await SeedAsync(ct, ReviewRunStatus.AtGate);
        var pushed = new string('4', 40);
        await PushAsync(held, pushed, ct);
        await PauseAsync(held, true);
        held.Current(pushed)!.Description.ShouldBe("Human review is still required; a push does not close this gate", "pause-owner");
        (await HistoryAsync(held, ct)).Count.ShouldBe(1);
        var caughtUp = await SeedAsync(ct);
        await PauseAsync(caughtUp, true);
        (await HistoryAsync(caughtUp, ct)).ShouldBeEmpty();
    }

    private async Task BranchAsync(CancellationToken ct)
    {
        var drift = await SeedAsync(ct);
        drift.Pr.Files = [new CodeHostChangedFile("src/changed.cs", CodeHostFileStatus.Modified, 1, 1)];
        drift.Pr.MoveBase(new string('5', 40), "src/changed.cs");
        await using (var scope = Scope())
        {
            var walk = await WalkAsync(scope, drift, ct);
            var step = walk.NewExecution("base-drift", ReviewNodeKind.Decision);
            var result = await ReviewBranchSteps.BaseDriftAsync(walk, walk.Workflow.Node(step.NodeId)!, step, ct);
            result.Outcome.ShouldBe("affected", result.Summary);
            (await walk.SaveIfOpenAsync(ct)).ShouldBeTrue();
        }
        var withdrawal = (await HistoryAsync(drift, ct)).ShouldHaveSingleItem("branch-target");
        (withdrawal.Sha, withdrawal.State).ShouldBe((drift.Head, "Pending"), "branch-target");
        drift.Current()!.State.ShouldBe(CodeHostStatusState.Pending);

        foreach (var approved in new[] { true, false })
        {
            var seed = await SeedAsync(ct);
            await using var scope = Scope();
            var walk = await WalkAsync(scope, seed, ct);
            if (!approved)
                walk.NewExecution("await-fixes", ReviewNodeKind.Wait).Status = ReviewNodeStatus.Succeeded;
            var step = walk.NewExecution("update-branch", ReviewNodeKind.Code);
            await ReviewBranchSteps.UpdateBranchAsync(walk, walk.Workflow.Node(step.NodeId)!, step, ct);
            (await walk.SaveIfOpenAsync(ct)).ShouldBeTrue();
            var run = await ReadRunAsync(seed, ct);
            run.Subject.HeadSha.ShouldBe(seed.Pr.UpdatedHead);
            run.Iterations.Single().HeadSha.ShouldBe(seed.Head);
            var history = await HistoryAsync(seed, ct);
            if (approved)
            {
                history.ShouldHaveSingleItem("branch-target").Sha.ShouldBe(seed.Pr.UpdatedHead, "branch-target");
                seed.Current(seed.Pr.UpdatedHead)!.State.ShouldBe(CodeHostStatusState.Success);
            }
            else
                history.ShouldBeEmpty();
        }
    }

    private async Task WatchAsync(CancellationToken ct)
    {
        var seed = await SeedAsync(ct, ReviewRunStatus.Running);
        Policy.WaitForChecks = "watch";
        Policy.WatchOnFailure = "status";
        Host.RequiredChecks = ["build", "lint"];
        Host.ContainsPullRequest = (_, number) => number == seed.Number;
        try
        {
            await using (var setup = Scope())
            {
                var walk = await WalkAsync(setup, seed, ct);
                var step = walk.NewExecution("bot-approve", ReviewNodeKind.Code);
                var approval = await ReviewDecideSteps.BotApproveAsync(walk, walk.Workflow.Node(step.NodeId)!, step, ct);
                approval.Kind.ShouldBe(NodeResultKind.Succeeded, approval.Summary);
                step.Status = ReviewNodeStatus.Succeeded;
                walk.Run.ChecksJson = ReviewChecksWatch.Start(new ReviewChecksWait.State(ReviewChecksWait.Verdict.Pending,
                    [new("build", "pending"), new("lint", "pending")], "waiting"), ReviewChecksWait.For(Policy), seed.Head, Now);
                (await walk.SaveIfOpenAsync(ct)).ShouldBeTrue();
            }
            seed.Current()!.Description.ShouldBe("Approved by Antiphon");
            seed.Pr.Approvals.Count.ShouldBe(1);
            using var queue = new ReviewRefreshQueue(Options.Create(new ReviewTriggerSettings { RefreshConcurrency = 2 }),
                Clock, NullLogger<ReviewRefreshQueue>.Instance);
            var polling = factory.Services.GetRequiredService<IOptions<ReviewPollingSettings>>();
            using var snapshot = new ReviewTriggerSnapshot(Scopes, polling, Options.Create(new ReviewTriggerRuleSettings()), Clock,
                NullLogger<ReviewTriggerSnapshot>.Instance);
            snapshot.Identify(Repository, Identity.Key);
            using var poller = new ReviewPoller(Scopes, new ReviewPollingState(), polling, Clock,
                NullLogger<ReviewPoller>.Instance, policy: snapshot, refreshes: queue);
            var dispatcher = new ReviewTriggerDispatcher(new ReviewTriggerActions(poller, snapshot,
                factory.Services.GetRequiredService<IOptions<ReviewCodeHostSettings>>()),
                factory.Services.GetRequiredService<ReviewTriggerHealth>(), NullLogger<ReviewTriggerDispatcher>.Instance);
            async Task RefreshAsync()
            {
                var evt = new ReviewWebhookEvent("check_run", "completed", JsonSerializer.SerializeToElement(new
                {
                    action = "completed", repository = new { id = Identity.Id, full_name = Repo },
                    check_run = new { id = 2294, name = "build", head_sha = seed.Head, conclusion = "failure",
                        pull_requests = new[] { new { number = seed.Number } } },
                }), Guid.NewGuid().ToString("N"), false);
                snapshot.TrackingChanged();
                var receipt = new ReviewTriggerReceipt();
                using (receipt.Enter())
                    (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), ct, evt)).ShouldBeTrue();
                await receipt.Completion.WaitAsync(ct);
                queue.ToDto().Failed.ShouldBe(0);
            }

            Host.Checks[seed.Head] = [new("build", CodeHostCheckState.Failed), new("lint", CodeHostCheckState.Pending)];
            Host.RefuseStatuses = true;
            await RefreshAsync();
            var observed = ReviewChecksWait.Snapshot((await ReadRunAsync(seed, ct)).ChecksJson, seed.Head).ShouldNotBeNull();
            observed.State.ShouldBe("failed");
            observed.Announced.ShouldBeNull("watch-order");
            Host.RefuseStatuses = false;
            int Comments() => seed.Pr.ConversationReplies.Count(s => s.Contains("after Antiphon approved it"));
            await WhilePostingAsync(seed, CodeHostStatusState.Failure, RefreshAsync, () =>
            {
                Comments().ShouldBe(0, "watch-order");
                return Task.CompletedTask;
            }, ct);
            seed.Current()!.State.ShouldBe(CodeHostStatusState.Failure);
            var comment = seed.Pr.ConversationReplies.Single(s => s.Contains("after Antiphon approved it"));
            comment.ShouldContain("build");
            comment.ShouldContain(seed.Head[..7]);
            ReviewChecksWait.Snapshot((await ReadRunAsync(seed, ct)).ChecksJson, seed.Head)!.Announced.ShouldNotBeNull("watch-order");
            await RefreshAsync();
            Comments().ShouldBe(1);
            Host.Checks[seed.Head] = [new("build", CodeHostCheckState.Passed), new("lint", CodeHostCheckState.Pending)];
            await RefreshAsync();
            seed.Current()!.State.ShouldBe(CodeHostStatusState.Failure, "watch-order");
            Host.Checks[seed.Head] = [new("build", CodeHostCheckState.Passed), new("lint", CodeHostCheckState.Passed)];
            await using var final = Scope();
            var merge = await WalkAsync(final, seed, ct);
            var gate = merge.NewExecution("merge-gate", ReviewNodeKind.Gate);
            await ReviewDecideSteps.GateAsync(merge, merge.Workflow.Node(gate.NodeId)!, gate, ct);
            (await merge.SaveIfOpenAsync(ct)).ShouldBeTrue();
            seed.Current()!.State.ShouldBe(CodeHostStatusState.Success);
            seed.Pr.Statuses.Where(x => x.Status.Context == Context).Select(x => x.Status.State).ShouldBe(
                new[] { CodeHostStatusState.Success, CodeHostStatusState.Failure, CodeHostStatusState.Success });

            // An independent failure at the merge gate is observed and published by the walk itself.
            Host.Checks[seed.Head] = [new("build", CodeHostCheckState.Passed), new("lint", CodeHostCheckState.Failed)];
            await ReviewDecideSteps.GateAsync(merge, merge.Workflow.Node(gate.NodeId)!, gate, ct);
            (await merge.SaveIfOpenAsync(ct)).ShouldBeTrue();
            seed.Current()!.State.ShouldBe(CodeHostStatusState.Failure, "watch-order");
            seed.Pr.ConversationReplies.Last().ShouldContain("lint");
            Comments().ShouldBe(2, "watch-order");

            // A repeat of the announced failure must cancel a queued restoration, even without a new comment.
            var failed = Host.Checks[seed.Head];
            await using (var sender = Scope())
            {
                await using var tx = await Db(sender).Database.BeginTransactionAsync(ct);
                await sender.ServiceProvider.GetRequiredService<IAdvisoryLocks>().AcquireAsync(
                    ReviewApprovalPublisher.SenderKey(Identity.Key, seed.Head), ct);
                Host.Checks[seed.Head] = [new("build", CodeHostCheckState.Passed), new("lint", CodeHostCheckState.Passed)];
                await RefreshAsync();
                var queued = (await HistoryAsync(seed, ct)).Last();
                (queued.State, queued.Delivery).ShouldBe(("Success", ReviewApprovalDelivery.PendingPublish));
                Host.Checks[seed.Head] = failed;
                await RefreshAsync();
            }
            await RecoverAsync(ct);
            var afterRepeat = seed.Current()!.State;
            Comments().ShouldBe(2);

            // Drop the first callback after the host accepted Failure. A fresh watch read must finish it exactly once.
            Host.Checks[seed.Head] = [new("build", CodeHostCheckState.Failed), new("lint", CodeHostCheckState.Passed)];
            Host.BeforeConversationReply = (_, _) => throw new Interrupted();
            try { await Should.ThrowAsync<Interrupted>(() => ServiceAsync(service => service.RefreshAsync(seed.Id, ct))); }
            finally { Host.BeforeConversationReply = null; }
            var confirmed = (await HistoryAsync(seed, ct)).Last();
            (confirmed.State, confirmed.Delivery).ShouldBe(("Failure", ReviewApprovalDelivery.Published));
            Comments().ShouldBe(2);
            // The next poll can already see a rerun. Its pending state has no failed names to reconstruct the notice from.
            Host.Checks[seed.Head] = [new("build", CodeHostCheckState.Pending), new("lint", CodeHostCheckState.Passed)];
            await RefreshAsync();
            await RefreshAsync();
            Comments().ShouldBe(3, "confirmed failure lost on rerun");
            seed.Pr.ConversationReplies.Last().ShouldContain("build");
            (await HistoryAsync(seed, ct)).Last().Sequence.ShouldBe(confirmed.Sequence);
            ReviewChecksWait.Snapshot((await ReadRunAsync(seed, ct)).ChecksJson, seed.Head)!.Announced.ShouldBe(seed.Head + ":build");

            var peer = await SeedAsync(ct, sha: seed.Head);
            await RoundAsync(peer, ct);
            Host.Checks[seed.Head] = [new("build", CodeHostCheckState.Passed), new("lint", CodeHostCheckState.Passed)];
            await RefreshAsync();
            var last = factory.Applied.Last(a => a.Target.Repository == Identity && a.Sha == seed.Head && a.Status.Context == Context);
            last.ShouldSatisfyAllConditions(
                _ => afterRepeat.ShouldBe(CodeHostStatusState.Failure, "repeated failure"),
                applied => applied.Status.ShouldBe(peer.Withdrawal, "watch superseded"),
                applied => applied.Target.PrNumber.ShouldBe(peer.Number));
        }
        finally
        {
            Policy.WaitForChecks = Policy.WatchOnFailure = null;
            Host.RequiredChecks = null;
            Host.RefuseStatuses = false;
            Host.ContainsPullRequest = null;
        }
    }

    private async Task<Seed> DryPromotionAsync(CancellationToken ct)
    {
        var seed = await SeedAsync(ct, ReviewRunStatus.Closed);
        await using (var scope = Scope())
        {
            var walk = await WalkAsync(scope, seed, ct);
            walk.Run.DryRun = true;
            walk.Run.GitHubRepositoryKey = null;
            walk.Run.GitHubPrNumber = null;
            var stop = walk.NewExecution("await-fixes", ReviewNodeKind.Wait);
            stop.Outcome = "would-wait";
            stop.Status = ReviewNodeStatus.Succeeded;
            await walk.SetStatusAsync(Context, CodeHostStatusState.Pending, "first", ct);
            await walk.SetStatusAsync(Context, CodeHostStatusState.Success, "last", ct);
            await walk.SetStatusAsync(Context, CodeHostStatusState.Pending, "other head", ct, new string('6', 40));
            await Db(scope).SaveChangesAsync(ct);
        }
        seed.Pr.Statuses.ShouldBeEmpty("promotion");
        (await HistoryAsync(seed, ct)).ShouldBeEmpty("promotion");
        return seed;
    }

    private async Task PromotionAsync(CancellationToken ct)
    {
        foreach (var required in new[] { false, true })
        {
            var seed = await DryPromotionAsync(ct);
            Policy.StatusesRequired = required;
            Host.RefuseStatuses = required;
            try
            {
                Task Promote() => ServiceAsync(s => s.PromoteDryRunAsync(seed.Id, true, ct));
                if (required)
                    await Should.ThrowAsync<Antiphon.Server.Application.Exceptions.ServiceUnavailableException>(Promote);
                else
                    await Promote();
            }
            finally { Policy.StatusesRequired = false; Host.RefuseStatuses = false; }
            (await ReadRunAsync(seed, ct)).DryRun.ShouldBe(required, "promotion");
            var row = (await HistoryAsync(seed, ct)).ShouldHaveSingleItem("promotion");
            (row.Sha, row.Description).ShouldBe((seed.Head, "last"), "promotion");
            await RecoverAsync(ct);
            if (required)
                seed.Current().ShouldBeNull("promotion");
            else
                seed.Current()!.Description.ShouldBe("last", "promotion");
        }
    }
}
