using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Antiphon.Tests.Review;

public sealed partial class ReviewApprovalPublicationTests
{
    private async Task ReplacementIntakeAsync(CancellationToken ct)
    {
        var outcomes = new List<(bool Legacy, CodeHostStatusState? Status, int Withdrawals)>();
        foreach (var legacy in new[] { false, true })
        {
            var seed = await SeedAsync(ct, ReviewRunStatus.Running);
            await using (var scope = Scope())
            {
                var walk = await WalkAsync(scope, seed, ct);
                if (legacy)
                {
                    walk.Frontier()!.OutputJson = ReviewWalk.ToJson(new ApprovalRecord(seed.Head, Base, "kim", []));
                    walk.Run.Status = ReviewRunStatus.Approved;
                    await Db(scope).SaveChangesAsync(ct);
                    seed.Pr.Statuses.Add((seed.Head, new(Context, CodeHostStatusState.Success, "Approved by kim", seed.Link)));
                }
                else
                    (await ApproveAsync(walk, ct)).ShouldBeTrue();
            }
            await ServiceAsync(s => s.CloseAsync(seed.Id, null, ct));
            seed.Current()!.State.ShouldBe(CodeHostStatusState.Success);
            (await HistoryAsync(seed, ct)).Count.ShouldBe(legacy ? 0 : 1);
            await using var intake = Scope();
            var service = intake.ServiceProvider.GetRequiredService<ReviewService>();
            var replacement = await service.CreateRunAsync(new(ReviewHost.GitHub, Repo, seed.Number, NewRun: true), ct);
            replacement.Id.ShouldNotBe(seed.Id);
            replacement.Status.ShouldBe(ReviewRunStatus.Queued);
            var rows = await HistoryAsync(seed with { Id = replacement.Id }, ct);
            outcomes.Add((legacy, seed.Current()?.State, rows.Count(i => i.Sha == seed.Head && i.Iteration == 1 && i.State == "Pending")));
        }
        outcomes.ShouldAllBe(o => o.Status == CodeHostStatusState.Pending && o.Withdrawals == 1, "live intake");
    }

    private async Task CourtesyRestartAsync(CancellationToken ct)
    {
        var seed = await DecisionAsync(ct);
        await using (var scope = Scope())
        {
            var walk = await WalkAsync(scope, seed, ct);
            await ReviewDecideSteps.ApplyGateApprovalAsync(walk, walk.Frontier()!, ct);
            // Drop the walk before the approval record and outgoing edge commit.
        }
        var original = (await HistoryAsync(seed, ct)).ShouldHaveSingleItem();
        original.Delivery.ShouldBe(ReviewApprovalDelivery.Published);
        original.Required.ShouldBeFalse();
        var unfinished = (await ReadRunAsync(seed, ct)).Nodes.MaxBy(n => n.Sequence)!;
        unfinished.Id.ShouldBe(original.ExecutionId!.Value);
        ReviewWalk.Output<ApprovalRecord>(unfinished)?.ApprovedSha.ShouldBeNull();
        var peer = await SeedAsync(ct, sha: seed.Head);
        await RoundAsync(peer, ct);
        peer.Current().ShouldBe(peer.Withdrawal);
        await ExecuteAsync(seed, ct);
        (await ReadRunAsync(seed, ct)).Status.ShouldBe(ReviewRunStatus.AtGate);
        await RecoverAsync(ct);
        factory.Applied.Where(a => a.Target.Repository == Identity && a.Sha == seed.Head && a.Status.Context == Context)
            .Select(a => a.Status).ShouldBe(new[] { new CodeHostCommitStatus(Context, CodeHostStatusState.Success, "Approved by kim", seed.Link),
                peer.Withdrawal }, "courtesy replay");
        (await HistoryAsync(seed, ct)).ShouldHaveSingleItem().Sequence.ShouldBe(original.Sequence);
    }

    private async Task<Seed> QueuedStepAsync(string node, CancellationToken ct)
    {
        var seed = await SeedAsync(ct, ReviewRunStatus.Queued);
        await using var scope = Scope();
        var walk = await WalkAsync(scope, seed, ct);
        walk.NewExecution(node, walk.Workflow.Node(node)!.Kind);
        await Db(scope).SaveChangesAsync(ct);
        return seed;
    }

