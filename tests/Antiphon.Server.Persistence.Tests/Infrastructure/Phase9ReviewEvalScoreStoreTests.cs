using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: <see cref="ReviewEvalScoreStore"/>, the eval import, export and scoring reads, against PostgreSQL. Each
/// read is seeded with rows of the scored runs that pass and fail its filter and rows of another run; every read leaves the
/// tracker empty.
/// </summary>
[Category("Integration")]
public sealed class Phase9ReviewEvalScoreStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Import_export_and_template_reads_filter_by_run_iteration_and_status()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var run = Seed(db, 1, "eval:e1:core/first");
        var other = Seed(db, 2, "opened");
        run.DryRun = true;
        run.TemplateSnapshotJson = "{}";
        other.Iterations.Add(new ReviewIteration { Id = Guid.NewGuid(), RunId = other.Id, Iteration = 2, Trigger = "eval:e1:core/second", StartedAt = Now });
        var finding = Finding(run, "F1");
        finding.Flags = ["external"];
        db.ReviewFindings.AddRange(finding, Finding(other, "F1"));
        var warned = Node(run, "select", 1, ReviewNodeKind.Decision, ReviewNodeStatus.Succeeded);
        warned.Warnings = ["Review x template (eval, SHA-256 abc), used."];
        var failedWarned = Node(run, "verify", 2, ReviewNodeKind.Decision, ReviewNodeStatus.Failed);
        failedWarned.Warnings = ["ignored"];
        db.ReviewNodeExecutions.AddRange(warned, failedWarned, Node(run, "intake", 3, ReviewNodeKind.Code, ReviewNodeStatus.Succeeded));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewEvalScoreStore(db);

        var imported = await store.ImportRunAsync(new ReviewEvalRunRequest(run.Id), default);
        imported!.Subject.Repo.ShouldBe("org/eval");
        (await store.ImportRunAsync(new ReviewEvalRunRequest(Guid.NewGuid()), default)).ShouldBeNull();
        var row = (await store.ImportFindingsAsync(run, default)).ShouldHaveSingleItem();
        (row.FilePath, row.LineStart, row.Status, row.Flags.Single()).ShouldBe(("a.cs", 4, ReviewFindingStatus.Open, "external"));
        var exported = await store.ArtifactRunsAsync([run.Id], default);
        (exported.Keys.Single(), exported[run.Id].Subject is not null, exported[run.Id].Nodes.Count).ShouldBe((run.Id, true, 3));
        (await store.FirstIterationsAsync("eval:e1:", default)).ShouldBe([new ReviewEvalTriggerRow { RunId = run.Id, Trigger = "eval:e1:core/first" }]);
        (await store.TemplateRunsAsync([run.Id, other.Id], default)).ShouldBe([new ReviewEvalTemplateRunRow { Id = run.Id, TemplateSnapshotJson = "{}" }]);
        var warnings = (await store.SucceededWarningsAsync([run.Id, other.Id], default)).ShouldHaveSingleItem();
        (warnings.RunId, warnings.Warnings!.Single()).ShouldBe((run.Id, "Review x template (eval, SHA-256 abc), used."));
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    [Test]
    public async Task Scoring_reads_take_each_kind_of_execution_and_the_per_run_sums()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var run = Seed(db, 1, "opened");
        var other = Seed(db, 2, "opened");
        var outsider = Seed(db, 3, "opened");
        db.ReviewFindings.AddRange(Finding(run, "F1"), Finding(other, "F1"), Finding(outsider, "F1"));
        var decision = Node(run, "select", 1, ReviewNodeKind.Decision, ReviewNodeStatus.Succeeded, "{}");
        decision.CacheSavedUsd = 0.25m;
        decision.PromptCacheReadTokens = 100;
        decision.InputTokens = 10;
        decision.OutputTokens = 5;
        var failedDecision = Node(run, "categorise", 2, ReviewNodeKind.Decision, ReviewNodeStatus.Failed, "{}");
        failedDecision.CacheSavedUsd = 0.5m;
        failedDecision.PromptCacheWriteTokens = 7;
        var fanOut = Node(run, "review", 3, ReviewNodeKind.FanOut, ReviewNodeStatus.Succeeded, "{}");
        var child = Node(run, "review", 4, ReviewNodeKind.Agent, ReviewNodeStatus.Succeeded, "{}");
        child.ItemKey = "security";
        child.Outcome = ReviewNodeExecution.CappedOutcome;
        // GitHub #173 follow-up: the reviewer execution's split, which the A/B sums apart from the other nodes.
        child.InputTokens = 720;
        child.UncachedInputTokens = 20;
        child.PromptCacheWriteTokens = 300;
        child.PromptCacheReadTokens = 400;
        child.OutputTokens = 50;
        child.CostUsd = 0.12m;
        var pack = Node(run, "packs", 5, ReviewNodeKind.Code, ReviewNodeStatus.Succeeded, "{}");
        var unfinishedPack = Node(run, "packs", 6, ReviewNodeKind.Code, ReviewNodeStatus.Running, "{}");
        var otherDecision = Node(other, "select", 1, ReviewNodeKind.Decision, ReviewNodeStatus.Succeeded, "{}");
        db.ReviewNodeExecutions.AddRange(decision, failedDecision, fanOut, child, pack, unfinishedPack, otherDecision,
            Node(outsider, "select", 1, ReviewNodeKind.Decision, ReviewNodeStatus.Succeeded, "{}"));
        db.ReviewContextPacks.AddRange(Pack(run, "g1", 300), Pack(run, "g2", 200), Pack(outsider, "g1", 999));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewEvalScoreStore(db);
        List<Guid> runIds = [run.Id, other.Id];

        (await store.RunsAsync(runIds, default)).Keys.Order().ShouldBe(runIds.Order());
        (await store.FindingsAsync(runIds, default)).Count.ShouldBe(2);
        (await store.DecisionsAsync(runIds, default)).Select(n => n.Id).ShouldBe([decision.Id, otherDecision.Id], ignoreOrder: true);
        (await store.SavedAsync(runIds, default)).ShouldBe(new Dictionary<Guid, decimal> { [run.Id] = 0.75m });
        (await store.FanOutsAsync(runIds, default)).Select(n => n.Id).ShouldBe([fanOut.Id]);
        (await store.CappedAsync(runIds, default)).Select(n => n.Id).ShouldBe([child.Id]);
        (await store.EvidenceAsync(run.Id, ["packs", "verify"], default)).Select(n => n.Id).ShouldBe([pack.Id]);
        (await store.PackTokensAsync(runIds, default)).ShouldBe(new Dictionary<Guid, long> { [run.Id] = 500 });
        var tokens = await store.NodeTokensAsync(runIds, default);
        tokens[run.Id].ShouldBe(new ReviewEvalNodeTokensRow
        {
            RunId = run.Id, CacheRead = 500, CacheWrite = 307, Total = 785, ReviewerCalls = 1, ReviewerUncached = 20, ReviewerCacheWrite = 300,
            ReviewerCacheRead = 400, ReviewerOutput = 50, ReviewerCost = 0.12m,
        });
        tokens[other.Id].Total.ShouldBe(0);
        tokens.ContainsKey(outsider.Id).ShouldBeFalse();
        (await store.ContextReads.ForRunsAsync(runIds, default)).ShouldBeEmpty();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    /// <summary>
    /// GitHub #214: a case's cost is the run's over all its executions, the reviewer fan-out items included, not the run row's stored
    /// figure (which left them out); the pricing rows sum to it, an execution that cost something without a source as "unrecorded",
    /// and the eval list's run rows carry the same figure.
    /// </summary>
    [Test]
    public async Task Run_costs_pricing_and_eval_rows_count_every_execution_the_reviewer_items_included()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var run = Seed(db, 1, "opened");
        var empty = Seed(db, 2, "opened");
        var outsider = Seed(db, 3, "opened");
        (run.EvalId, run.EvalSuite, run.EvalCase, run.CostUsd) = ("e214", "core", "a", 0.26m);
        (empty.EvalId, empty.EvalSuite, empty.EvalCase) = ("e214", "core", "b");
        var categorise = Node(run, "categorise", 1, ReviewNodeKind.Decision, ReviewNodeStatus.Succeeded);
        categorise.CostUsd = 0.26m;
        var fanOut = Node(run, "review", 2, ReviewNodeKind.FanOut, ReviewNodeStatus.Succeeded);
        var reviewer = Node(run, "review", 3, ReviewNodeKind.Agent, ReviewNodeStatus.Succeeded);
        (reviewer.ItemKey, reviewer.CostUsd, reviewer.CostSource, reviewer.CostTable) = ("security", 2.29m, "price-table", "gateway");
        var hit = Node(run, "review", 4, ReviewNodeKind.Agent, ReviewNodeStatus.Succeeded);
        (hit.ItemKey, hit.CacheStatus, hit.CostSource) = ("data-loss", "hit", "cli");
        var outside = Node(outsider, "categorise", 1, ReviewNodeKind.Decision, ReviewNodeStatus.Succeeded);
        outside.CostUsd = 9m;
        db.ReviewNodeExecutions.AddRange(categorise, fanOut, reviewer, hit, outside);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewEvalScoreStore(db);
        List<Guid> runIds = [run.Id, empty.Id];

        (await store.RunCostsAsync(runIds, default)).ShouldBe(new Dictionary<Guid, decimal> { [run.Id] = 2.55m });
        var pricing = await store.PricingAsync(runIds, default);
        pricing.Select(p => (p.Source, p.Table, p.Calls, p.CostUsd)).ShouldBe(
            [("price-table", "gateway", 1, 2.29m), (ReviewEvalPricingRow.Unrecorded, null, 1, 0.26m)], ignoreOrder: true);
        pricing.Sum(p => p.CostUsd).ShouldBe(2.55m);
        var rows = await new ReviewEvalStore(db).EvalRunsAsync("e214", default);
        rows.Select(r => (r.Case, r.CostUsd)).ShouldBe([("a", 2.55m), ("b", 0m)]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static ReviewRun Seed(AppDbContext db, int pr, string trigger)
    {
        var subject = Phase9ReviewSignInStoreTests.Subject(ReviewHost.GitHub, "org/eval", pr);
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Closed, Stage = ReviewStage.Done,
            StartedAt = Now, UpdatedAt = Now, GitHubPrNumber = pr,
        };
        run.Iterations.Add(new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Trigger = trigger, StartedAt = Now });
        db.ReviewRuns.Add(run);
        return run;
    }

    private static ReviewNodeExecution Node(ReviewRun run, string nodeId, int sequence, ReviewNodeKind kind, ReviewNodeStatus status,
        string? output = null) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, NodeId = nodeId, Iteration = 1, Sequence = sequence, Kind = kind, Status = status,
        OutputJson = output, StartedAt = Now,
    };

    private static ReviewFinding Finding(ReviewRun run, string key) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, Key = key, Title = "t", Body = "b", FilePath = "a.cs", LineStart = 4, Anchor = "a",
        Status = ReviewFindingStatus.Open, CreatedAt = Now, UpdatedAt = Now,
    };

    private static ReviewContextPack Pack(ReviewRun run, string group, int tokens) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, GroupKey = group, Hash = group, PrefixHash = "p", Content = "c",
        TokenEstimate = tokens, CreatedAt = Now,
    };
}
