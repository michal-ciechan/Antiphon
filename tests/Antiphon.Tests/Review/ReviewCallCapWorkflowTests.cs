using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #164: a reviewer stopped at a per-call cap does not fail the run. The fan-out keeps the valid findings of its partial
/// output, marks the reviewer <c>capped</c> with the reason and the call's totals, warns on the fan-out, and the run goes on.
/// </summary>
[Category("Integration")]
public sealed class ReviewCallCapWorkflowTests
{
    private const string Repo = "acme/widgets";
    private const string Group = "security";
    private const string Chain = "fixture-chain";
    private const string FallbackTier = "deep";
    private const string EvalId = "0123456789ab";
    private const string EvalSuite = "caps";
    private const string EvalCase = "lease-review";
    private const string ChainCap = "security: MaxMinutes 1 reached";
    private const string ChainCapReason = "completion chain 'fixture-chain' gave no usable answer: capped: MaxMinutes 1 reached";

    private const string Answer = "@abf 1 review-findings/1.0\n=== finding F1\ncheck: SEED-0001\nseverity: major\n" +
        "confidence: 0.9\nfile: src/lease.cs\nanchor: Renew()\ntitle: Lease renewal races expiry\nbody: The renewal can run after expiry.\n" +
        "=== checks\nSEED-0001 finding F1\n=== end\n";

    [Test]
    public async Task A_capped_reviewer_keeps_its_partial_findings_is_marked_capped_and_warns_without_failing_the_run()
    {
        var ct = CancellationToken.None;
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var host = new ScriptedCodeHost();
        var pr = host.Open(58, "Lease fix", "fixture-author", new string('a', 40), new string('b', 40), [], "");
        var services = Services(schema.ConnectionString, host, TimeProvider.System);
        var cap = new ReviewCallCap("MaxTurns", "MaxTurns 100 reached") { Turns = 101, InputTokens = 2_100_000, CostUsd = 1.2m, Minutes = 8.8 };
        services.AddSingleton<IReviewAgentRunner>(new CappedRunner(cap));
        await using var provider = services.BuildServiceProvider();

        var runId = await RunAsync(provider, pr, ReviewerGroup(), dryRun: false, ct);

        await using var reader = provider.CreateAsyncScope();
        var db = reader.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = await db.ReviewRuns.AsNoTracking().Include(r => r.Nodes).Include(r => r.Iterations).SingleAsync(r => r.Id == runId, ct);
        run.Status.ShouldBe(ReviewRunStatus.AtGate, "a capped reviewer does not fail the run");

        var reviewer = run.Nodes.Single(n => n.NodeId == "reviewer" && n.ItemKey == Group);
        reviewer.Status.ShouldBe(ReviewNodeStatus.Succeeded);
        reviewer.Outcome.ShouldBe(ReviewNodeExecution.CappedOutcome);
        reviewer.Summary.ShouldNotBeNull().ShouldStartWith("capped (MaxTurns 100 reached): 1 findings kept from the partial output");
        reviewer.Warnings.ShouldNotBeNull().ShouldHaveSingleItem().ShouldContain("Reviewer security was capped: MaxTurns 100 reached (101 turns");
        var output = ReviewWalk.Output<ReviewerOutput>(reviewer).ShouldNotBeNull();
        output.Findings.ShouldHaveSingleItem().Title.ShouldBe("Lease renewal races expiry");
        output.Cap.ShouldBe(cap);
        ReviewService.ToDto(reviewer).Cap.ShouldBe(cap);

        var fanOut = run.Nodes.Single(n => n.NodeId == "review" && n.ItemKey == null);
        fanOut.Status.ShouldBe(ReviewNodeStatus.Succeeded);
        fanOut.Warnings.ShouldNotBeNull().ShouldContain(w => w.StartsWith("Reviewer security was capped: MaxTurns 100 reached", StringComparison.Ordinal));
        ReviewWalk.Output<FanOutOutput>(fanOut)!.Groups.ShouldHaveSingleItem().Capped.ShouldBe(cap.Describe());

        await AssertEvalCapAsync(provider, pr, runId, $"security: {cap.Describe()}", ct);
    }

    [Test]
    public async Task Eval_counts_one_chain_wall_time_stop_when_fallback_succeeds()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = watchdog.Token;
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var host = new ScriptedCodeHost();
        var pr = host.Open(58, "Lease fix", "fixture-author", new string('a', 40), new string('b', 40), [], "");
        var services = Services(schema.ConnectionString, host, clock);
        AddChain(services, clock, new DeadlineCompletionModel(clock));
        var fallback = new FallbackRunner();
        services.AddSingleton<IReviewAgentRunner>(fallback);
        await using var provider = services.BuildServiceProvider();

