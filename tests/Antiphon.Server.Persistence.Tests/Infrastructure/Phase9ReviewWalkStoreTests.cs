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
/// CARD-1729 Phase 9: <see cref="ReviewWalkStore"/>, the review walk's reads and writes, against PostgreSQL. Each read is
/// seeded with rows of the walk's run that pass and fail its filter and rows of another run; tracked reads leave their
/// rows tracked and the others leave the tracker empty.
/// </summary>
[Category("Integration")]
public sealed class Phase9ReviewWalkStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task C2638_a_walk_save_adds_its_cost_to_a_stopped_call_cost_committed_after_it_read_the_run()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var run = await LoadWalkThenStopReviewerAsync(db, options);

        run.CostUsd += 0.020m;
        var cost = await SaveWalkAsync(db, run);

        (await db.ReviewRuns.AsNoTracking().SingleAsync()).CostUsd.ShouldBe(0.03125m);
        run.CostUsd.ShouldBe(0.03125m);
        (await db.ReviewNodeExecutions.AsNoTracking().SingleAsync()).CostUsd.ShouldBe(0.00125m);
        cost.Original.ShouldBe(0.01125m, "before save the baseline must exclude the walk's own pending cost");
    }

    [Test]
    public async Task C2638_a_walk_save_with_no_cost_of_its_own_keeps_the_stopped_call_cost()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var run = await LoadWalkThenStopReviewerAsync(db, options);

        run.UpdatedAt = Now.AddMinutes(1);
        var cost = await SaveWalkAsync(db, run);

        var stored = await db.ReviewRuns.AsNoTracking().SingleAsync();
        stored.CostUsd.ShouldBe(0.01125m);
        run.CostUsd.ShouldBe(0.01125m);
        cost.Modified.ShouldBeFalse();
        stored.UpdatedAt.ShouldBe(Now.AddMinutes(1));
    }

    private static async Task<ReviewRun> LoadWalkThenStopReviewerAsync(AppDbContext walk, DbContextOptions<AppDbContext> options)
    {
        await using var stop = new AppDbContext(options);
        var (seed, _) = Seed(stop, "org/walk", 1, Now);
        seed.CostUsd = 0.010m;
        var execution = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = seed.Id, NodeId = "review", ItemKey = "group", Iteration = 1,
            Kind = ReviewNodeKind.Agent, Status = ReviewNodeStatus.Skipped, Outcome = ReviewNodeExecution.SupersededOutcome,
        };
        stop.ReviewNodeExecutions.Add(execution);
        await stop.SaveChangesAsync();

        var run = await walk.ReviewRuns.SingleAsync();
        await using var transaction = await stop.Database.BeginTransactionAsync();
        await ReviewWalkStore.LockRunWriteAsync(stop, run.Id, default);
        var usage = new ReviewAgentUsage("claude-cli", "fixture", ReviewTransport.OneShot, 100, 0, 0.00125m, "actual");
        await new ReviewServiceStore(stop).AddStoppedUsageAsync(run.Id, execution.Id, usage, captureOutbox: false, default);
        await transaction.CommitAsync();
        return run;
    }

    private static async Task<(decimal Original, bool Modified)> SaveWalkAsync(AppDbContext db, ReviewRun run)
    {
        var store = new ReviewWalkStore(db);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await store.LockRunWriteAsync(run.Id, default);
        await store.RebaseRunCostAsync(run, default);
        var cost = db.Entry(run).Property(r => r.CostUsd);
        var beforeSave = (cost.OriginalValue, cost.IsModified);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return beforeSave;
    }

    [Test]
    public async Task The_run_lock_status_and_current_iteration_reads_follow_the_committed_run()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (run, first) = Seed(db, "org/walk", 1, Now);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewWalkStore(db);

        await using (await db.Database.BeginTransactionAsync())
        {
            await store.LockRunWriteAsync(run.Id, default);
            (await store.ReviewerIterationCurrentAsync(run, first, default)).ShouldBeTrue();
            (await store.RunStatusAsync(run, default)).ShouldBe(ReviewRunStatus.Running);
        }

        db.ReviewIterations.Add(new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 2, Trigger = "push", StartedAt = Now });
        await db.SaveChangesAsync();
        (await store.ReviewerIterationCurrentAsync(run, first, default)).ShouldBeFalse();
        await db.ReviewRuns.Where(r => r.Id == run.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ReviewRunStatus.Closed));
        (await store.RunStatusAsync(run, default)).ShouldBe(ReviewRunStatus.Closed);
        (await store.ReviewerIterationCurrentAsync(run, new ReviewIteration { Iteration = 2 }, default)).ShouldBeFalse();
    }

    [Test]
    public async Task Finding_reads_filter_by_run_status_and_key_and_track_as_documented()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (run, iteration) = Seed(db, "org/walk", 1, Now);
        var (other, _) = Seed(db, "org/walk", 2, Now);
        var older = Finding(run, "F1", ReviewFindingStatus.Open, Now.AddMinutes(-2));
        var newer = Finding(run, "F2", ReviewFindingStatus.Open, Now.AddMinutes(-1));
        var conceded = Finding(run, "F3", ReviewFindingStatus.Dismissed, Now);
        conceded.Events.Add(Event(conceded, ReviewFindingAction.Dispute));
        var dismissed = Finding(run, "F4", ReviewFindingStatus.Dismissed, Now);
        dismissed.Events.Add(Event(dismissed, ReviewFindingAction.Dismiss));
        db.ReviewFindings.AddRange(newer, older, conceded, dismissed, Finding(other, "F1", ReviewFindingStatus.Open, Now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewWalkStore(db);
        var walk = new ReviewWalkKey(run, iteration);

        (await store.FindingsByKeyAsync(walk, ["F1", "F3", "F9"], default)).Keys.Order().ShouldBe(["F1", "F3"]);
        (await store.ConcededDisputesAsync(run, default)).ShouldBe(1);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var open = await store.TrackedOpenFindingsAsync(walk, [ReviewFindingStatus.Open], default);
        open.Select(f => f.Key).ShouldBe(["F1", "F2"]);
        open.All(f => db.Entry(f).State == EntityState.Unchanged).ShouldBeTrue();
        db.ChangeTracker.Clear();
        var openWithEvents = await store.TrackedOpenFindingsWithEventsAsync(walk, [ReviewFindingStatus.Dismissed], default);
        openWithEvents.Select(f => (f.Key, f.Events.Count)).ShouldBe([("F3", 1), ("F4", 1)], ignoreOrder: true);
        db.ChangeTracker.Clear();
        (await store.TrackedFindingsWithEventsAsync(walk, default)).Count.ShouldBe(4);
        (await store.TrackedFindingsAsync(run, default)).Select(f => f.Key).Order().ShouldBe(["F1", "F2", "F3", "F4"]);
        db.ChangeTracker.Entries<ReviewFinding>().Count().ShouldBe(4);
    }

    [Test]
    public async Task Gate_pack_ledger_and_template_reads_and_writes_touch_only_the_walks_rows()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (run, iteration) = Seed(db, "org/walk", 1, Now);
        var (other, _) = Seed(db, "org/walk", 2, Now);
        run.TemplateSnapshotJson = "old";
        db.ReviewGates.AddRange(
            Gate(run, "Approve", 1, ReviewQueueItemStatus.Unassigned, null, null),
            Gate(run, "Approve", 1, ReviewQueueItemStatus.Done, ReviewGateDecision.Approve, Now.AddMinutes(-5), "early"),
            Gate(run, "Approve", 1, ReviewQueueItemStatus.Done, ReviewGateDecision.Approve, Now, "late"),
            Gate(run, "Approve", 2, ReviewQueueItemStatus.Unassigned, null, null),
            Gate(other, "Approve", 1, ReviewQueueItemStatus.Unassigned, null, null));
        db.ReviewContextPacks.AddRange(Pack(run, 1, "g1"), Pack(run, 2, "g2"), Pack(other, 1, "g3"));
        db.ReviewPackLedgerEntries.AddRange(Ledger(run, 1, "a.cs", "diff", true), Ledger(run, 1, "b.cs", "diff", false),
            Ledger(run, 1, "c.cs", "related", true), Ledger(run, 2, "d.cs", "diff", true), Ledger(other, 1, "e.cs", "diff", true));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewWalkStore(db);
        var walk = new ReviewWalkKey(run, iteration);

        var execution = new ReviewNodeExecution { NodeId = "Approve", Iteration = 1 };
        (await store.ApprovingGateAsync(walk, execution, default))!.DecidedBy.ShouldBe("late");
        (await store.ContextPacksAsync(walk, default)).Keys.ShouldBe(["g1"]);
        (await store.DiffLedgerPathsAsync(walk, 1, default)).ShouldBe(["a.cs"]);
        (await store.TemplateSnapshotAsync(walk, default)).ShouldBe("old");
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var gate = await store.TrackedOpenGateAsync(walk, new ReviewWalkNodeKey("Approve"), default);
        gate!.Status.ShouldBe(ReviewQueueItemStatus.Unassigned);
        gate.Iteration.ShouldBe(1);
        db.Entry(gate).State.ShouldBe(EntityState.Unchanged);
        (await store.TrackedContextPacksAsync(walk, 2, default)).Select(p => p.GroupKey).ShouldBe(["g2"]);

        await store.DeletePackLedgerAsync(walk, 1, default);
        (await db.ReviewPackLedgerEntries.AsNoTracking().Select(l => l.Path).ToListAsync()).Order().ShouldBe(["d.cs", "e.cs"]);
        (await store.PinTemplateSnapshotAsync(walk, "stale", "new", default)).ShouldBe(0);
        (await store.PinTemplateSnapshotAsync(walk, "old", "new", default)).ShouldBe(1);
        (await store.TemplateSnapshotAsync(walk, default)).ShouldBe("new");
        (await store.TemplateSnapshotAsync(new ReviewWalkKey(other, iteration), default)).ShouldBeNull();
    }

    [Test]
    public async Task Earlier_reads_take_the_same_changes_earlier_non_dry_runs()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (current, iteration) = Seed(db, "org/walk", 1, Now);
        var (earlier, _) = Seed(db, "org/walk", 1, Now.AddHours(-1), current.Subject);
        var (dry, _) = Seed(db, "org/walk", 1, Now.AddMinutes(-30), current.Subject);
        dry.DryRun = true;
        var (later, _) = Seed(db, "org/walk", 1, Now.AddHours(1), current.Subject);
        earlier.Status = ReviewRunStatus.Approved;
        earlier.Categories = ["security"];
        db.ReviewNodeExecutions.AddRange(
            new ReviewNodeExecution { Id = Guid.NewGuid(), RunId = earlier.Id, NodeId = "Route", Iteration = 1, Kind = ReviewNodeKind.Code,
                Status = ReviewNodeStatus.Succeeded, Outcome = "clean", CompletedAt = Now.AddHours(-1) },
            new ReviewNodeExecution { Id = Guid.NewGuid(), RunId = earlier.Id, NodeId = "Intake", Iteration = 1, Kind = ReviewNodeKind.Code,
                Status = ReviewNodeStatus.Succeeded, CompletedAt = Now.AddHours(-1) });
        var finding = Finding(earlier, "F1", ReviewFindingStatus.Dismissed, Now.AddHours(-1));
        finding.FilePath = "src/a.cs";
        var first = Event(finding, ReviewFindingAction.Dispute);
        var last = Event(finding, ReviewFindingAction.Dismiss);
        last.CreatedAt = Now.AddMinutes(5);
        last.ReasonCategory = ReviewReasonCategory.FalsePositive;
        finding.Events.AddRange([first, last]);
        var other = Finding(earlier, "F2", ReviewFindingStatus.Open, Now.AddHours(-1));
        other.FilePath = "src/b.cs";
        var dryFinding = Finding(dry, "F1", ReviewFindingStatus.Open, Now);
        dryFinding.FilePath = "src/a.cs";
        var laterFinding = Finding(later, "F1", ReviewFindingStatus.Open, Now);
        laterFinding.FilePath = "src/a.cs";
        db.ReviewFindings.AddRange(finding, other, dryFinding, laterFinding);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewWalkStore(db);
        var walk = new ReviewWalkKey(current, iteration);

        var row = await store.EarlierRunAsync(walk, current.Subject, default);
        row.ShouldBe(new ReviewEarlierRunRow(earlier.Id, ReviewRunStatus.Approved, ["security"], null), new EarlierComparer());
        (await store.EarlierVerdictsAsync(row!, default)).ShouldBe([new ReviewEarlierVerdictRow("clean", ReviewNodeStatus.Succeeded)]);
        var findings = await store.EarlierFindingsAsync(walk, current.Subject, "src/a.cs", default);
        findings.ShouldBe([new ReviewEarlierFindingRow(1, null, "t", ReviewFindingStatus.Dismissed, null,
            new ReviewEarlierFindingAction(ReviewFindingAction.Dismiss, ReviewReasonCategory.FalsePositive))]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static (ReviewRun Run, ReviewIteration Iteration) Seed(AppDbContext db, string repo, int pr, DateTime startedAt, ReviewSubject? subject = null)
    {
        subject ??= Phase9ReviewSignInStoreTests.Subject(ReviewHost.GitHub, repo, pr);
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Running, Stage = ReviewStage.Review,
            StartedAt = startedAt, UpdatedAt = startedAt, GitHubPrNumber = pr,
        };
        var iteration = new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Trigger = "opened", StartedAt = startedAt };
        run.Iterations.Add(iteration);
        db.ReviewRuns.Add(run);
        return (run, iteration);
    }

    private static ReviewFinding Finding(ReviewRun run, string key, ReviewFindingStatus status, DateTime createdAt) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, Key = key, Title = "t", Body = "b", FilePath = "a.cs", Anchor = "a", Status = status,
        CreatedAt = createdAt, UpdatedAt = createdAt,
    };

    private static ReviewFindingEvent Event(ReviewFinding finding, ReviewFindingAction action) => new()
    {
        Id = Guid.NewGuid(), FindingId = finding.Id, Action = action, ActorLogin = "octocat", CreatedAt = Now,
    };

    private static ReviewGate Gate(ReviewRun run, string nodeId, int iteration, ReviewQueueItemStatus status, ReviewGateDecision? decision,
        DateTime? decidedAt, string? by = null) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, Kind = ReviewGateKind.ApprovalGate, NodeId = nodeId, Iteration = iteration, Status = status,
        OpenedAt = Now, Decision = decision, DecidedAt = decidedAt, DecidedBy = by,
    };

    private static ReviewContextPack Pack(ReviewRun run, int iteration, string group) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, Iteration = iteration, GroupKey = group, Hash = "h", PrefixHash = "p", Content = "c", CreatedAt = Now,
    };

    private static ReviewPackLedgerEntry Ledger(ReviewRun run, int iteration, string path, string source, bool included) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, Iteration = iteration, Path = path, Source = source, Reason = "r", Included = included,
    };

    private sealed class EarlierComparer : IEqualityComparer<ReviewEarlierRunRow?>
    {
        public bool Equals(ReviewEarlierRunRow? x, ReviewEarlierRunRow? y) =>
            x is not null && y is not null && x.Id == y.Id && x.Status == y.Status && x.Categories.SequenceEqual(y.Categories)
            && x.NeedsHumanApproval == y.NeedsHumanApproval;

        public int GetHashCode(ReviewEarlierRunRow? obj) => obj?.Id.GetHashCode() ?? 0;
    }
}
