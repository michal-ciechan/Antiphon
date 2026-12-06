using System.Data.Common;
using System.Net;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Cache;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Review.ReviewCliProfileTests;

namespace Antiphon.Tests.Review;

public sealed partial class C2297CodexReviewerLedgerTests
{
    private const string FirstUsage = """{"input_tokens":17343,"cached_input_tokens":14208,"output_tokens":6}""";
    private const string SecondUsage = """{"input_tokens":1200,"cached_input_tokens":200,"output_tokens":60}""";
    private const string Gate = "cost-gate";
    private const string PaidNode = "paid-node";
    private const decimal StorageLimit = 999_999_999_999.999999m;

    [Test]
    public Task Shutdown_at_receipt_lock_resumes_with_both_charges_once() => ShutdownDuringReceiptAsync(atCommit: false);

    [Test]
    public Task Shutdown_at_receipt_commit_resumes_with_both_charges_once() => ShutdownDuringReceiptAsync(atCommit: true);

    private static Task ShutdownDuringReceiptAsync(bool atCommit) =>
        WithReceiptFixtureAsync(async (fixture, ct) =>
        {
            var id = await fixture.SeedAsync(ct, executor: true);
            (await fixture.Executor.RunPendingAsync(ct)).ShouldBe(1);
            await fixture.WaitForAttemptAsync(id, 1, ct);
            (await fixture.Executor.RunPendingAsync(ct)).ShouldBe(1);
            await fixture.WaitForAttemptAsync(id, 2, ct);
            await fixture.Db.ReviewRuns.Where(run => run.Id == id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(run => run.CostUsd, run => run.CostUsd + ConcurrentSpend), ct);

            using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(ct);
            fixture.OnCompletion = (_, _) =>
            {
                if (atCommit)
                    fixture.ReceiptCommit.BeforeCommit = shutdown.Cancel;
                else
                    fixture.ReceiptLock.BeforeLock = shutdown.Cancel;
                return Task.CompletedTask;
            };
            await Should.ThrowAsync<OperationCanceledException>(() => fixture.Executor.RunPendingAsync(shutdown.Token));
            shutdown.IsCancellationRequested.ShouldBeTrue(atCommit
                ? "shutdown must occur while committing the receipt"
                : "shutdown must occur while acquiring the receipt's write lock");
            var released = await fixture.ReadAsync(id, ct);
            (released.Status, released.Nodes.Single(node => node.NodeId == FanOut.Id).Status)
                .ShouldBe((ReviewRunStatus.Queued, ReviewNodeStatus.Pending), "the executor must run its recovery save");

            fixture.OnCompletion = null;
            (await fixture.Executor.RunPendingAsync(ct)).ShouldBe(1);
            var resumed = await fixture.ReadAsync(id, ct);
            (resumed.Status, Child(resumed).Status).ShouldBe((ReviewRunStatus.AtGate, ReviewNodeStatus.Succeeded));
            (Child(resumed).CostUsd, resumed.CostUsd).ShouldBe((RetrySpend, 0.045761m));
            (Child(released).Status, Child(released).CostUsd, released.CostUsd)
                .ShouldBe((ReviewNodeStatus.Succeeded, RetrySpend, 0.045761m), "the receipt was already durable at release");
            fixture.Cli.Requests.Count.ShouldBe(2);
        }, malformedFirst: true);

    [Test]
    public Task Concurrent_consumers_reserve_one_paid_retry_before_launch() =>
        WithReceiptFixtureAsync(async (fixture, ct) =>
        {
            var id = await fixture.SeedAsync(ct);
            (await fixture.PollAsync(id, ct)).Kind.ShouldBe(NodeResultKind.Polling);
            var firstHandle = await fixture.WaitForAttemptAsync(id, 1, ct);
            var bothRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readers = 0;
            fixture.OnCompletion = async (request, token) =>
            {
                request.Handle.ShouldBe(firstHandle);
                if (Interlocked.Increment(ref readers) == 2)
                    bothRead.SetResult();
                await bothRead.Task.WaitAsync(TimeSpan.FromSeconds(6), token);
            };

            await Task.WhenAll(fixture.PollAsync(id, ct), fixture.PollAsync(id, ct));
            readers.ShouldBe(2, "both database contexts must poll the same completed handle");
            fixture.RetryRequests.ShouldBe(1, "only the winning walker may ask the runner to launch a retry");
            var retryHandle = await fixture.WaitForAttemptAsync(id, 2, ct);
            retryHandle.ShouldNotBe(firstHandle);
            fixture.Cli.Requests.Count.ShouldBe(2, "only the accepted first receipt may launch a retry");
            fixture.RetryHandleAtLaunch.ShouldBe(retryHandle);
            fixture.FirstChargeAtLaunch.ShouldBe((0.013581m, 0.038581m));

            fixture.OnCompletion = null;
            (await fixture.PollAsync(id, ct)).Kind.ShouldBe(NodeResultKind.Succeeded);
            var settled = await fixture.ReadAsync(id, ct);
            (Child(settled).CostUsd, settled.CostUsd).ShouldBe((RetrySpend, 0.041761m));
        }, malformedFirst: true);