    private async Task WatchRecoveryAsync(bool waived, bool withdraw, CancellationToken ct)
    {
        var seed = await QueuedStepAsync("await-checks", ct);
        Policy.WaitForChecks = "watch";
        Policy.WatchOnFailure = "status";
        Policy.FailedChecksBlock = !waived;
        Host.RequiredChecks = ["build", "lint"];
        Task Refresh() => ServiceAsync(service => service.RefreshAsync(seed.Id, ct));
        void Build(CodeHostCheckState state) =>
            Host.Checks[seed.Head] = [new("build", state), new("lint", CodeHostCheckState.Passed)];
        try
        {
            Build(waived ? CodeHostCheckState.Failed : CodeHostCheckState.Passed);
            await ExecuteAsync(seed, ct);
            var checks = ReviewChecksWait.Snapshot((await ReadRunAsync(seed, ct)).ChecksJson, seed.Head).ShouldNotBeNull();
            checks.Watching.ShouldBeTrue();
            checks.Announced.ShouldBe(waived ? seed.Head + ":build" : null);
            seed.Current()!.Description.ShouldBe("Approved by Antiphon");
            seed.Pr.ConversationReplies.ShouldBeEmpty();
            if (waived)
            {
                Build(CodeHostCheckState.Passed);
                await Refresh();
                seed.Pr.Statuses.Count(s => s.Status.Context == Context).ShouldBe(1);
            }

            Build(CodeHostCheckState.Failed);
            if (waived)
                await Refresh();
            else
            {
                Host.BeforeConversationReply = (_, _) => throw new Interrupted();
                try { await Should.ThrowAsync<Interrupted>(Refresh); }
                finally { Host.BeforeConversationReply = null; }
                (await HistoryAsync(seed, ct)).Last().Delivery.ShouldBe(ReviewApprovalDelivery.Published);
                seed.Pr.ConversationReplies.ShouldBeEmpty();
            }
            seed.Current()!.State.ShouldBe(CodeHostStatusState.Failure, "new failure after approval");
            var peer = withdraw ? await SeedAsync(ct, sha: seed.Head) : null;
            if (peer is not null)
            {
                await RoundAsync(peer, ct);
                peer.Current().ShouldBe(peer.Withdrawal);
            }
            if (!waived)
                Build(CodeHostCheckState.Passed);
            await Refresh();
            await Refresh();
            seed.Pr.ConversationReplies.ShouldHaveSingleItem("one notice even on immediate recovery").ShouldBe(
                $"**A required check failed on {seed.Head[..7]} after Antiphon approved it.**\n\n- required check failed: `build`\n\n"
                + "Antiphon set `antiphon/approval` to failure; it goes back to success once every required check passes. Push a fix, or re-run the check.");
            var states = seed.Pr.Statuses.Where(s => s.Status.Context == Context).Select(s => s.Status.State);
            states.ShouldBe(waived || withdraw
                ? new[] { CodeHostStatusState.Success, CodeHostStatusState.Failure }
                : new[] { CodeHostStatusState.Success, CodeHostStatusState.Failure, CodeHostStatusState.Success });
            if (peer is not null)
            {
                peer.Pr.ConversationReplies.ShouldBeEmpty();
                var last = factory.Applied.Last(a => a.Target.Repository == Identity && a.Sha == seed.Head && a.Status.Context == Context);
                (last.Target.PrNumber, last.Status).ShouldBe(((int?)peer.Number, peer.Withdrawal));
            }
            ReviewChecksWait.Snapshot((await ReadRunAsync(seed, ct)).ChecksJson, seed.Head)!.Announced
                .ShouldBe(waived ? seed.Head + ":build" : null);
        }
        finally
        {
            Policy.WaitForChecks = Policy.WatchOnFailure = null;
            Policy.FailedChecksBlock = null;
            Host.RequiredChecks = null;
        }
    }

