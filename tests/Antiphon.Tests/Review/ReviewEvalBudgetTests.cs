using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #94: suite spend ceiling and per-eval concurrency in one executor pass.</summary>
[Category("Unit")]
public sealed class ReviewEvalBudgetTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task C2183_Spend_at_the_ceiling_skips_the_next_case()
    {
        ReviewEvalBudget.Admit(1.5m, 1.0m).ShouldBe(ReviewEvalBudget.Skip);
        ReviewEvalBudget.Admit(1.0m, 1.0m).ShouldBe(ReviewEvalBudget.Skip);
        ReviewEvalBudget.CountsTowardSpend(ReviewRunStatus.Queued).ShouldBeFalse();
        ReviewEvalBudget.CountsTowardSpend(ReviewRunStatus.Running).ShouldBeFalse();
        ReviewEvalBudget.CountsTowardSpend(ReviewRunStatus.Closed).ShouldBeTrue();
        ReviewEvalBudget.CountsTowardSpend(ReviewRunStatus.SkippedBudget).ShouldBeTrue();

        var evalId = "evalceiling01";
        var queued = Guid.NewGuid();
        var running = Guid.NewGuid();
        var closed = Guid.NewGuid();
        var failed = Guid.NewGuid();
        var skippedRow = Guid.NewGuid();
        var sum = new BudgetFake(
            new CaseRun(queued, evalId, ReviewRunStatus.Queued, 9m),
            new CaseRun(running, evalId, ReviewRunStatus.Running, 8m),
            new CaseRun(closed, evalId, ReviewRunStatus.Closed, 1.0m),
            new CaseRun(failed, evalId, ReviewRunStatus.Failed, 0.25m),
            new CaseRun(skippedRow, evalId, ReviewRunStatus.SkippedBudget, 0m));
        (await sum.TerminalSpendAsync(evalId, CancellationToken.None)).ShouldBe(1.25m);

        var spent = Guid.NewGuid();
        var sibling = Guid.NewGuid();
        var atCeiling = new BudgetFake(
            new CaseRun(spent, evalId, ReviewRunStatus.Closed, 1.0m),
            new CaseRun(sibling, evalId, ReviewRunStatus.Queued, 0.25m));
        atCeiling.Candidates = [sibling];
        await Executor(atCeiling, new ReviewEvalBudgetSettings { MaxSuiteUsd = 1.0m }).RunPendingAsync(CancellationToken.None);
        atCeiling.Log.ShouldBe([$"spend {evalId}", $"skip {sibling}"]);

        var lost = Guid.NewGuid();
        var skipZero = new BudgetFake(
            new CaseRun(spent, evalId, ReviewRunStatus.Closed, 1.0m),
            new CaseRun(lost, evalId, ReviewRunStatus.Queued, 0m));
        skipZero.Candidates = [lost];
        skipZero.SkipReturnsZero = lost;
        await Executor(skipZero, new ReviewEvalBudgetSettings { MaxSuiteUsd = 1.0m }).RunPendingAsync(CancellationToken.None);
        skipZero.Log.ShouldBe([$"spend {evalId}", $"skip {lost}"]);

        var unclaimed = Guid.NewGuid();
        var claimZero = new BudgetFake(new CaseRun(unclaimed, evalId, ReviewRunStatus.Queued, 0m));
        claimZero.Candidates = [unclaimed];
        claimZero.ClaimReturnsZero = unclaimed;
        await Executor(claimZero, new ReviewEvalBudgetSettings { MaxSuiteUsd = 1.0m }).RunPendingAsync(CancellationToken.None);
        claimZero.Log.ShouldBe([$"spend {evalId}", $"claim {unclaimed}"]);

        var lapsed = Guid.NewGuid();
        var runningAtCeiling = new BudgetFake(
            new CaseRun(spent, evalId, ReviewRunStatus.Closed, 1.0m),
            new CaseRun(lapsed, evalId, ReviewRunStatus.Running, 0m));
        runningAtCeiling.Candidates = [lapsed];
        await Executor(runningAtCeiling, new ReviewEvalBudgetSettings { MaxSuiteUsd = 1.0m }).RunPendingAsync(CancellationToken.None);
        runningAtCeiling.Log.ShouldContain($"claim {lapsed}");
        runningAtCeiling.Log.ShouldContain($"walk {lapsed}");
        runningAtCeiling.Log.ShouldNotContain($"skip {lapsed}");

        var runner = Guid.NewGuid();
        var next = Guid.NewGuid();
        var secondPass = new BudgetFake(
            new CaseRun(runner, evalId, ReviewRunStatus.Queued, 0m),
            new CaseRun(next, evalId, ReviewRunStatus.Queued, 0m));
        secondPass.Candidates = [runner];
        var executor = Executor(secondPass, new ReviewEvalBudgetSettings { MaxConcurrent = 1, MaxSuiteUsd = 1.0m });
        await executor.RunPendingAsync(CancellationToken.None);
        secondPass.Row(runner).Status = ReviewRunStatus.Closed;
        secondPass.Row(runner).CostUsd = 1.0m;
        secondPass.Log.Clear();
        secondPass.Candidates = [next];
        await executor.RunPendingAsync(CancellationToken.None);
        secondPass.Log.ShouldContain($"skip {next}");
        secondPass.Log.ShouldNotContain($"claim {next}");

        var alreadyClosed = Guid.NewGuid();
        var stillQueued = Guid.NewGuid();
        var closedInList = new BudgetFake(
            new CaseRun(alreadyClosed, evalId, ReviewRunStatus.Closed, 1.0m),
            new CaseRun(stillQueued, evalId, ReviewRunStatus.Queued, 0m));
        closedInList.Candidates = [alreadyClosed, stillQueued];
        await Executor(closedInList, new ReviewEvalBudgetSettings { MaxSuiteUsd = 1.0m }).RunPendingAsync(CancellationToken.None);
        closedInList.Log.ShouldNotContain($"claim {alreadyClosed}");
        closedInList.Log.ShouldNotContain($"skip {alreadyClosed}");
        closedInList.Log.ShouldContain($"skip {stillQueued}");
        closedInList.SpendAmounts.ShouldContain(1.0m);
    }

    [Test]
    public async Task C2183_Spend_under_the_ceiling_walks()
    {
        ReviewEvalBudget.Admit(0.4m, 1.0m).ShouldBe(ReviewEvalBudget.Walk);
        ReviewEvalBudget.Admit(100m, null).ShouldBe(ReviewEvalBudget.Walk);

        var evalId = "evalunder0001";
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var store = new BudgetFake(
            new CaseRun(first, evalId, ReviewRunStatus.Queued, 0.4m),
            new CaseRun(second, evalId, ReviewRunStatus.Queued, 0.4m));
        store.Candidates = [first, second];
        await Executor(store, new ReviewEvalBudgetSettings { MaxConcurrent = 2, MaxSuiteUsd = 10m }).RunPendingAsync(CancellationToken.None);
        store.Log.Where(l => l.StartsWith("spend ", StringComparison.Ordinal) || l.StartsWith("claim ", StringComparison.Ordinal)).ShouldBe(
            [$"spend {evalId}", $"claim {first}", $"spend {evalId}", $"claim {second}"]);
        At(store.Log, $"claim {second}").ShouldBeLessThan(At(store.Log, $"walk {first}"));

        var defaults = new ReviewEvalBudgetSettings();
        defaults.MaxConcurrent.ShouldBe(1);
        defaults.MaxSuiteUsd.ShouldBeNull();

        new ReviewEvalBudgetSettings { MaxConcurrent = 0 }.Problems().ShouldContain(p => p.Contains("Review:Evals:MaxConcurrent", StringComparison.Ordinal));
        new ReviewEvalBudgetSettings { MaxConcurrent = 9 }.Problems().ShouldContain(p => p.Contains("Review:Evals:MaxConcurrent", StringComparison.Ordinal));
        new ReviewEvalBudgetSettings { MaxSuiteUsd = 0 }.Problems().ShouldContain(p => p.Contains("Review:Evals:MaxSuiteUsd", StringComparison.Ordinal));
        new ReviewEvalBudgetSettings { MaxSuiteUsd = -1 }.Problems().ShouldContain(p => p.Contains("Review:Evals:MaxSuiteUsd", StringComparison.Ordinal));
        new ReviewEvalBudgetSettings { MaxConcurrent = 1 }.Problems().ShouldBeEmpty();
        new ReviewEvalBudgetSettings { MaxConcurrent = 8 }.Problems().ShouldBeEmpty();
        new ReviewEvalBudgetSettings { MaxSuiteUsd = null }.Problems().ShouldBeEmpty();
    }

    [Test]
    public async Task C2183_Default_budget_walks_one_run_at_a_time()
    {
        var evalId = "evaldefault01";
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var legacy = new BudgetFake(
            new CaseRun(a, evalId, ReviewRunStatus.Queued, 0.2m),
            new CaseRun(b, evalId, ReviewRunStatus.Queued, 0.2m));
        legacy.Candidates = [a, b];
        await Executor(legacy, null).RunPendingAsync(CancellationToken.None);
        legacy.Log.ShouldNotContain(l => l.StartsWith("spend ", StringComparison.Ordinal));
        At(legacy.Log, $"walk {a}").ShouldBeLessThan(At(legacy.Log, $"claim {b}"));

        var one = Guid.NewGuid();
        var two = Guid.NewGuid();
        var three = Guid.NewGuid();
        var window = new BudgetFake(
            new CaseRun(one, evalId, ReviewRunStatus.Queued, 0m),
            new CaseRun(two, evalId, ReviewRunStatus.Queued, 0m),
            new CaseRun(three, evalId, ReviewRunStatus.Queued, 0m));
        window.Candidates = [one, two, three];
        await Executor(window, new ReviewEvalBudgetSettings { MaxConcurrent = 2 }).RunPendingAsync(CancellationToken.None);
        var firstWalk = At(window.Log, $"walk {one}");
        window.Log.Take(firstWalk).Count(l => l.StartsWith("claim ", StringComparison.Ordinal)).ShouldBe(2);
        At(window.Log, $"claim {three}").ShouldBeGreaterThan(firstWalk);

        var suiteA = "evalsuiteA001";
        var suiteB = "evalsuiteB001";
        var a1 = Guid.NewGuid();
        var a2 = Guid.NewGuid();
        var b1 = Guid.NewGuid();
        var split = new BudgetFake(
            new CaseRun(a1, suiteA, ReviewRunStatus.Queued, 0m),
            new CaseRun(a2, suiteA, ReviewRunStatus.Queued, 0m),
            new CaseRun(b1, suiteB, ReviewRunStatus.Queued, 0m));
        split.Candidates = [a1, a2, b1];
        await Executor(split, new ReviewEvalBudgetSettings { MaxConcurrent = 2 }).RunPendingAsync(CancellationToken.None);
        At(split.Log, $"walk {a2}").ShouldBeLessThan(At(split.Log, $"claim {b1}"));

        var none = Guid.NewGuid();
        var later = Guid.NewGuid();
        var hole = new BudgetFake(
            new CaseRun(a1, suiteA, ReviewRunStatus.Queued, 0m),
            new CaseRun(none, null, ReviewRunStatus.Queued, 0m),
            new CaseRun(later, suiteA, ReviewRunStatus.Queued, 0m));
        hole.Candidates = [a1, none, later];
        await Executor(hole, new ReviewEvalBudgetSettings { MaxConcurrent = 2 }).RunPendingAsync(CancellationToken.None);
        At(hole.Log, $"walk {a1}").ShouldBeLessThan(At(hole.Log, $"claim {none}"));
        At(hole.Log, $"walk {none}").ShouldBeLessThan(At(hole.Log, $"claim {later}"));
        hole.Log.Count(l => l.StartsWith("spend ", StringComparison.Ordinal)).ShouldBe(2);

        var guide = File.ReadAllText(Path.Combine(FindRepoRoot(), "docs/features/012-review-engine/getting-started.md"));
        guide.ShouldContain("POST /api/review-evals/suites/{suite}/import");
        guide.ShouldContain("list page does not start or import");
        guide.ShouldContain("passing eval is not required before activation");
        guide.ShouldNotContain("importing labelled outcomes from past runs");
    }

    private static int At(IReadOnlyList<string> log, string line)
    {
        var index = log.IndexOf(line);
        index.ShouldBeGreaterThanOrEqualTo(0, $"missing '{line}' in [{string.Join(" | ", log)}]");
        return index;
    }

    private static ReviewWorkflowExecutor Executor(BudgetFake store, ReviewEvalBudgetSettings? budget)
    {
        var services = new ServiceCollection();
        services.AddScoped<IReviewWorkflowExecutorStore>(_ => store);
        var provider = services.BuildServiceProvider();
        return new ReviewWorkflowExecutor(provider.GetRequiredService<IServiceScopeFactory>(), new ReviewExecutorSignal(),
            Options.Create(new ReviewExecutorSettings { LeaseSeconds = 300 }), new FakeTimeProvider(Now), NullLogger<ReviewWorkflowExecutor>.Instance,
            budget: budget is null ? null : Options.Create(budget));
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "Antiphon.sln")))
                return dir;
            dir = Path.GetDirectoryName(dir)!;
        }

        return Directory.GetCurrentDirectory();
    }

    private sealed class CaseRun(Guid id, string? evalId, ReviewRunStatus status, decimal costUsd)
    {
        public Guid Id { get; } = id;
        public string? EvalId { get; } = evalId;
        public ReviewRunStatus Status { get; set; } = status;
        public decimal CostUsd { get; set; } = costUsd;
    }

    private sealed class BudgetFake : IReviewWorkflowExecutorStore
    {
        private readonly Dictionary<Guid, CaseRun> _rows;

        public BudgetFake(params CaseRun[] runs) => _rows = runs.ToDictionary(r => r.Id);

        public List<string> Log { get; } = [];
        public List<decimal> SpendAmounts { get; } = [];
        public List<Guid> Candidates { get; set; } = [];
        public Guid? ClaimReturnsZero { get; set; }
        public Guid? SkipReturnsZero { get; set; }

        public CaseRun Row(Guid id) => _rows[id];

        public IReviewCredentialSpendReader CredentialSpend => throw new NotSupportedException();

        public Task<List<Guid>> ClaimableRunIdsAsync(DateTime staleBefore, CancellationToken ct) => Task.FromResult(Candidates.ToList());

        public Task<int> ClaimAsync(Guid runId, DateTime now, DateTime staleBefore, CancellationToken ct)
        {
            Log.Add($"claim {runId}");
            if (ClaimReturnsZero == runId)
                return Task.FromResult(0);
            if (_rows.TryGetValue(runId, out var row))
                row.Status = ReviewRunStatus.Running;
            return Task.FromResult(1);
        }

        public Task<int> ClaimQueuedAsync(Guid runId, DateTime now, DateTime staleBefore, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> ReclaimRunningAsync(Guid runId, DateTime now, DateTime staleBefore, CancellationToken ct) => throw new NotSupportedException();

        public Task<ReviewRunClaimState> ClaimStateAsync(Guid runId, CancellationToken ct) =>
            Task.FromResult(new ReviewRunClaimState { Status = _rows[runId].Status });

        public void EnqueueOutbox(Guid runId, string type, object data) => throw new NotSupportedException();

        public Task<int> FailRunningNodesAsync(Guid runId, string reason, DateTime now, bool emitEvents, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ReviewRun?> TrackedOpenRunAsync(Guid runId, CancellationToken ct) => throw new NotSupportedException();

        public Task<ReviewRun> TrackedWalkRunAsync(Guid runId, CancellationToken ct)
        {
            Log.Add($"walk {runId}");
            throw new InvalidOperationException("stop the walk");
        }

        public void AddIteration(ReviewIteration iteration) => throw new NotSupportedException();

        public Task<ReviewPendingRevisionRow?> PendingRevisionAsync(Guid pending, CancellationToken ct) => throw new NotSupportedException();

        public Task<ReviewRunProgressRow> RunProgressAsync(ReviewWalkKey walk, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RetireNodesAsync(ReviewWalkKey walk, bool advanced, string summary, DateTime now, bool emitEvents, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<List<ReviewFinding>> FindingsAsync(ReviewRun run, CancellationToken ct) => throw new NotSupportedException();

        public Task<string?> EvalIdAsync(Guid runId, CancellationToken ct) =>
            Task.FromResult(_rows.TryGetValue(runId, out var row) ? row.EvalId : null);

        public Task<decimal> TerminalSpendAsync(string evalId, CancellationToken ct)
        {
            var spent = _rows.Values.Where(r => r.EvalId == evalId && ReviewEvalBudget.CountsTowardSpend(r.Status)).Sum(r => r.CostUsd);
            Log.Add($"spend {evalId}");
            SpendAmounts.Add(spent);
            return Task.FromResult(spent);
        }

        public Task<int> SkipQueuedAsync(Guid runId, DateTime now, CancellationToken ct)
        {
            Log.Add($"skip {runId}");
            if (SkipReturnsZero == runId)
                return Task.FromResult(0);
            if (_rows.TryGetValue(runId, out var row) && row.Status == ReviewRunStatus.Queued)
            {
                row.Status = ReviewRunStatus.SkippedBudget;
                return Task.FromResult(1);
            }

            return Task.FromResult(0);
        }
    }
}