    [Test]
    public Task Superseded_unpriced_answer_cannot_fill_the_reviewer_cache() =>
        WithReceiptFixtureAsync(async (fixture, ct) =>
        {
            var id = await fixture.SeedAsync(ct);
            (await fixture.PollAsync(id, ct)).Kind.ShouldBe(NodeResultKind.Polling);
            await fixture.WaitForAttemptAsync(id, 1, ct);
            var before = Child(await fixture.ReadAsync(id, ct));
            var pending = ReviewWalk.Output<ReviewerOutput>(before).ShouldNotBeNull();
            var superseding = pending with { Handle = "cli:unpriced-replacement" };
            fixture.OnCompletion = (_, token) => fixture.Db.ReviewNodeExecutions.Where(node => node.Id == before.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(node => node.OutputJson, ReviewWalk.ToJson(superseding)), token);

            (await fixture.PollAsync(id, ct)).Kind.ShouldBe(NodeResultKind.Polling);
            StoredHandle(Child(await fixture.ReadAsync(id, ct)), 1).ShouldBe(superseding.Handle);
            fixture.OnCompletion = null;
            var matchingId = await fixture.SeedAsync(ct);
            (await fixture.PollAsync(matchingId, ct)).Kind.ShouldBe(NodeResultKind.Polling, "a superseded answer must miss on the next matching lookup");
            await fixture.WaitForAttemptAsync(matchingId, 1, ct);
            (await fixture.PollAsync(matchingId, ct)).Kind.ShouldBe(NodeResultKind.Succeeded);
            var accepted = Child(await fixture.ReadAsync(matchingId, ct));
            (accepted.CacheStatus, accepted.CostUsd, accepted.CostBasis).ShouldBe((ReviewModelCacheOutcome.Miss, 0m, "unpriced"));
        }, unpriced: true);

    [Test]
    public Task Paid_node_after_a_boundary_reviewer_reaches_the_gate() =>
        WithReceiptFixtureAsync(async (fixture, ct) =>
        {
            var id = await fixture.SeedAsync(ct, executor: true, paidNode: true);
            (await fixture.Executor.RunPendingAsync(ct)).ShouldBe(1);
            await fixture.WaitForAttemptAsync(id, 1, ct);
            (await fixture.Executor.RunPendingAsync(ct)).ShouldBe(1);

            var run = await fixture.ReadAsync(id, ct);
            Child(run).CostUsd.ShouldBe(999_999_999_999.974999m);
            fixture.Paid.Calls.ShouldBe(1);
            run.Status.ShouldBe(ReviewRunStatus.AtGate);
            var paid = run.Nodes.Single(node => node.NodeId == PaidNode);
            (paid.Status, paid.CostUsd).ShouldBe((ReviewNodeStatus.Succeeded, 0.000001m));
            run.CostUsd.ShouldBe(StorageLimit);
            paid.Warnings.ShouldNotBeNull().ShouldContain(ReviewCostClampWarning);
            fixture.Log.Warnings.ShouldContain(warning => warning.Contains(ReviewCostClampWarning, StringComparison.Ordinal));
            ReviewEvals.Score(Budget(StorageLimit), ReviewEvalArtifactReplay.Project(run, [], [], [], 0m))
                .Checks.ShouldHaveSingleItem().Passed.ShouldBeFalse();
        }, boundary: true);

