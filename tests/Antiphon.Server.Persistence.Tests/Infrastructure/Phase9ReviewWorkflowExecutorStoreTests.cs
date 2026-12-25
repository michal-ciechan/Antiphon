using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: <see cref="ReviewWorkflowExecutorStore"/>, the review executor's lease claim, failed-run and
/// superseded-node writes (with their outbox capture) and walk reads, against PostgreSQL. Each read and write is seeded
/// with rows that pass and fail its filter.
/// </summary>
[Category("Integration")]
public sealed class Phase9ReviewWorkflowExecutorStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Claimable_runs_are_queued_or_lapsed_with_a_head_and_each_claim_moves_only_its_own_kind()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var staleBefore = Now.AddMinutes(-5);
        var queued = Seed(db, 1, ReviewRunStatus.Queued, Now.AddMinutes(-1), "head");
        var lapsed = Seed(db, 2, ReviewRunStatus.Running, Now.AddMinutes(-10), "head");
        var leased = Seed(db, 3, ReviewRunStatus.Running, Now.AddMinutes(-1), "head");
        var headless = Seed(db, 4, ReviewRunStatus.Queued, Now.AddMinutes(-20), null);
        Seed(db, 5, ReviewRunStatus.Closed, Now.AddMinutes(-30), "head");
        var polling = Seed(db, 6, ReviewRunStatus.Queued, Now.AddMinutes(-2), "head");
        polling.Round = 3;
        db.ReviewNodeExecutions.AddRange(
            Node(polling, "intake", 1, ReviewNodeKind.Code, ReviewNodeStatus.Succeeded),
            Node(polling, "review", 2, ReviewNodeKind.FanOut, ReviewNodeStatus.Waiting));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewWorkflowExecutorStore(db);

        (await store.ClaimableRunIdsAsync(staleBefore, default)).ShouldBe([lapsed.Id, polling.Id, queued.Id]);

        (await store.ClaimQueuedAsync(lapsed.Id, Guid.NewGuid(), Now, staleBefore, default)).ShouldBe(0);
        (await store.ClaimQueuedAsync(queued.Id, Guid.NewGuid(), Now, staleBefore, default)).ShouldBe(1);
        (await store.ClaimQueuedAsync(queued.Id, Guid.NewGuid(), Now, staleBefore, default)).ShouldBe(0, "a claimed run is leased");
        (await store.ReclaimRunningAsync(leased.Id, Guid.NewGuid(), Now, staleBefore, default)).ShouldBe(0);
        (await store.ReclaimRunningAsync(lapsed.Id, Guid.NewGuid(), Now, staleBefore, default)).ShouldBe(1);
        (await store.ClaimAsync(headless.Id, Guid.NewGuid(), Now, staleBefore, default)).ShouldBe(1);
        (await store.ClaimAsync(headless.Id, Guid.NewGuid(), Now, staleBefore, default)).ShouldBe(0);

        var runs = await db.ReviewRuns.AsNoTracking().ToDictionaryAsync(r => r.Id);
        (runs[queued.Id].Status, runs[queued.Id].UpdatedAt).ShouldBe((ReviewRunStatus.Running, Now));
        (runs[lapsed.Id].Status, runs[lapsed.Id].UpdatedAt).ShouldBe((ReviewRunStatus.Running, Now));
        (runs[headless.Id].Status, runs[headless.Id].UpdatedAt).ShouldBe((ReviewRunStatus.Running, Now));
        runs[leased.Id].UpdatedAt.ShouldBe(Now.AddMinutes(-1));

        (await store.ClaimStateAsync(queued.Id, default)).ShouldBe(new ReviewRunClaimState
        {
            Status = ReviewRunStatus.Running, Stage = ReviewStage.Review, Round = 1, DryRun = false, ResumingPoll = false,
        });
        (await store.ClaimStateAsync(polling.Id, default)).ShouldBe(new ReviewRunClaimState
        {
            Status = ReviewRunStatus.Queued, Stage = ReviewStage.Review, Round = 3, DryRun = false, ResumingPoll = true,
        });
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    /// <summary>
    /// CARD-2309 V-2b: each of the three claim updates writes the claim id the executor minted for that claim over any earlier one, and a
    /// second claim inside the lease changes nothing (the first claim's id stays).
    /// </summary>
    [Test]
    [Arguments("claim")]
    [Arguments("queued")]
    [Arguments("reclaim")]
    public async Task C2309_each_claim_writes_its_claim_id(string path)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var staleBefore = Now.AddMinutes(-5);
        var run = path == "reclaim"
            ? Seed(db, 1, ReviewRunStatus.Running, Now.AddMinutes(-10), "head")
            : Seed(db, 1, ReviewRunStatus.Queued, Now.AddMinutes(-1), "head");
        var stale = Guid.NewGuid();
        run.ExecutorClaimId = stale;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewWorkflowExecutorStore(db);
        var claimId = Guid.NewGuid();

        Task<int> Claim(Guid id) => path switch
        {
            "claim" => store.ClaimAsync(run.Id, id, Now, staleBefore, default),
            "queued" => store.ClaimQueuedAsync(run.Id, id, Now, staleBefore, default),
            _ => store.ReclaimRunningAsync(run.Id, id, Now, staleBefore, default),
        };

        (await Claim(claimId)).ShouldBe(1);
        (await db.ReviewRuns.AsNoTracking().SingleAsync(r => r.Id == run.Id)).ExecutorClaimId.ShouldBe(claimId);

        (await Claim(Guid.NewGuid())).ShouldBe(0, "a claimed run is leased");
        (await db.ReviewRuns.AsNoTracking().SingleAsync(r => r.Id == run.Id)).ExecutorClaimId.ShouldBe(claimId);
    }

    /// <summary>
    /// CARD-2309 V-2b': only the latest claim holds the run. After a takeover the earlier claim no longer holds it, and a run whose claim
    /// column is null (never claimed by a fencing server) holds no claim.
    /// </summary>
    [Test]
    public async Task C2309_only_the_latest_claim_holds_the_run()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var run = Seed(db, 1, ReviewRunStatus.Queued, Now.AddMinutes(-1), "head");
        var unclaimed = Seed(db, 2, ReviewRunStatus.Running, Now, "head");
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewWorkflowExecutorStore(db);
        var walks = new ReviewWalkStore(db);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        (await store.ClaimAsync(run.Id, a, Now, Now.AddMinutes(-5), default)).ShouldBe(1);
        (await walks.HoldsClaimAsync(run.Id, a, default)).ShouldBeTrue();
        var later = Now.AddMinutes(10);
        (await store.ClaimAsync(run.Id, b, later, later.AddMinutes(-5), default)).ShouldBe(1, "the lease lapsed, so another executor takes it over");

        (await walks.HoldsClaimAsync(run.Id, b, default)).ShouldBeTrue();
        (await walks.HoldsClaimAsync(run.Id, a, default)).ShouldBeFalse("the earlier claim was taken over");
        (await walks.HoldsClaimAsync(unclaimed.Id, a, default)).ShouldBeFalse("a run with no stored claim holds none");
    }

    [Test]
    public async Task Claimable_runs_put_live_runs_before_eval_and_dry_runs_even_when_older_eval_runs_fill_a_pass()
    {
        // CARD-2524: an eval batch queued earlier never holds a live run back, nor pushes it out of a pass.
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var staleBefore = Now.AddMinutes(-5);
        var evals = new List<ReviewRun>();
        for (var i = 0; i < IReviewWorkflowExecutorStore.MaxRunsPerPass; i++)
        {
            var eval = Seed(db, 100 + i, ReviewRunStatus.Queued, Now.AddMinutes(-60 + i), "head");
            eval.DryRun = true;
            eval.EvalId = "eval-batch";
            evals.Add(eval);
        }

        var dry = Seed(db, 200, ReviewRunStatus.Queued, Now.AddMinutes(-90), "head");
        dry.DryRun = true;
        var live = Seed(db, 201, ReviewRunStatus.Queued, Now.AddMinutes(-1), "head");
        var lapsedLive = Seed(db, 202, ReviewRunStatus.Running, Now.AddMinutes(-10), "head");
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewWorkflowExecutorStore(db);

        var claimable = await store.ClaimableRunIdsAsync(staleBefore, default);

        claimable.Count.ShouldBe(IReviewWorkflowExecutorStore.MaxRunsPerPass);
        claimable.Take(3).ShouldBe([lapsedLive.Id, live.Id, dry.Id], "live runs first, each kind oldest update first");
        claimable.Skip(3).ShouldBe(evals.Take(IReviewWorkflowExecutorStore.MaxRunsPerPass - 3).Select(r => r.Id));
    }

    [Test]
    public async Task Failing_and_retiring_nodes_touch_only_their_run_and_iteration_and_capture_their_outbox_rows()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var run = Seed(db, 1, ReviewRunStatus.Running, Now, "head");
        var other = Seed(db, 2, ReviewRunStatus.Closed, Now, "head");
        var running = Node(run, "intake", 1, ReviewNodeKind.Code, ReviewNodeStatus.Running);
        var done = Node(run, "select", 2, ReviewNodeKind.Decision, ReviewNodeStatus.Succeeded);
        var child = Node(run, "review", 3, ReviewNodeKind.Agent, ReviewNodeStatus.Pending);
        child.ItemKey = "security";
        var nextIteration = Node(run, "intake", 4, ReviewNodeKind.Code, ReviewNodeStatus.Running);
        nextIteration.Iteration = 2;
        var otherRunning = Node(other, "intake", 1, ReviewNodeKind.Code, ReviewNodeStatus.Running);
        db.ReviewNodeExecutions.AddRange(running, done, child, nextIteration, otherRunning);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewWorkflowExecutorStore(db);
        var walk = new ReviewWalkKey(run, run.Iterations.Single());

        (await store.RetireNodesAsync(walk, advanced: true, "superseded by iteration 2", Now, emitEvents: true, default)).ShouldBe(2);
        db.ChangeTracker.Entries<ReviewOutboxEvent>().Count().ShouldBe(2, "one completed event per retired node");
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var nodes = await db.ReviewNodeExecutions.AsNoTracking().ToDictionaryAsync(n => n.Id);
        (nodes[running.Id].Status, nodes[running.Id].Outcome, nodes[running.Id].Summary).ShouldBe((ReviewNodeStatus.Skipped, null, "superseded by iteration 2"));
        (nodes[child.Id].Status, nodes[child.Id].Outcome).ShouldBe((ReviewNodeStatus.Skipped, ReviewNodeExecution.SupersededOutcome));
        nodes[done.Id].Status.ShouldBe(ReviewNodeStatus.Succeeded);
        nodes[nextIteration.Id].Status.ShouldBe(ReviewNodeStatus.Running);

        (await store.FailRunningNodesAsync(run.Id, "Executor error: boom", Now, emitEvents: false, default)).ShouldBe(1);
        db.ChangeTracker.Entries().ShouldBeEmpty();
        (await db.ReviewNodeExecutions.AsNoTracking().SingleAsync(n => n.Id == nextIteration.Id)).ShouldSatisfyAllConditions(
            n => n.Status.ShouldBe(ReviewNodeStatus.Failed), n => n.Summary.ShouldBe("Executor error: boom"), n => n.CompletedAt.ShouldBe(Now));
        (await db.ReviewNodeExecutions.AsNoTracking().SingleAsync(n => n.Id == otherRunning.Id)).Status.ShouldBe(ReviewNodeStatus.Running);
        (await db.ReviewOutboxEvents.AsNoTracking().CountAsync()).ShouldBe(2);

        store.EnqueueOutbox(run.Id, "review.run.status_changed", new { status = "Running" });
        store.EnqueueOutbox(run.Id, "review.run.status_changed", new { status = "Running" });
        db.ChangeTracker.Entries<ReviewOutboxEvent>().Count().ShouldBe(1, "an identical pending event is not added twice");
        db.ChangeTracker.Clear();

        var open = await store.TrackedOpenRunAsync(run.Id, default);
        db.Entry(open!).State.ShouldBe(EntityState.Unchanged);
        (await store.TrackedOpenRunAsync(other.Id, default)).ShouldBeNull("a closed run is not failed");
    }

    /// <summary>
    /// GitHub #328: an interrupted walk puts its iteration's running top-level node back to Pending (start, end and outcome cleared, the
    /// summary saying why) so the next walk runs it again; reviewer children, other iterations and other runs are untouched.
    /// </summary>
    [Test]
    public async Task C328_resuming_running_nodes_puts_only_this_iterations_top_level_node_back_to_pending()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var run = Seed(db, 1, ReviewRunStatus.Queued, Now, "head");
        var other = Seed(db, 2, ReviewRunStatus.Running, Now, "head");
        var running = Node(run, "conventions", 1, ReviewNodeKind.Code, ReviewNodeStatus.Running);
        running.Outcome = "partial";
        var done = Node(run, "fix-verify", 2, ReviewNodeKind.Code, ReviewNodeStatus.Succeeded);
        var child = Node(run, "review", 3, ReviewNodeKind.Agent, ReviewNodeStatus.Running);
        child.ItemKey = "security";
        var nextIteration = Node(run, "intake", 4, ReviewNodeKind.Code, ReviewNodeStatus.Running);
        nextIteration.Iteration = 2;
        var otherRunning = Node(other, "conventions", 1, ReviewNodeKind.Code, ReviewNodeStatus.Running);
        db.ReviewNodeExecutions.AddRange(running, done, child, nextIteration, otherRunning);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewWorkflowExecutorStore(db);

        (await store.ResumeRunningNodesAsync(new ReviewWalkKey(run, run.Iterations.Single()), "interrupted: the run became Queued", emitEvents: true, default))
            .ShouldBe(1);
        db.ChangeTracker.Entries<ReviewOutboxEvent>().ShouldBeEmpty("a pending node has no node event; it emits started again when it re-runs");
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var nodes = await db.ReviewNodeExecutions.AsNoTracking().ToDictionaryAsync(n => n.Id);
        nodes[running.Id].ShouldSatisfyAllConditions(
            n => n.Status.ShouldBe(ReviewNodeStatus.Pending), n => n.StartedAt.ShouldBeNull(), n => n.CompletedAt.ShouldBeNull(),
            n => n.Outcome.ShouldBeNull(), n => n.Summary.ShouldBe("interrupted: the run became Queued"));
        nodes[done.Id].Status.ShouldBe(ReviewNodeStatus.Succeeded);
        nodes[child.Id].Status.ShouldBe(ReviewNodeStatus.Running, "a reviewer child is left to its session");
        nodes[nextIteration.Id].Status.ShouldBe(ReviewNodeStatus.Running);
        nodes[otherRunning.Id].Status.ShouldBe(ReviewNodeStatus.Running);
    }

    [Test]
    public async Task Walk_reads_load_the_run_graph_progress_revision_and_findings()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var run = Seed(db, 1, ReviewRunStatus.Running, Now, "head");
        var other = Seed(db, 2, ReviewRunStatus.Running, Now, "head");
        db.ReviewNodeExecutions.Add(Node(run, "intake", 1, ReviewNodeKind.Code, ReviewNodeStatus.Succeeded));
        var revision = new ReviewWorkflowRevision { Id = Guid.NewGuid(), Name = "default", Hash = "abc", CreatedAt = Now };
        db.ReviewWorkflowRevisions.Add(revision);
        db.ReviewFindings.AddRange(Finding(run, "F1"), Finding(run, "F2"), Finding(other, "F1"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewWorkflowExecutorStore(db);

        (await store.PendingRevisionAsync(revision.Id, default)).ShouldBe(new ReviewPendingRevisionRow { Id = revision.Id, Name = "default", Hash = "abc" });
        (await store.PendingRevisionAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.FindingsAsync(run, default)).Select(f => f.Key).Order().ShouldBe(["F1", "F2"]);
        (await store.RunProgressAsync(new ReviewWalkKey(run, run.Iterations.Single()), default))
            .ShouldBe(new ReviewRunProgressRow { Status = ReviewRunStatus.Running, Latest = 1 });
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var loaded = await store.TrackedWalkRunAsync(run.Id, default);
        (loaded.Subject is not null, loaded.Iterations.Count, loaded.Nodes.Count).ShouldBe((true, 1, 1));
        db.Entry(loaded).State.ShouldBe(EntityState.Unchanged);
        store.AddIteration(new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 2, Trigger = "push", StartedAt = Now });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        (await store.RunProgressAsync(new ReviewWalkKey(run, run.Iterations.Single()), default)).Latest.ShouldBe(2);
        (await new ReviewCredentialSpendReader(db).SpentAsync("nobody", null, Now, default)).ShouldBe(0m);
    }

    private static ReviewRun Seed(AppDbContext db, int pr, ReviewRunStatus status, DateTime updatedAt, string? head)
    {
        var subject = Phase9ReviewSignInStoreTests.Subject(ReviewHost.GitHub, "org/executor", pr);
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject, Status = status, Stage = ReviewStage.Review,
            StartedAt = updatedAt, UpdatedAt = updatedAt, GitHubPrNumber = pr,
        };
        run.Iterations.Add(new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Trigger = "opened", StartedAt = updatedAt, HeadSha = head });
        db.ReviewRuns.Add(run);
        return run;
    }

    private static ReviewNodeExecution Node(ReviewRun run, string nodeId, int sequence, ReviewNodeKind kind, ReviewNodeStatus status) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, NodeId = nodeId, Iteration = 1, Sequence = sequence, Kind = kind, Status = status,
        StartedAt = Now.AddMinutes(sequence - 10),
    };

    private static ReviewFinding Finding(ReviewRun run, string key) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, Key = key, Title = "t", Body = "b", FilePath = "a.cs", Anchor = "a",
        Status = ReviewFindingStatus.Open, CreatedAt = Now, UpdatedAt = Now,
    };
}
