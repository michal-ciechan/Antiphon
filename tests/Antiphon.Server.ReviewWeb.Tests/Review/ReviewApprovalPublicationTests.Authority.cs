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
        walk.NewExecution(node, ReviewNodeKind.Code);
        await Db(scope).SaveChangesAsync(ct);
        return seed;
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
