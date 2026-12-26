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
            await PushAsync(refresh, service, walk.Run.Id, ct);
        await using (var stop = await refresh.Database.BeginTransactionAsync(ct))
        {
            await service.LockRunWriteAsync(walk.Run.Id, ct);
            await service.AddStoppedUsageAsync(walk.Run.Id, stopped.Id, usage, false, ct);
            await stop.CommitAsync(ct);
        }

        var before = await db.ReviewRuns.AsNoTracking().SingleAsync(ct);
        before.CostUsd.ShouldBe(0.00125m);
        before.ExecutorClaimId.ShouldBe(walk.ClaimId);
        await CancelAndReleaseAsync(walk, fanOut);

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
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2638_superseded_shutdown_keeps_the_paid_fork_base_once(bool independentStop, CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var walk = Walk(db);
        walk.NewExecution("earlier", ReviewNodeKind.FanOut).Status = ReviewNodeStatus.Succeeded;
        var fanOut = walk.NewExecution("review", ReviewNodeKind.FanOut);
        fanOut.Status = ReviewNodeStatus.Running;
        var child = walk.NewExecution("reviewer", ReviewNodeKind.Agent, "fork");
        child.Status = ReviewNodeStatus.Waiting;
        var sibling = independentStop ? walk.NewExecution("reviewer", ReviewNodeKind.Agent, "other") : null;
        if (sibling is not null)
            sibling.Status = ReviewNodeStatus.Waiting;
        await db.SaveChangesAsync(ct);

        var usage = Usage(0.001250m) with { ForkBase = Usage(0.000200m) };
        ReviewReviewSteps.Usage(walk, child, usage, fanOut);
        child.Status = ReviewNodeStatus.Succeeded;
        walk.Run.CostUsd.ShouldBe(0.001450m);

        await using var refresh = new AppDbContext(options);
        var service = new ReviewServiceStore(refresh);
        await PushAsync(refresh, service, walk.Run.Id, ct);
        // The woken iteration can start its own fan-out before retirement records the old one's bill.
        refresh.ReviewNodeExecutions.Add(new ReviewNodeExecution
        {
            RunId = walk.Run.Id, NodeId = "review", Kind = ReviewNodeKind.FanOut, Iteration = 2,
            Sequence = walk.Run.Nodes.Max(n => n.Sequence) + 1, Status = ReviewNodeStatus.Running,
        });
        await refresh.SaveChangesAsync(ct);
        (await refresh.ReviewRuns.AsNoTracking().SingleAsync(ct)).CostUsd.ShouldBe(0m);
        await using (var stop = await refresh.Database.BeginTransactionAsync(ct))
        {
            await service.LockRunWriteAsync(walk.Run.Id, ct);
            if (sibling is not null)
                await service.AddStoppedUsageAsync(walk.Run.Id, sibling.Id, Usage(0.000200m), false, ct);
            await service.AddStoppedUsageAsync(walk.Run.Id, child.Id, usage, false, ct);
            await stop.CommitAsync(ct);
        }

        await CancelAndReleaseAsync(walk, fanOut);
        db.ChangeTracker.Entries().ShouldBeEmpty();
        var saved = await db.ReviewRuns.AsNoTracking().Include(r => r.Nodes).SingleAsync(ct);
        saved.Status.ShouldBe(ReviewRunStatus.Queued);
        saved.ExecutorClaimId.ShouldBe(walk.ClaimId);
        var reviewer = saved.Nodes.Single(n => n.Id == child.Id);
        reviewer.Status.ShouldBe(ReviewNodeStatus.Skipped);
        reviewer.Outcome.ShouldBe(ReviewNodeExecution.SupersededOutcome);
        var parent = saved.Nodes.Single(n => n.Id == fanOut.Id);
        parent.Status.ShouldBe(ReviewNodeStatus.Running);
        if (sibling is not null)
            saved.Nodes.Single(n => n.Id == sibling.Id).CostUsd.ShouldBe(0.000200m);
        (reviewer.CostUsd, parent.CostUsd, saved.CostUsd).ShouldBe(
            (0.001250m, 0.000200m, independentStop ? 0.001650m : 0.001450m));
        saved.Nodes.Sum(n => n.CostUsd).ShouldBe(saved.CostUsd);
    }

    private static async Task PushAsync(AppDbContext refresh, ReviewServiceStore service, Guid runId, CancellationToken ct)
    {
        await using var push = await refresh.Database.BeginTransactionAsync(ct);
        await service.LockRunWriteAsync(runId, ct);
        await service.RetireAgentItemsBeforeAsync(runId, 2, Now, false, ct);
        refresh.ReviewIterations.Add(new ReviewIteration { RunId = runId, Iteration = 2, Trigger = "push", StartedAt = Now });
        (await refresh.ReviewRuns.SingleAsync(ct)).Status = ReviewRunStatus.Queued;
        await refresh.SaveChangesAsync(ct);
        await push.CommitAsync(ct);
    }

    private static async Task CancelAndReleaseAsync(ReviewWalk walk, ReviewNodeExecution fanOut)
    {
        await Should.ThrowAsync<OperationCanceledException>(() => walk.SaveReviewerIfCurrentAsync(new CancellationToken(canceled: true)));
        using var executor = new ReviewWorkflowExecutor(null!, new ReviewExecutorSignal(), Options.Create(new ReviewExecutorSettings()),
            TimeProvider.System, NullLogger<ReviewWorkflowExecutor>.Instance);
        await executor.ReleaseAsync(walk, fanOut);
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

    [Test]
    public async Task C392_a_model_with_no_price_row_is_named_in_the_node_warnings_once(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var walk = Walk(db);
        var fanOut = walk.NewExecution("review", ReviewNodeKind.FanOut);
        fanOut.Status = ReviewNodeStatus.Running;
        var child = walk.NewExecution("reviewer", ReviewNodeKind.Agent, "group");
        child.Status = ReviewNodeStatus.Waiting;

        // Two attempts over the same unpriced model: the warning says it once, not once per attempt.
        ReviewReviewSteps.Usage(walk, child, Usage(0.001m) with { CostUnpricedModel = "claude-opus-5-6" }, fanOut);
        ReviewReviewSteps.Usage(walk, child, Usage(0.001m) with { CostUnpricedModel = "claude-opus-5-6" }, fanOut);
        walk.Warnings.Count(w => w.StartsWith(ReviewReviewSteps.UnpricedModelMarker, StringComparison.Ordinal)).ShouldBe(1);
        walk.Warnings.ShouldContain(ReviewReviewSteps.UnpricedWarning("claude-opus-5-6"));

        // A priced call adds nothing.
        walk.Warnings.Clear();
        ReviewReviewSteps.Usage(walk, child, Usage(0.001m), fanOut);
        walk.Warnings.ShouldBeEmpty();
    }

    [Test]
    public async Task C392_a_second_attempt_that_misses_another_model_adds_to_the_first(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var walk = Walk(db);
        var fanOut = walk.NewExecution("review", ReviewNodeKind.FanOut);
        fanOut.Status = ReviewNodeStatus.Running;
        var child = walk.NewExecution("reviewer", ReviewNodeKind.Agent, "group");
        child.Status = ReviewNodeStatus.Waiting;

        ReviewReviewSteps.Usage(walk, child, Usage(0.001m) with { CostUnpricedModel = "claude-opus-5-6" }, fanOut);
        walk.Warnings.Clear();
        ReviewReviewSteps.Usage(walk, child, Usage(0.001m) with { CostUnpricedModel = "claude-sonnet-5-5" }, fanOut);

        // Both models stay named on the child, which is what the fan-out rebuilds from; the second does not replace the first.
        child.Warnings.ShouldContain(ReviewReviewSteps.UnpricedWarning("claude-opus-5-6"));
        child.Warnings.ShouldContain(ReviewReviewSteps.UnpricedWarning("claude-sonnet-5-5"));
        child.Warnings!.Count(w => w.StartsWith(ReviewReviewSteps.UnpricedModelMarker, StringComparison.Ordinal)).ShouldBe(2);
    }

    [Test]
    public async Task C392_the_warning_survives_a_later_pass_that_collects_no_usage(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var walk = Walk(db);
        var fanOut = walk.NewExecution("review", ReviewNodeKind.FanOut);
        fanOut.Status = ReviewNodeStatus.Running;
        var answered = walk.NewExecution("reviewer", ReviewNodeKind.Agent, "group-a");
        answered.Status = ReviewNodeStatus.Waiting;
        var stillRunning = walk.NewExecution("reviewer", ReviewNodeKind.Agent, "group-b");
        stillRunning.Status = ReviewNodeStatus.Waiting;

        // Group A answers on this pass and is unpriced.
        ReviewReviewSteps.Usage(walk, answered, Usage(0.001m) with { CostUnpricedModel = "claude-opus-5-6" }, fanOut);
        answered.Status = ReviewNodeStatus.Succeeded;

        // A later pass starts fresh (the executor clears the run warnings) and collects nothing from group A, which has finished.
        walk.Warnings.Clear();

        // The fan-out's rebuild is what keeps it: the model is named from the child that recorded it.
        foreach (var warning in (answered.Warnings ?? []).Where(w => w.StartsWith(ReviewReviewSteps.UnpricedModelMarker, StringComparison.Ordinal)))
            walk.Warnings.Add(warning);
        walk.Warnings.ShouldContain(ReviewReviewSteps.UnpricedWarning("claude-opus-5-6"));
        ReviewReviewSteps.UnpricedModelOf(ReviewReviewSteps.UnpricedWarning("claude-opus-5-6")).ShouldBe("claude-opus-5-6");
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
