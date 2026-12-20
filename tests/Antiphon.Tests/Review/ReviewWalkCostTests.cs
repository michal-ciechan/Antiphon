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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Integration")]
public sealed class ReviewWalkCostTests
{
    private static readonly DateTime Now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2638_shutdown_saves_pending_usage_only_for_the_current_iteration(bool superseded, CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var walk = Walk(db);
        var fanOut = walk.NewExecution("review", ReviewNodeKind.FanOut);
        fanOut.Status = ReviewNodeStatus.Running;
        var child = walk.NewExecution("reviewer", ReviewNodeKind.Agent, "group");
        child.Status = ReviewNodeStatus.Waiting;
        var stopped = superseded ? child : walk.NewExecution("reviewer", ReviewNodeKind.Agent, "other");
        if (!superseded)
            stopped.Status = ReviewNodeStatus.Skipped;
        await db.SaveChangesAsync(ct);

        var usage = Usage(0.00125m);
        ReviewReviewSteps.Usage(walk, child, usage, fanOut);
        child.Status = ReviewNodeStatus.Succeeded;

        // A push keeps the executor claim. In the current case an independent stop costs exactly as much.
        await using var refresh = new AppDbContext(options);
        var service = new ReviewServiceStore(refresh);
        if (superseded)
        {
            await using var push = await refresh.Database.BeginTransactionAsync(ct);
            await service.LockRunWriteAsync(walk.Run.Id, ct);
            await service.RetireAgentItemsBeforeAsync(walk.Run.Id, 2, Now, false, ct);
            refresh.ReviewIterations.Add(new ReviewIteration { RunId = walk.Run.Id, Iteration = 2, Trigger = "push", StartedAt = Now });
            (await refresh.ReviewRuns.SingleAsync(ct)).Status = ReviewRunStatus.Queued;
            await refresh.SaveChangesAsync(ct);
            await push.CommitAsync(ct);
        }
        await using (var stop = await refresh.Database.BeginTransactionAsync(ct))
        {
            await service.LockRunWriteAsync(walk.Run.Id, ct);
            await service.AddStoppedUsageAsync(walk.Run.Id, stopped.Id, usage, false, ct);
            await stop.CommitAsync(ct);
        }

        var before = await db.ReviewRuns.AsNoTracking().SingleAsync(ct);
        before.CostUsd.ShouldBe(0.00125m);
        before.ExecutorClaimId.ShouldBe(walk.ClaimId);
        await Should.ThrowAsync<OperationCanceledException>(() => walk.SaveReviewerIfCurrentAsync(new CancellationToken(canceled: true)));
        using var executor = new ReviewWorkflowExecutor(null!, new ReviewExecutorSignal(), Options.Create(new ReviewExecutorSettings()),
            TimeProvider.System, NullLogger<ReviewWorkflowExecutor>.Instance);
        await executor.ReleaseAsync(walk, fanOut);

        var saved = await db.ReviewRuns.AsNoTracking().Include(r => r.Nodes).SingleAsync(ct);
        var reviewer = saved.Nodes.Single(n => n.Id == child.Id);
        saved.Status.ShouldBe(ReviewRunStatus.Queued);
        (saved.CostUsd, reviewer.Status, reviewer.CostUsd).ShouldBe(superseded
            ? (0.00125m, ReviewNodeStatus.Skipped, 0.00125m)
            : (0.00250m, ReviewNodeStatus.Succeeded, 0.00125m));
        saved.Nodes.Single(n => n.Id == fanOut.Id).Status.ShouldBe(superseded ? ReviewNodeStatus.Running : ReviewNodeStatus.Pending);
        if (superseded)
        {
            reviewer.Outcome.ShouldBe(ReviewNodeExecution.SupersededOutcome);
            db.ChangeTracker.Entries().ShouldBeEmpty();
        }
        saved.Nodes.Sum(n => n.CostUsd).ShouldBe(saved.CostUsd);
    }

    [Test]
    [Arguments(2004)]
    [Arguments(2005)]
    [Arguments(2006)]
    public async Task C2638_fork_base_charges_follow_the_stored_cumulative_execution_cost(int tenthsOfMicrodollar, CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var walk = Walk(db);
        var fanOut = walk.NewExecution("review", ReviewNodeKind.FanOut);
        fanOut.Status = ReviewNodeStatus.Running;
        await db.SaveChangesAsync(ct);

        var usage = Usage(0.000100m) with { ForkBase = Usage(tenthsOfMicrodollar / 10_000_000m) };
        foreach (var group in new[] { "first", "second" })
        {
            var child = walk.NewExecution("reviewer", ReviewNodeKind.Agent, group);
            ReviewReviewSteps.Usage(walk, child, usage, fanOut);
            child.Status = ReviewNodeStatus.Succeeded;
            (await walk.SaveReviewerIfCurrentAsync(ct)).ShouldBeTrue();

            var saved = await db.ReviewRuns.AsNoTracking().Include(r => r.Nodes).SingleAsync(ct);
            saved.Nodes.Single(n => n.Id == child.Id).CostUsd.ShouldBe(0.000100m);
            saved.Nodes.Single(n => n.Id == fanOut.Id).CostUsd.ShouldBe(group == "second" ? 0.000401m
                : tenthsOfMicrodollar == 2004 ? 0.000200m : 0.000201m);
            saved.CostUsd.ShouldBe(saved.Nodes.Sum(n => n.CostUsd), group);
        }
        walk.Run.CostUsd.ShouldBe(0.000601m);
    }

    private static ReviewAgentUsage Usage(decimal cost) => new("claude-cli", "fixture", ReviewTransport.OneShot, 100, 0, cost, "actual");

    private static ReviewWalk Walk(AppDbContext db)
    {
        var iteration = new ReviewIteration { Iteration = 1, Trigger = "opened", StartedAt = Now };
        var run = new ReviewRun
        {
            Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "org/walk", PrNumber = 1, CreatedAt = Now },
            Status = ReviewRunStatus.Running, Stage = ReviewStage.Review, StartedAt = Now, UpdatedAt = Now,
            Iterations = [iteration], ExecutorClaimId = Guid.NewGuid(),
        };
        db.ReviewRuns.Add(run);
        return new ReviewWalk(null!, new ReviewWalkStore(db), new EfUnitOfWork(db), run, iteration, ReviewWorkflowYaml.LoadDefault(),
            TimeProvider.System) { ClaimId = run.ExecutorClaimId };
    }
}