    [Test]
    [Arguments("-0.000001")]
    [Arguments("NaN")]
    [Arguments("Infinity")]
    [Arguments("-Infinity")]
    public Task Invalid_provider_charge_preserves_prior_spend_and_budget_verdict(string charge) =>
        WithReceiptFixtureAsync(async (fixture, ct) =>
        {
            fixture.Paid.Charges = [charge];
            var id = await fixture.SeedAsync(ct, executor: true, paidNode: true);
            (await fixture.Executor.RunPendingAsync(ct)).ShouldBe(1);
            await fixture.WaitForAttemptAsync(id, 1, ct);
            (await fixture.Executor.RunPendingAsync(ct)).ShouldBe(1);
            await fixture.WaitForAttemptAsync(id, 2, ct);
            await fixture.Db.ReviewRuns.Where(run => run.Id == id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(run => run.CostUsd, run => run.CostUsd + ConcurrentSpend), ct);
            (await fixture.Executor.RunPendingAsync(ct)).ShouldBe(1);

            var run = await fixture.ReadAsync(id, ct);
            var paid = run.Nodes.Single(node => node.NodeId == PaidNode);
            run.Status.ShouldBe(ReviewRunStatus.AtGate);
            fixture.Paid.Calls.ShouldBe(1);
            run.CostUsd.ShouldBe(0.045761m, "an invalid provider charge cannot change previously recorded spend");
            ReviewEvals.Score(Budget(0.045760m), ReviewEvalArtifactReplay.Project(run, [], [], [], 0m))
                .Checks.ShouldHaveSingleItem().Passed.ShouldBeFalse();
            paid.CostUsd.ShouldBe(0m);
            paid.Warnings.ShouldNotBeNull().ShouldContain(InvalidChargeWarning);
            paid.Warnings.ShouldNotContain(ReviewCostClampWarning);
            fixture.Log.Warnings.ShouldContain(warning => warning.Contains(InvalidChargeWarning, StringComparison.Ordinal));
        }, malformedFirst: true);

    [Test]
    public Task Paid_prompt_fallback_caps_the_node_and_preserves_both_calls() =>
        WithReceiptFixtureAsync(async (fixture, ct) =>
        {
            fixture.Paid.Charges = ["500000000000", "500000000000"];
            var id = await fixture.SeedAsync(ct, executor: true, paidNode: true);
            (await fixture.Executor.RunPendingAsync(ct)).ShouldBe(1);
            await fixture.WaitForAttemptAsync(id, 1, ct);
            (await fixture.Executor.RunPendingAsync(ct)).ShouldBe(1);

            var run = await fixture.ReadAsync(id, ct);
            run.Status.ShouldBe(ReviewRunStatus.AtGate);
            var paid = run.Nodes.Single(node => node.NodeId == PaidNode);
            (paid.Status, paid.CostUsd, run.CostUsd).ShouldBe((ReviewNodeStatus.Succeeded, StorageLimit, StorageLimit));
            var attempts = ReviewWalk.Output<PromptOutput>(paid).ShouldNotBeNull().Attempts;
            attempts.Select(attempt => attempt.Outcome).ShouldBe(["SchemaFailure", "ok"]);
            attempts.Select(attempt => attempt.CostUsd).ShouldBe([500_000_000_000m, 500_000_000_000m]);
            paid.Warnings.ShouldNotBeNull().ShouldContain(NodeCostClampWarning);
            paid.Warnings.ShouldContain(ReviewCostClampWarning);
            fixture.Log.Warnings.ShouldContain(warning => warning.Contains(NodeCostClampWarning, StringComparison.Ordinal));
        });

    private static ReviewEvalCase Budget(decimal limit) => new() { Expect = new() { MaxCostUsd = limit } };

    private const string ReviewCostClampWarning = "Review run cost reached the storage limit; the total was capped.";
    private const string NodeCostClampWarning = "Review node cost reached the storage limit; the total was capped.";
    private const string InvalidChargeWarning = "Invalid review cost was ignored.";