        var group = ReviewerGroup() with { Route = new("chain", Chain, ReviewModelRoute.CheckSource) { Fallback = FallbackTier } };
        var runId = await RunAsync(provider, pr, group, dryRun: true, ct);
        fallback.Invocations.ShouldBe(1);

        await using (var reader = provider.CreateAsyncScope())
        {
            var db = reader.ServiceProvider.GetRequiredService<AppDbContext>();
            var reviewer = await db.ReviewNodeExecutions.AsNoTracking()
                .SingleAsync(n => n.RunId == runId && n.NodeId == "reviewer" && n.ItemKey == Group, ct);
            reviewer.Status.ShouldBe(ReviewNodeStatus.Succeeded);
            reviewer.Outcome.ShouldNotBe(ReviewNodeExecution.CappedOutcome);
            reviewer.Provider.ShouldBe("fixture-reviewer");
            reviewer.InputTokens.ShouldBe(120L);
            reviewer.OutputTokens.ShouldBe(30L);
            reviewer.CostUsd.ShouldBe(0.04m);
            var output = ReviewWalk.Output<ReviewerOutput>(reviewer).ShouldNotBeNull();
            output.Cap.ShouldBeNull();
            output.Findings.ShouldHaveSingleItem().Title.ShouldBe("Lease renewal races expiry");
            var model = output.Model.ShouldNotBeNull();
            model.ChainFallback.ShouldBe("tier deep");
            model.ChainFallbackReason.ShouldBe(ChainCapReason);
        }

        await AssertEvalCapAsync(provider, pr, runId, ChainCap, ct);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Eval_preserves_the_persisted_chain_wall_time_stop_across_fallback_admission_retry(bool rateLimitOnReplay)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = watchdog.Token;
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var host = new ScriptedCodeHost();
        var pr = host.Open(58, "Lease fix", "fixture-author", new string('a', 40), new string('b', 40), [], "");
        var services = Services(schema.ConnectionString, host, clock);
        var completion = new DeadlineCompletionModel(clock, rateLimitOnReplay);
        AddChain(services, clock, completion, includePaidEntry: true);
        var fallback = new FallbackRunner(retryFirst: true);
        services.AddSingleton<IReviewAgentRunner>(fallback);
        var group = ReviewerGroup() with { Route = new("chain", Chain, ReviewModelRoute.CheckSource) { Fallback = FallbackTier } };

        Guid runId;
        await using (var firstPass = services.BuildServiceProvider())
            runId = await RunAsync(firstPass, pr, group, dryRun: true, ct);

        await using var resumed = services.BuildServiceProvider();
        var waiting = await ReadReviewerAsync(resumed, runId, ct);
        waiting.Status.ShouldBe(ReviewNodeStatus.Waiting);
        waiting.Summary.ShouldBe("reviewer creation waiting for workspace admission");
        waiting.InputTokens.ShouldBe(10L);
        waiting.OutputTokens.ShouldBe(5L);
        waiting.CostUsd.ShouldBe(0.001m);
        var recorded = ReviewWalk.Output<ReviewerOutput>(waiting).ShouldNotBeNull();
        recorded.Attempts.ShouldBe(1);
        recorded.Handle.ShouldBeNull();
        recorded.Model.ShouldNotBeNull().ChainFallbackReason.ShouldBe(ChainCapReason);
        fallback.Invocations.ShouldBe(1);
        completion.Invocations.ShouldBe(1);

        using (TestTiming.BeginPhase(TestPhaseKind.OurCode, "run"))
            (await resumed.GetRequiredService<ReviewWorkflowExecutor>().RunPendingAsync(ct)).ShouldBe(1);