    private async Task InterruptedBotApprovalAsync(CancellationToken ct)
    {
        var bot = await QueuedStepAsync("bot-approve", ct);
        Policy.StatusesRequired = true;
        try
        {
            factory.Cut.Arm("INSERT INTO \"ReviewApprovalIntents\"", rollback: false);
            await ExecuteAsync(bot, ct);
            factory.Cut.Hits.ShouldBe(1);
            var pending = (await HistoryAsync(bot, ct)).ShouldHaveSingleItem();
            (pending.Required, pending.Delivery, pending.Attempts).ShouldBe((true, ReviewApprovalDelivery.PendingPublish, 0));
            bot.Current().ShouldBeNull();
            var waiting = await ReadRunAsync(bot, ct);
            waiting.ShouldSatisfyAllConditions(
                r => r.Nodes.MaxBy(n => n.Sequence)!.NodeId.ShouldBe("bot-approve", "unconfirmed frontier"),
                r => r.Nodes.Single(n => n.NodeId == "bot-approve").Status.ShouldBe(ReviewNodeStatus.Running),
                r => r.Status.ShouldBe(ReviewRunStatus.Running),
                _ => bot.Pr.Merges.ShouldBeEmpty());

            await RecoverAsync(ct);
            bot.Current()!.State.ShouldBe(CodeHostStatusState.Success);
            await ExecuteAsync(bot, ReviewRunStatus.Running, ct);
            var resumed = await ReadRunAsync(bot, ct);
            resumed.Status.ShouldBe(ReviewRunStatus.AtGate);
            resumed.Nodes.Single(n => n.NodeId == "bot-approve").Status.ShouldBe(ReviewNodeStatus.Succeeded);
            resumed.Nodes.Single(n => n.NodeId == "merge-gate").Status.ShouldBe(ReviewNodeStatus.Waiting);
            (await HistoryAsync(bot, ct)).ShouldHaveSingleItem().Sequence.ShouldBe(pending.Sequence);
            bot.Pr.Approvals.ShouldBe(new[] { bot.Head });
            bot.Pr.Statuses.Count(s => s.Status.Context == Context).ShouldBe(1);
        }
        finally { Policy.StatusesRequired = false; }
    }