    private static async Task WithReceiptFixtureAsync(Func<ReceiptFixture, CancellationToken, Task> test,
        bool malformedFirst = false, bool unpriced = false, bool boundary = false)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var root = Directory.CreateTempSubdirectory("antiphon-c2297-receipts-");
        try
        {
            await using var fixture = new ReceiptFixture(schema.ConnectionString, root.FullName, malformedFirst, unpriced, boundary);
            await test(fixture, deadline.Token);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class ReceiptFixture : IAsyncDisposable
    {
        private readonly DbContextOptions<AppDbContext> _dbOptions;
        private readonly CliReviewAgentRunner _runner;
        private readonly ServiceProvider _services;
        private readonly ScriptedPr _pr;
        private readonly HttpClient _completionHttp;
        private int _invocations;
        private int _retryRequests;

        public AppDbContext Db { get; }
        public CancelAtReceiptLock ReceiptLock { get; } = new();
        public CancelAtReceiptCommit ReceiptCommit { get; } = new();
        public RecordingCli Cli { get; }
        public PaidCompletion Paid { get; } = new();
        public ReviewTestLog Log { get; } = new();
        public int RetryRequests => _retryRequests;
        public ReviewWorkflowExecutor Executor => _services.GetRequiredService<ReviewWorkflowExecutor>();
        public Func<ReviewAgentRequest, CancellationToken, Task>? OnCompletion { get; set; }
        public string? RetryHandleAtLaunch { get; private set; }
        public (decimal Child, decimal Run) FirstChargeAtLaunch { get; private set; }

        public ReceiptFixture(string connectionString, string root, bool malformedFirst, bool unpriced, bool boundary)
        {
            _dbOptions = TestDbFixture.CreateDbContextOptions(connectionString, ReceiptLock, ReceiptCommit);
            Db = new AppDbContext(_dbOptions);
            var host = new ScriptedCodeHost();
            _pr = host.Open(57, "Fixture change", "fixture-author", new string('a', 40), new string('b', 40), [], "");
            var settings = CodexSettings(Model, unpriced ? "different-model" : Model,
                boundary ? "999999999999974999" : "0.40");
            Cli = new RecordingCli(request =>
            {
                var first = Interlocked.Increment(ref _invocations) == 1;
                var usage = boundary ? """{"input_tokens":1,"cached_input_tokens":1,"output_tokens":0}""" : first ? FirstUsage : SecondUsage;
                return Task.FromResult(ParseCodex(request, CodexAnswer(first && malformedFirst ? "invalid ABF response" : ValidAnswer, usage)));
            });
            _runner = new CliReviewAgentRunner(Cli, new RecordingCheckout(), settings,
                TimeProvider.System, NullLogger<CliReviewAgentRunner>.Instance, root);
            var decisions = Options.Create(new ReviewDecisionSettings());
            var completions = Options.Create(new ReviewCompletionSettings
            {
                Providers =
                {
                    ["scripted"] = new ReviewCompletionProvider
                    {
                        Dialect = ReviewCompletionDialects.OpenAiChat, Model = Model,
                        BaseUrl = "https://completion.example", ApiKey = "fixture", InputPricePerMillionUsd = 1m,
                    },
                },
                Chains = { [Chain] = [new ReviewDecisionChainEntry { Provider = "scripted" }, new ReviewDecisionChainEntry { Provider = "scripted" }] },
            });
            _completionHttp = new HttpClient(Paid);
            _services = new ServiceCollection()
                .AddLogging(logging => logging.AddProvider(Log))
                .AddScoped(_ => new AppDbContext(_dbOptions))
                .AddSingleton(TimeProvider.System)
                .AddSingleton<ICodeHost>(host)
                .AddSingleton<IEventBus, MockEventBus>()
                .AddSingleton<CodeHostRouter>()
                .AddSingleton<IReviewAgentRunner>(new ObservedRunner(this))
                .AddSingleton(settings)
                .AddSingleton(decisions)
                .AddSingleton(completions)
                .AddSingleton(Options.Create(new ReviewSettings()))
                .AddSingleton(Options.Create(new ReviewPolicySettings()))
                .AddSingleton(Options.Create(new ReviewExecutorSettings()))
                .AddSingleton<ReviewWorkflowService>()
                .AddSingleton<ReviewWorkflowExecutor>()
                .AddSingleton<ReviewExecutorSignal>()
                .AddSingleton(new CompletionChain([new OpenAiChatCompletionModel(_completionHttp, completions)], completions,
                    NullLogger<CompletionChain>.Instance))
                .AddSingleton(new ReviewModelCachePruneGate())
                .AddSingleton(Options.Create(new ReviewModelCacheSettings { Mode = ReviewModelCacheModes.Always }))
                .AddSingleton<IClaudeCliVersionProbe, CodexVersionProbe>()
                .AddScoped<IReviewModelCacheStore, EfReviewModelCacheStore>()
                .AddScoped<ReviewModelCache>()
                .Configure<ReviewCodeHostSettings>(settings => settings.ApplyDefaults())
                .BuildServiceProvider();
        }

        public async Task<Guid> SeedAsync(CancellationToken ct, bool executor = false, bool paidNode = false)
        {
            var id = await C2297CodexReviewerLedgerTests.SeedAsync(Db, _pr, ct);
            if (executor)
            {
                var gate = new WorkflowNode(Gate, ReviewNodeKind.Gate, null, null, new Dictionary<string, object?>());
                var paid = new WorkflowNode(PaidNode, ReviewNodeKind.Prompt, null, null,
                    new Dictionary<string, object?>
                    {
                        ["inputs"] = new[] { FanOut.Id },
                        ["chain"] = Chain,
                        ["outputSchema"] = new Dictionary<string, object?> { ["summary"] = "string" },
                        ["prompt"] = "Summarise this review.",
                    });
                var graph = Workflow with
                {
                    Nodes = paidNode ? [.. Workflow.Nodes, paid, gate] : [.. Workflow.Nodes, gate],
                    Edges = paidNode
                        ? [new(FanOut.Id, PaidNode, null, null, null, null), new(PaidNode, Gate, null, null, null, null)]
                        : [new(FanOut.Id, Gate, null, null, null, null)],
                };
                var revision = new ReviewWorkflowRevision
                {
                    Id = Guid.NewGuid(), Name = graph.Name, Hash = graph.Hash(), CreatedAt = DateTime.UtcNow,
                };
                revision.GraphJson = System.Text.Json.JsonSerializer.Serialize(
                    ReviewWorkflowService.ToDto(graph, revision.Id), ReviewWorkflowService.GraphJsonOptions);
                Db.ReviewWorkflowRevisions.Add(revision);
                var run = await Db.ReviewRuns.SingleAsync(run => run.Id == id, ct);
                run.WorkflowName = graph.Name;
                run.WorkflowHash = revision.Hash;
                run.WorkflowRevisionId = revision.Id;
                run.Status = ReviewRunStatus.Queued;
                await Db.SaveChangesAsync(ct);
            }

            return id;
        }

        public async Task<ReviewRun> ReadAsync(Guid id, CancellationToken ct)
        {
            await using var db = new AppDbContext(_dbOptions);
            return await Query(db).AsNoTracking().SingleAsync(run => run.Id == id, ct);
        }

        public async Task<string> WaitForAttemptAsync(Guid id, int attempt, CancellationToken ct)
        {
            var handle = Handle(Child(await ReadAsync(id, ct)), attempt);
            await _runner.Completion(handle).ShouldNotBeNull().WaitAsync(TimeSpan.FromSeconds(6), ct);
            return handle;
        }

        public async Task<NodeResult> PollAsync(Guid id, CancellationToken ct)
        {
            await using var scope = _services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<AppDbContext>();
            var run = await Query(db).AsTracking().SingleAsync(run => run.Id == id, ct);
            var walk = new ReviewWalk(services, db, run, run.Iterations.ShouldHaveSingleItem(), Workflow, TimeProvider.System);
            var cacheContext = new ReviewModelCacheContext(run.Id, dryRun: false, null);
            NodeResult result;
            using (ReviewModelCacheScope.Enter(cacheContext))
                result = await ReviewReviewSteps.FanOutAsync(walk, FanOut, walk.Latest(FanOut.Id).ShouldNotBeNull(), ct);
            await services.GetRequiredService<ReviewModelCache>().CommitAsync(cacheContext, ct);
            return result;
        }

        private static IQueryable<ReviewRun> Query(AppDbContext db) =>
            db.ReviewRuns.Include(run => run.Nodes).Include(run => run.Subject).Include(run => run.Iterations);

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            await _runner.DisposeAsync();
            await Db.DisposeAsync();
            _completionHttp.Dispose();
        }

        private sealed class ObservedRunner(ReceiptFixture fixture) : IReviewAgentRunner
        {
            public async Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct)
            {
                if (request.Attempt == 2 && Interlocked.Increment(ref fixture._retryRequests) == 1)
                {
                    var run = await fixture.ReadAsync(request.RunId, ct);
                    var child = Child(run);
                    fixture.RetryHandleAtLaunch = ReviewWalk.Output<ReviewerOutput>(child)?.Handle;
                    fixture.FirstChargeAtLaunch = (child.CostUsd, run.CostUsd);
                }
                var result = await fixture._runner.RunAsync(request, ct);
                if (result.Status == ReviewAgentStatus.Completed && fixture.OnCompletion is { } observe)
                    await observe(request, ct);
                return result;
            }
        }
    }

    private sealed class CancelAtReceiptLock : DbCommandInterceptor
    {
        public Action? BeforeLock { get; set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (BeforeLock is { } cancel && command.CommandText.Contains("FOR NO KEY UPDATE", StringComparison.Ordinal))
            {
                BeforeLock = null;
                cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class CancelAtReceiptCommit : DbTransactionInterceptor
    {
        public Action? BeforeCommit { get; set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            var cancel = BeforeCommit;
            BeforeCommit = null;
            cancel?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class PaidCompletion : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string[] Charges { get; set; } = ["0.000001"];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var charge = Charges[Calls++];
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Calls == Charges.Length
                    ? """{"choices":[{"message":{"content":"{\"summary\":\"Review finished.\"}"}}],"usage":{"prompt_tokens":1}}"""
                    : """{"choices":[{"message":{"content":"Wrong shape"}}],"usage":{"prompt_tokens":1}}"""),
            };
            response.Headers.TryAddWithoutValidation(OpenAiChatCompletionModel.CostHeader, charge).ShouldBeTrue();
            return Task.FromResult(response);
        }
    }
}