        var finished = await ReadReviewerAsync(resumed, runId, ct);
        finished.Id.ShouldBe(waiting.Id);
        finished.Status.ShouldBe(ReviewNodeStatus.Succeeded);
        finished.Outcome.ShouldNotBe(ReviewNodeExecution.CappedOutcome);
        var output = ReviewWalk.Output<ReviewerOutput>(finished).ShouldNotBeNull();
        output.Findings.ShouldHaveSingleItem().Title.ShouldBe("Lease renewal races expiry");
        output.Attempts.ShouldBe(1);
        fallback.Invocations.ShouldBe(2);
        await AssertEvalCapAsync(resumed, pr, runId, ChainCap, ct);
        completion.Invocations.ShouldBe(1, "the recorded fallback skips the chain on the next pass");
        finished.Provider.ShouldBe("fixture-reviewer");
        finished.InputTokens.ShouldBe(130L);
        finished.OutputTokens.ShouldBe(35L);
        finished.CostUsd.ShouldBe(0.041m);
        var model = output.Model.ShouldNotBeNull();
        model.ChainFallback.ShouldBe("tier deep");
        model.ChainFallbackReason.ShouldBe(ChainCapReason);
        output.DecisionAnswers.ShouldNotBeNull().ShouldHaveSingleItem().Escalations.Last().Reason.ShouldBe("capped: MaxMinutes 1 reached");

