using Npgsql;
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
    private static AppDbContext Db(AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<AppDbContext>();
    private static ReviewApprovalPublisher Publisher(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<ReviewApprovalPublisher>();

    private async Task<List<ReviewApprovalIntent>> HistoryAsync(Seed seed, CancellationToken ct)
    {
        await using var scope = Scope();
        return await Db(scope).ReviewApprovalIntents.AsNoTracking().Where(i => i.RunId == seed.Id).OrderBy(i => i.Sequence).ToListAsync(ct);
    }

    private async Task<ReviewRun> ReadRunAsync(Seed seed, CancellationToken ct)
    {
        await using var scope = Scope();
        return await scope.ServiceProvider.GetRequiredService<IReviewWorkflowExecutorStore>().TrackedWalkRunAsync(seed.Id, ct);
    }

    private async Task<ReviewApprovalIntent> CutRoundAsync(Seed seed, CancellationToken ct, string label)
    {
        factory.Cut.Arm("INSERT INTO \"ReviewIterations\"", rollback: false);
        await Should.ThrowAsync<Interrupted>(() => RoundAsync(seed, ct));
        factory.Cut.Hits.ShouldBe(1);
        (await ReadRunAsync(seed, ct)).Iterations.Count.ShouldBe(2);
        var row = (await HistoryAsync(seed, ct)).ShouldHaveSingleItem(label);
        (row.Iteration, row.Attempts, row.Delivery).ShouldBe((2, 0, ReviewApprovalDelivery.PendingPublish), label);
        (row.HostId, row.RepositoryKey, row.Repo, row.PrNumber, row.Sha).ShouldBe(("github", Identity.Key, Repo, seed.Number, seed.Head));
        (row.State, row.Description, row.TargetUrl).ShouldBe(("Pending", seed.Withdrawal.Description, seed.Link));
        return row;
    }

    private async Task StartupAndTickAsync(CancellationToken ct)
    {
        var seed = await SeedAsync(ct);
        await CutRoundAsync(seed, ct, "commit-intent");
        using var worker = new ReviewCodeHostWriteReconciler(Scopes, Options.Create(new ReviewKafkaEventSettings { Enabled = false }),
            Clock, NullLogger<ReviewCodeHostWriteReconciler>.Instance);
        Task NextResult()
        {
            var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            factory.Cut.AfterResult = () => { sent.TrySetResult(); return Task.CompletedTask; };
            return sent.Task;
        }

        var startup = NextResult();
        await worker.StartAsync(ct);
        try
        {
            await startup.WaitAsync(ct);
            seed.Current().ShouldBe(seed.Withdrawal, "startup");
            var tick = await SeedAsync(ct);
            await CutRoundAsync(tick, ct, "commit-intent");
            var next = NextResult();
            Clock.Advance(TimeSpan.FromSeconds(29));
            tick.Current()!.State.ShouldBe(CodeHostStatusState.Success);
            Clock.Advance(TimeSpan.FromSeconds(1));
            await next.WaitAsync(ct);
            tick.Current().ShouldBe(tick.Withdrawal, "tick");
        }
        finally
        {
            factory.Cut.AfterResult = null;
            await worker.StopAsync(ct);
        }
    }

    private async Task WithdrawalCutsAsync(CancellationToken ct)
    {
        var cut = await SeedAsync(ct);
        var pending = await CutRoundAsync(cut, ct, "commit-intent");
        var attempts = Host.StatusWriteAttempts;
        Host.StatusesRefusedReason = "read-only";
        try
        {
            await RecoverAsync(ct);
            await RecoverAsync(ct);
            Host.StatusWriteAttempts.ShouldBe(attempts, "memo");
        }
        finally { Host.StatusesRefusedReason = null; }
        await RecoverAsync(ct);
        cut.Current().ShouldBe(cut.Withdrawal);
        var sent = (await HistoryAsync(cut, ct)).Single();
        (sent.Sequence, sent.Description, sent.Delivery).ShouldBe((pending.Sequence, pending.Description, ReviewApprovalDelivery.Published));

        var immediate = await SeedAsync(ct);
        factory.Cut.Arm("INSERT INTO \"ReviewIterations\"", rollback: true);
        await Should.ThrowAsync<Interrupted>(() => RoundAsync(immediate, ct));
        factory.Cut.Hits.ShouldBe(1);
        (await HistoryAsync(immediate, ct)).ShouldBeEmpty();
        (await ReadRunAsync(immediate, ct)).Status.ShouldBe(ReviewRunStatus.Approved);
        immediate.Pr.Statuses.Count.ShouldBe(1);
        await RoundAsync(immediate, ct);
        immediate.Current().ShouldBe(immediate.Withdrawal, "immediate");
    }

    private async Task CommandsAsync(Seed seed, CancellationToken ct)
    {
        var state = new ReviewPollingState();
        async Task<string?> PollAsync()
        {
            using var poller = new ReviewPoller(Scopes, state, Options.Create(new ReviewPollingSettings()),
                Clock, NullLogger<ReviewPoller>.Instance);
            return (await poller.PollRepositoryAsync(Repository, "test", ct)).Error;
        }
        async Task<int> ClaimsAsync(Seed run)
        {
            await using var scope = Scope();
            return await Db(scope).Set<ReviewPollingCommandClaim>().CountAsync(c => c.PrNumber == run.Number && c.Reply != null, ct);
        }
        Host.ContainsPullRequest = (_, number) => number == seed.Number;
        Host.Comment(seed.Number, "22941", "lee", "MEMBER", "/antiphon recheck", Clock.GetUtcNow().UtcDateTime);
        try
        {
            factory.Cut.Arm("SET \"Reply\"", rollback: true);
            (await PollAsync()).ShouldNotBeNull();
            factory.Cut.Hits.ShouldBe(1);
            seed.Pr.Statuses.Count(s => s.Status.State == CodeHostStatusState.Pending).ShouldBe(0, "rollback-host");
            (await ClaimsAsync(seed)).ShouldBe(0);
            (await HistoryAsync(seed, ct)).ShouldBeEmpty();
            (await ReadRunAsync(seed, ct)).Iterations.Count.ShouldBe(1);

            factory.Cut.Arm("SET \"Reply\"", rollback: false);
            (await PollAsync()).ShouldNotBeNull();
            factory.Cut.Hits.ShouldBe(1);
            (await ClaimsAsync(seed)).ShouldBe(1);
            (await ReadRunAsync(seed, ct)).Iterations.Count.ShouldBe(2);
            (await HistoryAsync(seed, ct)).ShouldHaveSingleItem("claim-intent").Attempts.ShouldBe(0);
            seed.Pr.Statuses.Count.ShouldBe(1);
            await RecoverAsync(ct);
            seed.Current().ShouldBe(seed.Withdrawal);
            Host.Comment(seed.Number, "22941", "lee", "MEMBER", "/antiphon recheck", Clock.GetUtcNow().UtcDateTime);
            (await PollAsync()).ShouldBeNull();
            (await HistoryAsync(seed, ct)).Count.ShouldBe(1);
            seed.Pr.Statuses.Count.ShouldBe(2);

            var next = await SeedAsync(ct);
            Host.ContainsPullRequest = (_, number) => number == next.Number;
            Host.Comment(next.Number, "22942", "lee", "MEMBER", "/antiphon recheck", Clock.GetUtcNow().UtcDateTime);
            (bool Writer, int Gate, int Claims)? held = null;
            Host.BeforeStatus = async (target, status, _) =>
            {
                if (target.PrNumber == next.Number && status.Context == Context)
                    held = (state.GateForIdentity(Identity.Key).Peek().Writer, state.For(Repository).Gate.CurrentCount, await ClaimsAsync(next));
            };
            (await PollAsync()).ShouldBeNull();
            held.ShouldBe((false, 1, 1), "repo-free");
            next.Current().ShouldBe(next.Withdrawal);
        }
        finally { Host.ContainsPullRequest = null; Host.BeforeStatus = null; }
    }

    private async Task ContentionAsync(bool close, CancellationToken ct)
    {
        var seed = await SeedAsync(ct, ReviewRunStatus.AtGate);
        var b = Guid.NewGuid().ToString("N") + "aaaa0001";
        var c = Guid.NewGuid().ToString("N") + "aaaa0002";
        await WhilePostingAsync(seed, CodeHostStatusState.Pending, () => PushAsync(seed, b, ct), async () =>
        {
            await using var scope = Scope();
            var db = Db(scope);
            string? error = null;
            try { await db.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "ReviewRuns" WHERE "Id"={seed.Id} FOR UPDATE NOWAIT""", ct); }
            catch (PostgresException ex) { error = ex.SqlState; }
            error.ShouldBeNull("row-free");
            var intent = (await HistoryAsync(seed, ct)).Single();
            try { await db.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "ReviewApprovalIntents" WHERE "Sequence"={intent.Sequence} FOR UPDATE NOWAIT""", ct); }
            catch (PostgresException ex) { error = ex.SqlState; }
            error.ShouldBeNull("row-free");
            factory.Services.GetRequiredService<ReviewPollingState>().GateForIdentity(Identity.Key).Peek().Readers.ShouldBe(0, "pr-free");
            var competitor = await SeedAsync(ct, sha: b);
            await RoundAsync(competitor, ct);
            (await HistoryAsync(competitor, ct)).ShouldHaveSingleItem("row-free").Attempts.ShouldBe(0);
            if (close)
            {
                await ServiceAsync(s => s.CloseAsync(seed.Id, null, ct));
                (await ReadRunAsync(seed, ct)).Status.ShouldBe(ReviewRunStatus.Closed);
            }
            else
            {
                await PushAsync(seed, c, ct);
                (await ReadRunAsync(seed, ct)).BehindHeadSha.ShouldBe(c);
            }
        }, ct);
        if (!close)
            seed.Current(c)!.Description.ShouldBe("Human review is still required; a push does not close this gate");
        factory.Applied.Last(a => a.Sha == b).Status.Description.ShouldBe("Re-review requested by lee");
    }

    private async Task CheckSupersessionAsync(CancellationToken ct)
    {
        foreach (var moved in new[] { false, true })
        {
            var seed = await SeedAsync(ct, ReviewRunStatus.Running);
            await using var scope = Scope();
            var stale = await WalkAsync(scope, seed, ct);
            var other = Guid.NewGuid().ToString("N") + "12345678";
            if (moved)
            {
                await using var write = Scope();
                await Db(write).ReviewSubjects.Where(s => s.Id == stale.Run.SubjectId).ExecuteUpdateAsync(
                    set => set.SetProperty(s => s.HeadSha, other), ct);
            }
            else
            {
                await PushAsync(seed, other, ct);
                await PushAsync(seed, seed.Head, ct);
            }
            (await ReadRunAsync(seed, ct)).ExecutorClaimId.ShouldBe(stale.ClaimId);
            try { await ApproveAsync(stale, ct); }
            catch (RunFinishedUnderWalkException) { }
            (await HistoryAsync(seed, ct)).Count(i => i.Iteration == 1 && i.State == "Success").ShouldBe(0,
                moved ? "moved-head" : "old-iteration");
            seed.Current().ShouldBeNull();
        }

        foreach (var retirement in new[] { "push", "close", "finish" })
        {
            var seed = await SeedAsync(ct, ReviewRunStatus.Running);
            await using var scope = Scope();
            var blocked = await StageAsync(seed, CodeHostStatusState.Success, "unsent", ct);
            if (retirement == "push")
                await PushAsync(seed, new string('9', 40), ct);
            else if (retirement == "close")
                await ServiceAsync(s => s.CloseAsync(seed.Id, null, ct));
            else
            {
                seed.Pr.State = CodeHostPullRequestState.Closed;
                await ServiceAsync(s => s.RefreshAsync(seed.Id, ct));
            }
            (await HistoryAsync(seed, ct)).Single(i => i.Sequence == blocked.Sequence).Delivery
                .ShouldBe(ReviewApprovalDelivery.Superseded, "retirement");
            await RecoverAsync(ct);
            seed.Current().ShouldBeNull();
        }

        var retired = await SeedAsync(ct, ReviewRunStatus.Running);
        await using (var scope = Scope())
        {
            var stale = await WalkAsync(scope, retired, ct);
            await PushAsync(retired, new string('7', 40), ct);
            await PushAsync(retired, retired.Head, ct);
            var before = await ReadRunAsync(retired, ct);
            before.ExecutorClaimId.ShouldBe(stale.ClaimId);
            before.Subject.HeadSha.ShouldBe(retired.Head);
            before.Iterations.Max(i => i.Iteration).ShouldBe(3);
            var successor = new ReviewIteration { Id = Guid.NewGuid(), RunId = retired.Id, Iteration = 2, Round = 4,
                Trigger = "push", StartedAt = stale.Now() };
            Db(scope).Add(successor);
            stale.MoveTo(successor);
            (await stale.SaveIfOpenAsync(ct)).ShouldBeFalse("retired predecessor");
            (await ReadRunAsync(retired, ct)).Iterations.Any(i => i.Id == successor.Id).ShouldBeFalse();
        }

        foreach (var executor in new[] { false, true })
        {
            var seed = await SeedAsync(ct, ReviewRunStatus.Running);
            await using var prior = Scope();
            (await ApproveAsync(await WalkAsync(prior, seed, ct), ct)).ShouldBeTrue();
            seed.Current()!.State.ShouldBe(CodeHostStatusState.Success);
            await PushAsync(seed, new string('8', 40), ct);
            if (!executor)
                await PushAsync(seed, seed.Head, ct);
            else
            {
                await using var scope = Scope();
                var walk = await WalkAsync(scope, seed, ct);
                var next = new ReviewIteration { Id = Guid.NewGuid(), RunId = seed.Id, Iteration = 3, Round = 4,
                    Trigger = "push", StartedAt = walk.Now() };
                Db(scope).Add(next);
                walk.MoveTo(next);
                var intake = walk.NewExecution(ReviewIntake.NodeId, ReviewNodeKind.Code);
                await walk.SaveIfOpenAsync(ct);
                (await ReadRunAsync(seed, ct)).Iterations.Count(i => i.Iteration == 3).ShouldBe(1, "back-edge");
                seed.Pr.Push(seed.Head, [], "");
                await ReviewIntakeSteps.IntakeAsync(walk, walk.Workflow.Node(ReviewIntake.NodeId)!, intake, ct);
                (await walk.SaveIfOpenAsync(ct)).ShouldBeTrue();
            }
            seed.Current()!.State.ShouldBe(CodeHostStatusState.Pending, "return-pending");
        }

        var outcomes = new List<(ReviewGateDecision Decision, ReviewApprovalDelivery Delivery, CodeHostStatusState? Status)>();
        foreach (var decision in new[] { ReviewGateDecision.Close, ReviewGateDecision.AnotherRound })
        {
            var close = decision == ReviewGateDecision.Close;
            var seed = close ? await DecisionAsync(ct) : await SeedAsync(ct, ReviewRunStatus.AtGate);
            if (close)
            {
                Host.RefuseStatuses = true;
                try { await ExecuteAsync(seed, ct); }
                finally { Host.RefuseStatuses = false; }
            }
            else
                await StageAsync(seed, CodeHostStatusState.Success, "unsent", ct);
            var prior = (await HistoryAsync(seed, ct)).Single();
            prior.Delivery.ShouldBe(ReviewApprovalDelivery.PendingPublish);
            await using var read = Scope();
            var gate = await Db(read).ReviewGates.SingleAsync(g => g.RunId == seed.Id && g.Status != ReviewQueueItemStatus.Done, ct);
            gate.Kind.ShouldBe(close ? ReviewGateKind.MergeGate : ReviewGateKind.ReviewGate);
            await ServiceAsync(service => service.DecideAsync(gate.Id, new GateDecisionRequest(decision), ct));
            var run = await ReadRunAsync(seed, ct);
            run.Status.ShouldBe(close ? ReviewRunStatus.Closed : ReviewRunStatus.Queued);
            run.Iterations.Count.ShouldBe(close ? 1 : 2);
            var delivery = (await HistoryAsync(seed, ct)).Single(i => i.Sequence == prior.Sequence).Delivery;
            await RecoverAsync(ct);
            outcomes.Add((decision, delivery, seed.Current()?.State));
        }
        outcomes.ShouldAllBe(o => o.Delivery == ReviewApprovalDelivery.Superseded && o.Status != CodeHostStatusState.Success,
            "gate retirement");
    }
}