    private async Task InterruptedPromotionAttemptAsync(CancellationToken ct)
    {
        var seed = await DryPromotionAsync(ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Policy.StatusesRequired = true;
        try
        {
            Host.BeforeStatus = (_, _, token) =>
            {
                stop.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            };
            try
            {
                await Should.ThrowAsync<OperationCanceledException>(() =>
                    ServiceAsync(service => service.PromoteDryRunAsync(seed.Id, true, stop.Token)));
            }
            finally { Host.BeforeStatus = null; }
            var sending = (await HistoryAsync(seed, ct)).ShouldHaveSingleItem();
            (sending.Required, sending.Attempts, sending.Outcome).ShouldBe((true, 1, "sending"));
            await RecoverAsync(ct);
            (await ReadRunAsync(seed, ct)).DryRun.ShouldBeTrue();
            seed.Current().ShouldBeNull("interrupted required promotion cannot retry its POST");
            await ServiceAsync(service => service.PromoteDryRunAsync(seed.Id, true, ct));
            (await ReadRunAsync(seed, ct)).DryRun.ShouldBeFalse();
            seed.Pr.Statuses.ShouldHaveSingleItem().Status.State.ShouldBe(CodeHostStatusState.Success);
        }
        finally { Policy.StatusesRequired = false; }
    }

    private async Task LivePromotionCorrectionAsync(CancellationToken ct)
    {
        var seed = await DryPromotionAsync(ct);
        var peer = await SeedAsync(ct, sha: seed.Head);
        CodeHostTarget? origin = null;
        CodeHostCommitStatus? late = null;
        Host.BeforeStatus = (target, status, _) =>
        {
            (origin, late) = (target, status);
            throw new CodeHostException(CodeHostFailureKind.Unavailable, "abandoned withdrawal");
        };
        try { await RoundAsync(peer, ct); }
        finally { Host.BeforeStatus = null; }
        late.ShouldBe(peer.Withdrawal);

        Policy.StatusesRequired = true;
        try { await ServiceAsync(service => service.PromoteDryRunAsync(seed.Id, true, ct)); }
        finally { Policy.StatusesRequired = false; }
        (await ReadRunAsync(seed, ct)).DryRun.ShouldBeFalse();
        var promotion = (await HistoryAsync(seed, ct)).ShouldHaveSingleItem();
        (promotion.Required, promotion.Delivery).ShouldBe((true, ReviewApprovalDelivery.Published));
        promotion.NextAttemptAt.ShouldNotBeNull().ShouldBeGreaterThan(Now);
        var success = new CodeHostCommitStatus(Context, CodeHostStatusState.Success, "last", seed.Link);
        seed.Current().ShouldBe(success);

        // The two PRs share one commit status, even though each has its own run link.
        var recipient = origin.ShouldNotBeNull();
        await Host.SetCommitStatusAsync(recipient, peer.Head, late.ShouldNotBeNull(), ct);
        Host.BeforeStatus = (_, _, _) => throw new CodeHostException(CodeHostFailureKind.Unavailable, "correction offline");
        try { await RecoverAsync(ct); }
        finally { Host.BeforeStatus = null; }
        var retry = (await HistoryAsync(seed, ct)).ShouldHaveSingleItem();
        (retry.Sequence, retry.Attempts, retry.Outcome).ShouldBe((promotion.Sequence, 2, "Unavailable"));
        retry.NextAttemptAt.ShouldNotBeNull().ShouldBeGreaterThan(Now);
        (await Host.CurrentStatusAsync(recipient, seed.Head, Context, ct)).ShouldBe(peer.Withdrawal);

        await RecoverAsync(ct);
        (await Host.CurrentStatusAsync(recipient, seed.Head, Context, ct)).ShouldBe(success, "live promotion correction");
        factory.Applied.Where(a => a.Sha == seed.Head).Select(a => a.Status).ShouldBe(new[] { success, peer.Withdrawal, success });
        var restored = (await HistoryAsync(seed, ct)).ShouldHaveSingleItem();
        (restored.Sequence, restored.Delivery).ShouldBe((promotion.Sequence, ReviewApprovalDelivery.Published));
    }

    private async Task UnavailablePromotionAsync(bool interrupt, CancellationToken ct)
    {
        var seed = await DryPromotionAsync(ct);
        Policy.StatusesRequired = true;
        Task Promote() => ServiceAsync(service => service.PromoteDryRunAsync(seed.Id, true, ct));
        try
        {
            Host.BeforeStatus = (_, _, _) => throw new CodeHostException(CodeHostFailureKind.Unavailable, "offline");
            try
            {
                if (interrupt)
                {
                    factory.Cut.AfterResult = () => throw new Interrupted();
                    await Should.ThrowAsync<Interrupted>(Promote);
                }
                else
                    await Should.ThrowAsync<Antiphon.Server.Application.Exceptions.ServiceUnavailableException>(Promote);
            }
            finally { Host.BeforeStatus = null; factory.Cut.AfterResult = null; }
            (await ReadRunAsync(seed, ct)).DryRun.ShouldBeTrue();
            seed.Current().ShouldBeNull();
            var failed = (await HistoryAsync(seed, ct)).ShouldHaveSingleItem();
            (failed.Required, failed.Attempts, failed.Outcome).ShouldBe((true, 1, "Unavailable"));
            await RecoverAsync(ct);
            (await ReadRunAsync(seed, ct)).DryRun.ShouldBeTrue();
            seed.Current().ShouldBeNull("failed required promotion cannot grant approval on a later pass");
            failed.Delivery.ShouldBe(ReviewApprovalDelivery.Superseded, "first failure outcome");
            failed.NextAttemptAt.ShouldBeNull();
            (await HistoryAsync(seed, ct)).ShouldHaveSingleItem().Delivery.ShouldBe(ReviewApprovalDelivery.Superseded);
            await Promote();
            (await ReadRunAsync(seed, ct)).DryRun.ShouldBeFalse();
            seed.Pr.Statuses.ShouldHaveSingleItem().Status.ShouldBe(new CodeHostCommitStatus(Context, CodeHostStatusState.Success, "last", seed.Link));
        }
        finally { Policy.StatusesRequired = false; }
    }

    private async Task RequiredProducersAsync(CancellationToken ct)
    {
        Policy.StatusesRequired = true;
        try
        {
            var bot = await QueuedStepAsync("bot-approve", ct);
            Host.RefuseStatuses = true;
            await ExecuteAsync(bot, ct);
            Host.RefuseStatuses = false;
            var failed = await ReadRunAsync(bot, ct);
            var refused = (await HistoryAsync(bot, ct)).ShouldHaveSingleItem();
            refused.Delivery.ShouldBe(ReviewApprovalDelivery.Superseded);
            bot.Pr.Approvals.ShouldBe(new[] { bot.Head });

            var carry = await QueuedStepAsync("update-branch", ct);
            carry.Pr.UpdatedHead = Guid.NewGuid().ToString("N") + "00002294";
            var head = carry.Pr.UpdatedHead;
            await using (var scope = Scope())
            {
                await using var transaction = await Db(scope).Database.BeginTransactionAsync(ct);
                await scope.ServiceProvider.GetRequiredService<IAdvisoryLocks>().AcquireAsync(
                    ReviewApprovalPublisher.SenderKey(Identity.Key, head), ct);
                await ExecuteAsync(carry, ct);
                var pending = (await HistoryAsync(carry, ct)).ShouldHaveSingleItem();
                (pending.Sha, pending.Required, pending.Attempts).ShouldBe((head, true, 0));
                carry.Pr.AsyncBranchUpdate = true;
                await ExecuteAsync(carry, ct);
            }
            var waiting = await ReadRunAsync(carry, ct);
            var updates = carry.Pr.BranchUpdates.ToArray();
            var merges = carry.Pr.Merges.Count;
            await RecoverAsync(ct);
            bot.Current().ShouldBeNull();
            failed.ShouldSatisfyAllConditions(
                r => r.Status.ShouldBe(ReviewRunStatus.Failed, "required bot refusal"),
                r => r.Nodes.Single(n => n.NodeId == "bot-approve").Status.ShouldBe(ReviewNodeStatus.Failed),
                r => r.Nodes.Any(n => n.NodeId == "merge-gate").ShouldBeFalse(),
                _ => waiting.Status.ShouldBe(ReviewRunStatus.Queued, "unconfirmed carry-forward"),
                _ => updates.ShouldBe(new[] { carry.Head }, "update replay"),
                _ => merges.ShouldBe(0, "unconfirmed merge"));
            carry.Current(head)!.State.ShouldBe(CodeHostStatusState.Success);
            await ExecuteAsync(carry, ct);
            carry.Pr.BranchUpdates.ShouldBe(new[] { carry.Head });
            carry.Pr.Merges.ShouldHaveSingleItem().Item1.ShouldBe(head);
            (await HistoryAsync(carry, ct)).ShouldHaveSingleItem().Delivery.ShouldBe(ReviewApprovalDelivery.Published);
        }
        finally { Policy.StatusesRequired = false; Host.RefuseStatuses = false; }
    }

    private async Task ContestedPromotionAsync(CancellationToken ct)
    {
        var seed = await DryPromotionAsync(ct);
        Policy.StatusesRequired = true;
        Task Promote() => ServiceAsync(s => s.PromoteDryRunAsync(seed.Id, true, ct));
        try
        {
            factory.Cut.Arm("INSERT INTO \"ReviewApprovalIntents\"", rollback: false);
            await Should.ThrowAsync<Interrupted>(Promote);
            var authorized = (await HistoryAsync(seed, ct)).ShouldHaveSingleItem();
            authorized.Required.ShouldBeTrue();
            var waiting = factory.Cut.SenderWaiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? promotion = null;
            try
            {
                await WhilePostingAsync(seed, CodeHostStatusState.Success, () => RecoverAsync(ct), async () =>
                {
                    promotion = Promote();
                    await Task.WhenAny(promotion, waiting.Task).WaitAsync(ct);
                    (await ReadRunAsync(seed, ct)).DryRun.ShouldBeTrue();
                }, ct);
            }
            finally
            {
                if (promotion is not null)
                    await promotion;
            }
            (await ReadRunAsync(seed, ct)).DryRun.ShouldBeFalse();
            var result = (await HistoryAsync(seed, ct)).ShouldHaveSingleItem("one promotion");
            (result.Sequence, result.Delivery).ShouldBe((authorized.Sequence, ReviewApprovalDelivery.Published));
            var applied = factory.Applied.Where(a => a.Sha == seed.Head).ShouldHaveSingleItem();
            (applied.Target.Repository, applied.Target.PrNumber).ShouldBe((Identity, (int?)seed.Number));
            applied.Status.ShouldBe(new CodeHostCommitStatus(Context, CodeHostStatusState.Success, "last", seed.Link));
        }
        finally { Policy.StatusesRequired = false; factory.Cut.SenderWaiting = null; }
    }
}