        if (rateLimitOnReplay)
        {
            await using var rescoring = services.BuildServiceProvider();
            await AssertEvalCapAsync(rescoring, pr, runId, ChainCap, ct);
        }
    }

    private static void AddChain(ServiceCollection services, FakeTimeProvider clock, DeadlineCompletionModel model, bool includePaidEntry = false)
    {
        var completions = new ReviewCompletionSettings();
        completions.Providers["fixture"] = new() { Dialect = ReviewCompletionDialects.OpenAiChat, TimeoutSeconds = 120 };
        completions.Chains[Chain] = [new() { Provider = "fixture" }];
        if (includePaidEntry)
        {
            completions.Providers["fixture-paid"] = new() { Dialect = ReviewCompletionDialects.OpenAiChat, TimeoutSeconds = 120 };
            completions.Chains[Chain].Insert(0, new() { Provider = "fixture-paid" });
        }
        services.AddSingleton(new CompletionChain([model], Options.Create(completions),
            NullLogger<CompletionChain>.Instance, time: clock));
        var reviewers = new ReviewReviewerSettings();
        reviewers.Limits.Chains[Chain] = new() { MaxMinutes = 1 };
        services.AddSingleton(Options.Create(reviewers));
    }

    private static async Task<ReviewNodeExecution> ReadReviewerAsync(ServiceProvider provider, Guid runId, CancellationToken ct)
    {
        await using var reader = provider.CreateAsyncScope();
        var db = reader.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.ReviewNodeExecutions.AsNoTracking()
            .SingleAsync(n => n.RunId == runId && n.NodeId == "reviewer" && n.ItemKey == Group, ct);
    }

    private static ServiceCollection Services(string connectionString, ScriptedCodeHost host, TimeProvider clock)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(new ReviewTestLog()));
        services.AddScoped(_ => new AppDbContext(TestDbFixture.CreateDbContextOptions(connectionString)));
        services.AddScoped<IReviewStore, ReviewStore>();
        services.AddScoped<IReviewWalkStore, ReviewWalkStore>();
        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<IReviewWorkflowExecutorStore, ReviewWorkflowExecutorStore>();
        services.AddScoped<IReviewFindingSyncStore, ReviewFindingSyncStore>();
        services.AddSingleton<ICodeHost>(host);
        services.AddSingleton<IEventBus, MockEventBus>();
        services.AddSingleton(clock);
        services.AddSingleton<CodeHostRouter>();
        services.AddScoped<ReviewFindingSync>();
        services.AddSingleton<ReviewWorkflowExecutor>();
        services.AddSingleton<ReviewWorkflowService>();
        services.AddSingleton<IReviewTaskGateway, NoDelegationGateway>();
        services.AddSingleton<ReviewExecutorSignal>();
        services.AddSingleton(Options.Create(new ReviewExecutorSettings()));
        services.AddSingleton(Options.Create(new ReviewSettings()));
        services.AddSingleton(Options.Create(new ReviewPolicySettings()));
        services.Configure<ReviewCodeHostSettings>(settings => settings.ApplyDefaults());
        return services;
    }

    private static ReviewGroup ReviewerGroup() => new(Group, ["SEED-0001"], false, "deep", 20);

    private static async Task<Guid> RunAsync(ServiceProvider provider, ScriptedPr pr, ReviewGroup group, bool dryRun, CancellationToken ct)
    {
        Guid runId;
        using (TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "seed"))
        await using (var scope = provider.CreateAsyncScope())
            runId = await QueueAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), pr, group, dryRun, ct);

        using (TestTiming.BeginPhase(TestPhaseKind.OurCode, "run"))
            (await provider.GetRequiredService<ReviewWorkflowExecutor>().RunPendingAsync(ct)).ShouldBe(1);
        return runId;
    }

    private static async Task AssertEvalCapAsync(ServiceProvider provider, ScriptedPr pr, Guid runId, string expected, CancellationToken ct)
    {
        var root = Directory.CreateTempSubdirectory("antiphon-review-cap-");
        try
        {
            using (TestTiming.BeginPhase(TestPhaseKind.Filesystem, "prepare"))
            {
                var suite = root.CreateSubdirectory(EvalSuite);
                await File.WriteAllTextAsync(Path.Combine(suite.FullName, $"{EvalCase}.yaml"), $"""
                    host: GitHub
                    repo: {Repo}
                    prNumber: {pr.Number}
                    """, ct);
            }

            await using var reader = provider.CreateAsyncScope();
            var services = reader.ServiceProvider;
            var db = services.GetRequiredService<AppDbContext>();
            var settings = Options.Create(new ReviewSettings { EvalSuitesPath = root.FullName });
            var store = new ReviewStore(db);
            var scorer = new ReviewEvalService(new ReviewEvalScoreStore(db), null!, services.GetRequiredService<ReviewWorkflowService>(), new("tester", null, []),
                new ReviewReadScope(store, settings, services.GetRequiredService<CodeHostRouter>()), store, settings, evalStore: new ReviewEvalStore(db));
            ReviewEvalScore score;
            using (TestTiming.BeginPhase(TestPhaseKind.OurCode, "after"))
                score = await scorer.ScoreAsync(EvalId, null, ct);
            var scored = score.Cases.ShouldHaveSingleItem();
            scored.RunId.ShouldBe(runId);
            scored.State.ShouldBe("scored");
            scored.Passed.ShouldBeTrue();
            score.CappedCalls.ShouldBe(1);
            scored.Capped.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(expected);
        }
        finally
        {
            using var phase = TestTiming.BeginPhase(TestPhaseKind.FixtureTeardown, "cleanup");
            root.Delete(recursive: true);
        }
    }

    private static async Task<Guid> QueueAsync(AppDbContext db, ScriptedPr pr, ReviewGroup group, bool dryRun, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var revisionId = Guid.NewGuid();
        var workflow = new WorkflowDefinition("capped-reviewer-fixture", 1, [],
            [
                new("group", ReviewNodeKind.Code, ReviewWorkflowSteps.GroupChecks, null, new Dictionary<string, object?>()),
                new("packs", ReviewNodeKind.Code, ReviewWorkflowSteps.BuildPacks, null, new Dictionary<string, object?>()),
                new("review", ReviewNodeKind.FanOut, null, null, new Dictionary<string, object?>
                {
                    ["over"] = "groups", ["node"] = "reviewer", ["policy"] = "all",
                }),
                new("reviewer", ReviewNodeKind.Agent, null, null, new Dictionary<string, object?>
                {
                    ["role"] = "Reviewer", ["output"] = "review-findings/1",
                }),
                new("next", ReviewNodeKind.Gate, null, null, new Dictionary<string, object?>()),
            ],
            [
                new("group", "packs", null, null, null, null),
                new("packs", "review", null, null, null, null),
                new("review", "next", null, null, null, null),
            ]);
        db.ReviewWorkflowRevisions.Add(new ReviewWorkflowRevision
        {
            Id = revisionId, Name = workflow.Name, Hash = workflow.Hash(), CreatedAt = now,
            GraphJson = JsonSerializer.Serialize(ReviewWorkflowService.ToDto(workflow, revisionId), ReviewWorkflowService.GraphJsonOptions),
        });

        var id = Guid.NewGuid();
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = Repo, PrNumber = pr.Number, Title = pr.Title,
            BaseRef = "main", BaseSha = pr.BaseSha, HeadRef = "fixture", HeadSha = pr.HeadSha, CreatedAt = now,
        };
        const string pack = "## Diff\n+ lease\n\n## Checks\n### SEED-0001\nLook for races.\n";
        db.ReviewContextPacks.Add(new ReviewContextPack
        {
            Id = Guid.NewGuid(), RunId = id, Iteration = 1, GroupKey = Group, Hash = "pack-hash", PrefixHash = "prefix-hash", Content = pack,
            TokenEstimate = 20, CreatedAt = now,
        });
        db.ReviewRuns.Add(new ReviewRun
        {
            Id = id, SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Queued, Stage = ReviewStage.Review,
            WorkflowName = workflow.Name, WorkflowRevisionId = revisionId, WorkflowHash = workflow.Hash(), StartedAt = now, UpdatedAt = now,
            DryRun = dryRun, EvalId = EvalId, EvalSuite = EvalSuite, EvalCase = EvalCase, EvalRepeat = 1,
            Iterations = [new() { Id = Guid.NewGuid(), RunId = id, Iteration = 1, Round = 1, BaseSha = pr.BaseSha, HeadSha = pr.HeadSha,
                StartedAt = now, Trigger = ReviewEvals.Trigger(EvalId, EvalSuite, EvalCase) }],
            Nodes =
            [
                new() { Id = Guid.NewGuid(), RunId = id, Iteration = 1, Sequence = 1, NodeId = "group", Kind = ReviewNodeKind.Code,
                    Status = ReviewNodeStatus.Succeeded, CompletedAt = now,
                    OutputJson = JsonSerializer.Serialize(new GroupOutput([group]), ReviewWalk.Json) },
                new() { Id = Guid.NewGuid(), RunId = id, Iteration = 1, Sequence = 2, NodeId = "packs", Kind = ReviewNodeKind.Code,
                    Status = ReviewNodeStatus.Succeeded, CompletedAt = now,
                    OutputJson = JsonSerializer.Serialize(new PacksOutput("prefix-hash", [new PackRef(Group, "pack-hash", 20)], 0, 0), ReviewWalk.Json) },
            ],
        });
        await db.SaveChangesAsync(ct);
        return id;
    }

    /// <summary>A reviewer stopped at its cap: the partial answer and the cap, with the call's usage.</summary>
    private sealed class CappedRunner(ReviewCallCap cap) : IReviewAgentRunner
    {
        public Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct) =>
            Task.FromResult(ReviewAgentResult.Completed("Still reading the diff.\n\n" + Answer,
                new ReviewAgentUsage("claude-cli", "grok-4", ReviewTransport.OneShot, 2_100_000, 9_000, 1.2m, "actual")) with { Cap = cap });
    }

    private sealed class DeadlineCompletionModel(FakeTimeProvider clock, bool rateLimitOnReplay = false) : ICompletionModel
    {
        public int Invocations { get; private set; }

        public bool Serves(string dialect) => dialect == ReviewCompletionDialects.OpenAiChat;

        public Task<CompletionResult> CompleteAsync(CompletionRequest request, CompletionOptions options, CancellationToken ct)
        {
            if (options.ProviderId == "fixture-paid")
                return Task.FromResult(new CompletionResult("not a review-findings document", new DecisionUsage(10, 5), 0.001m, "actual",
                    new DecisionServedBy(options.ProviderId, "Http", "fixture-model")));

            if (++Invocations > 1 && rateLimitOnReplay)
                throw new CompletionProviderException(DecisionFailureKind.RateLimited, "fixture rate limit");

            clock.Advance(TimeSpan.FromSeconds(59));
            ct.IsCancellationRequested.ShouldBeFalse();
            clock.Advance(TimeSpan.FromSeconds(1));
            ct.IsCancellationRequested.ShouldBeTrue();
            return Task.FromCanceled<CompletionResult>(ct);
        }
    }

    private sealed class FallbackRunner(bool retryFirst = false) : IReviewAgentRunner
    {
        public int Invocations { get; private set; }

        public Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct)
        {
            Invocations++;
            request.Chain.ShouldBeNull();
            request.Tier.ShouldBe(FallbackTier);
            request.Attempt.ShouldBe(1);
            request.Handle.ShouldBeNull();
            ct.IsCancellationRequested.ShouldBeFalse();
            if (retryFirst && Invocations == 1)
                return Task.FromResult(ReviewAgentResult.Retry());

            return Task.FromResult(ReviewAgentResult.Completed(Answer,
                new ReviewAgentUsage("fixture-reviewer", "fixture-model", ReviewTransport.OneShot, 120, 30, 0.04m, "actual")));
        }
    }

    private sealed class NoDelegationGateway : IReviewTaskGateway
    {
        private static Exception Unexpected() => new InvalidOperationException("this workflow delegates no reviewer task");
        public Task EnsureHeadAsync(string repoPath, ReviewHost host, int? prNumber, string headSha, CancellationToken ct) => throw Unexpected();
        public Task<Guid> CreateAsync(CreateAgentTaskRequest request, Guid? projectId, string callerDirectory, CancellationToken ct) => throw Unexpected();
        public Task<ReviewTaskState?> ReadAsync(Guid taskId, CancellationToken ct) => throw Unexpected();
        public Task CancelAsync(Guid taskId, string reason, CancellationToken ct) => throw Unexpected();
    }
}
