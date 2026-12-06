using System.Security.Cryptography;
using System.Text;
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
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Review.ReviewCliProfileTests;

namespace Antiphon.Tests.Review;

[Category("Integration")]
public sealed partial class C2297CodexReviewerLedgerTests
{
    private const string Group = "correctness";
    private const string Reviewer = "reviewer";
    private const string Check = "SEED-0001";
    private const string Model = "gpt-6.2-sol";
    private const decimal PriorSpend = 0.025000m;
    private const decimal ConcurrentSpend = 0.004000m;
    private const decimal RetrySpend = 0.016761m;
    private const string Chain = "scripted-review-chain";
    private const string ValidAnswer = """
        @abf 1 review-findings/1.0
        === checks
        SEED-0001 pass
        === end
        """;

    private static readonly WorkflowNode FanOut = new("fan-out", ReviewNodeKind.FanOut, null, null,
        new Dictionary<string, object?> { ["node"] = Reviewer });
    private static readonly WorkflowDefinition Workflow = new("codex-ledger", 1, [],
        [
            new("groups", ReviewNodeKind.Code, ReviewWorkflowSteps.GroupChecks, null, new Dictionary<string, object?>()),
            new("packs", ReviewNodeKind.Code, ReviewWorkflowSteps.BuildPacks, null, new Dictionary<string, object?>()),
            FanOut,
            new(Reviewer, ReviewNodeKind.Agent, null, null, new Dictionary<string, object?>()),
        ], []);

    [Test]
    public async Task Codex_reviewer_retry_counts_each_completed_invocation_once()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var host = new ScriptedCodeHost();
        var pr = host.Open(57, "Fixture change", "fixture-author", new string('a', 40), new string('b', 40), [], "");
        var settings = CodexSettings(Model, Model);
        var firstReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocation = 0;
        var cli = new RecordingCli(async (request, stopping) =>
        {
            switch (Interlocked.Increment(ref invocation))
            {
                case 1:
                    await firstReady.Task.WaitAsync(stopping);
                    return ParseCodex(request, CodexAnswer("invalid ABF response",
                        """{"input_tokens":17343,"cached_input_tokens":14208,"output_tokens":6}"""));
                case 2:
                    await secondReady.Task.WaitAsync(stopping);
                    return ParseCodex(request, CodexAnswer(ValidAnswer, """{"input_tokens":1200,"cached_input_tokens":200,"output_tokens":60}"""));
                case 3:
                    return ParseCodex(request, CodexAnswer("invalid ABF response",
                        """{"input_tokens":17343,"cached_input_tokens":14208,"output_tokens":6}"""));
                case 4:
                    return ParseCodex(request, CodexAnswer(ValidAnswer, null));
                default:
                    throw new InvalidOperationException("Only the two direct retry pairs should launch CLI invocations.");
            }
        });
        var root = Directory.CreateTempSubdirectory("antiphon-c2297-ledger-");
        try
        {
            await using var runner = new CliReviewAgentRunner(cli, new RecordingCheckout(), settings,
                TimeProvider.System, NullLogger<CliReviewAgentRunner>.Instance, root.FullName);
            var observingRunner = new CompletionObserver(runner);
            await using var setup = new AppDbContext(options);
            var completions = Options.Create(new ReviewCompletionSettings
            {
                Providers = { ["scripted"] = new ReviewCompletionProvider { Dialect = "scripted-review", Model = Model } },
                Chains = { [Chain] = [new ReviewDecisionChainEntry { Provider = "scripted" }] },
            });
            var cache = new ReviewModelCache(new EfReviewModelCacheStore(setup),
                Options.Create(new ReviewModelCacheSettings { Mode = ReviewModelCacheModes.Always }),
                Options.Create(new ReviewDecisionSettings()), completions, settings, new CodexVersionProbe(),
                new ReviewModelCachePruneGate(), TimeProvider.System, NullLogger<ReviewModelCache>.Instance);
            await using var services = new ServiceCollection()
                .AddLogging()
                .AddSingleton<ICodeHost>(host)
                .AddSingleton<CodeHostRouter>()
                .AddSingleton<IReviewAgentRunner>(observingRunner)
                .AddSingleton(new CompletionChain([new ScriptedCompletion()], completions, NullLogger<CompletionChain>.Instance))
                .AddSingleton(cache)
                .AddSingleton(settings)
                .AddSingleton(Options.Create(new ReviewSettings()))
                .Configure<ReviewCodeHostSettings>(settings => settings.ApplyDefaults())
                .BuildServiceProvider();
            var id = await SeedAsync(setup, pr, ct);

            (await PollAsync()).Kind.ShouldBe(NodeResultKind.Polling);
            var pending = await ReadAsync();
            var pendingChild = Child(pending);
            var firstHandle = Handle(pendingChild, 1);
            (await PollAsync()).Kind.ShouldBe(NodeResultKind.Polling);
            var repolled = await ReadAsync();
            var repolledChild = Child(repolled);
            Handle(repolledChild, 1).ShouldBe(firstHandle);
            repolledChild.Id.ShouldBe(pendingChild.Id);
            (repolledChild.CostUsd, repolled.CostUsd).ShouldBe((0m, PriorSpend));
            firstReady.SetResult();
            await runner.Completion(firstHandle).ShouldNotBeNull().WaitAsync(TimeSpan.FromSeconds(6), ct);

            (await PollAsync()).Kind.ShouldBe(NodeResultKind.Polling);
            var retry = await ReadAsync();
            var retryChild = Child(retry);
            retryChild.Id.ShouldBe(pendingChild.Id);
            var secondHandle = Handle(retryChild, 2);
            secondHandle.ShouldNotBe(firstHandle);
            (retryChild.InputTokens, retryChild.OutputTokens).ShouldBe((17343L, 6L));
            (await PollAsync()).Kind.ShouldBe(NodeResultKind.Polling);
            var retryRepolled = await ReadAsync();
            Handle(Child(retryRepolled), 2).ShouldBe(secondHandle);

            // Two walkers have read the same pending attempt. An independent writer commits more
            // cost before either consumes that attempt. The first consumption must add to that value.
            await using var currentDb = new AppDbContext(options);
            await using var staleDb = new AppDbContext(options);
            var current = await LoadAsync(currentDb);
            var stale = await LoadAsync(staleDb);
            await setup.ReviewRuns.Where(run => run.Id == id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(run => run.CostUsd, run => run.CostUsd + ConcurrentSpend), ct);
            secondReady.SetResult();
            await runner.Completion(secondHandle).ShouldNotBeNull().WaitAsync(TimeSpan.FromSeconds(6), ct);

            // Retire the exact attempt after preflight and before its completed receipt is saved.
            var childRow = setup.ReviewNodeExecutions.Where(node => node.Id == retryChild.Id);
            var replaced = ReviewWalk.Output<ReviewerOutput>(retryChild).ShouldNotBeNull() with { Handle = "cli:superseding-attempt" };
            observingRunner.BeforeReceipt = () => childRow.ExecuteUpdateAsync(
                setters => setters.SetProperty(node => node.OutputJson, ReviewWalk.ToJson(replaced)), ct);
            (await PollAsync()).Kind.ShouldBe(NodeResultKind.Polling);
            var superseded = await ReadAsync();
            StoredHandle(Child(superseded), 2).ShouldBe(replaced.Handle);
            (Child(superseded).CostUsd, superseded.CostUsd).ShouldBe((0.013581m, 0.042581m));
            await RestorePendingAsync();

            var later = new ReviewIteration
            {
                Id = Guid.NewGuid(), RunId = id, Iteration = 2, Round = 1,
                HeadSha = pr.HeadSha, BaseSha = pr.BaseSha, StartedAt = DateTime.UtcNow,
            };
            observingRunner.BeforeReceipt = async () =>
            {
                setup.ReviewIterations.Add(later);
                await setup.SaveChangesAsync(ct);
            };
            (await PollAsync()).Kind.ShouldBe(NodeResultKind.Polling);
            await AssertReceiptWasNotSavedAsync();
            setup.ReviewIterations.Remove(later);
            await setup.SaveChangesAsync(ct);
            await RestorePendingAsync();

            var runRow = setup.ReviewRuns.Where(run => run.Id == id);
            observingRunner.BeforeReceipt = () => runRow.ExecuteUpdateAsync(
                setters => setters.SetProperty(run => run.Status, ReviewRunStatus.Closed), ct);
            (await PollAsync()).Kind.ShouldBe(NodeResultKind.Polling);
            await AssertReceiptWasNotSavedAsync();
            await runRow.ExecuteUpdateAsync(setters => setters.SetProperty(run => run.Status, ReviewRunStatus.Running), ct);
            await RestorePendingAsync();

            var failedSaveOptions = TestDbFixture.CreateDbContextOptions(schema.ConnectionString, new FailRunCostSave());
            await using (var failedDb = new AppDbContext(failedSaveOptions))
            {
                var beforeFailure = await LoadAsync(failedDb);
                var error = await Should.ThrowAsync<InvalidOperationException>(() => FanOutAsync(failedDb, beforeFailure));
                error.Message.ShouldBe(FailRunCostSave.Message);
            }
            await AssertReceiptWasNotSavedAsync();
            await RestorePendingAsync();

            var completed = await FanOutAsync(currentDb, current);
            completed.Kind.ShouldBe(NodeResultKind.Succeeded);
            completed.Usage.ShouldBeNull("the workflow executor must not add child spend through parent usage");

            var settled = await ReadAsync();
            var child = Child(settled);
            child.Id.ShouldBe(pendingChild.Id);
            child.Status.ShouldBe(ReviewNodeStatus.Succeeded);
            var output = ReviewWalk.Output<ReviewerOutput>(child).ShouldNotBeNull();
            output.Attempts.ShouldBe(2);
            output.Handle.ShouldBeNull();
            output.Checks.ShouldHaveSingleItem().CheckId.ShouldBe(Check);
            (child.CliName, child.Transport, child.Model).ShouldBe(("codex", (ReviewTransport?)ReviewTransport.OneShot, Model));
            (child.InputTokens, child.OutputTokens).ShouldBe((18543L, 66L));

            await FanOutAsync(staleDb, stale);
            (await PollAsync()).Kind.ShouldBe(NodeResultKind.Succeeded);
            var replayed = await ReadAsync();
            var replayedChild = Child(replayed);
            (replayedChild.Id, replayedChild.Status, replayedChild.OutputJson)
                .ShouldBe((child.Id, child.Status, child.OutputJson));
            (replayedChild.InputTokens, replayedChild.OutputTokens).ShouldBe((18543L, 66L));
            replayed.Nodes.Single(node => node.NodeId == FanOut.Id).CostUsd.ShouldBe(0m);
            cli.Requests.Select(request => request.Model).ShouldBe([Model, Model]);

            // Supply the later workflow's gate status so the real grader scores the persisted cost.
            await setup.ReviewRuns.Where(run => run.Id == id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(run => run.Status, ReviewRunStatus.AtGate), ct);
            var eval = ReviewEvals.Parse("host: GitHub\nrepo: acme/widgets\nprNumber: 57\nexpect:\n  maxCostUsd: 0.045760\n");
            var state = ReviewEvalArtifactReplay.Project(await ReadAsync(), [], [], [], 0m);
            var score = ReviewEvals.Score(eval, state);
            score.State.ShouldBe("scored");
            var check = score.Checks.ShouldHaveSingleItem();
            check.Expectation.ShouldStartWith("cost at most");

            // First receipt $0.013581. Second receipt $0.002500 + $0.000080 + $0.000600 = $0.003180.
            retryChild.ShouldSatisfyAllConditions(
                node => node.CostUsd.ShouldBe(0.013581m, "the completed malformed answer is billed before its retry finishes"),
                _ => retry.CostUsd.ShouldBe(0.038581m, "the first receipt is persisted with the pending retry"),
                _ => retryRepolled.CostUsd.ShouldBe(retry.CostUsd, "pending polls have no charge"),
                _ => child.CostUsd.ShouldBe(RetrySpend, "two completed invocations appear once in the persisted reviewer ledger"),
                _ => child.CostBasis.ShouldBe("api-equivalent"),
                _ => settled.CostUsd.ShouldBe(0.045761m, "sum both receipts and preserve prior and concurrent spend"),
                _ => replayedChild.CostUsd.ShouldBe(child.CostUsd, "a stale and a fresh replay cannot bill the receipt again"),
                _ => replayed.CostUsd.ShouldBe(settled.CostUsd, "replaying the child cannot increment the run"),
                _ => score.CostUsd.ShouldBe(0.045761m, "eval projects the stored run cost"),
                _ => check.Passed.ShouldBeFalse("the stored cost is one microdollar above maxCostUsd"));

            id = await SeedAsync(setup, pr, ct);
            (await PollAsync()).Kind.ShouldBe(NodeResultKind.Succeeded);
            var cached = await ReadAsync();
            var cachedChild = Child(cached);
            (cachedChild.CacheStatus, cachedChild.CacheSavedUsd).ShouldBe((ReviewModelCacheOutcome.Hit, 0.003180m));
            (cachedChild.CostUsd, cachedChild.CostBasis, cached.CostUsd).ShouldBe((0m, "api-equivalent", PriorSpend));
            cli.Requests.Count.ShouldBe(2);

            id = await SeedAsync(setup, pr, ct, new ReviewModelRoute("chain", Chain, "check"));
            (await PollAsync()).Kind.ShouldBe(NodeResultKind.Succeeded);
            var chainRun = await ReadAsync();
            Child(chainRun).CostUsd.ShouldBe(ScriptedCompletion.CostUsd);
            chainRun.CostUsd.ShouldBe(PriorSpend, "completion chain charges stay outside the direct CLI ledger");

            var mixedPr = host.Open(58, "Mixed pricing fixture", "fixture-author", pr.BaseSha, pr.HeadSha, [], "");
            id = await SeedAsync(setup, mixedPr, ct);
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                (await PollAsync()).Kind.ShouldBe(NodeResultKind.Polling);
                var handle = Handle(Child(await ReadAsync()), attempt);
                await runner.Completion(handle).ShouldNotBeNull().WaitAsync(TimeSpan.FromSeconds(6), ct);
            }
            (await PollAsync()).Kind.ShouldBe(NodeResultKind.Succeeded);
            var mixed = await ReadAsync();
            (Child(mixed).CostUsd, Child(mixed).CostBasis, mixed.CostUsd).ShouldBe((0.013581m, "api-equivalent", 0.038581m));
            cli.Requests.Count.ShouldBe(4);

            Task RestorePendingAsync() => childRow.ExecuteUpdateAsync(setters => setters
                .SetProperty(node => node.Status, ReviewNodeStatus.Waiting)
                .SetProperty(node => node.OutputJson, retryChild.OutputJson), ct);

            async Task AssertReceiptWasNotSavedAsync()
            {
                var run = await ReadAsync();
                var stored = Child(run);
                (stored.OutputJson, stored.InputTokens, stored.OutputTokens, stored.CostUsd, run.CostUsd)
                    .ShouldBe((retryChild.OutputJson, 17343L, 6L, 0.013581m, 0.042581m));
            }

            async Task<ReviewRun> ReadAsync()
            {
                await using var db = new AppDbContext(options);
                return await LoadAsync(db, tracked: false);
            }

            Task<ReviewRun> LoadAsync(AppDbContext db, bool tracked = true)
            {
                var source = tracked ? db.ReviewRuns.AsTracking() : db.ReviewRuns.AsNoTracking();
                return source.Include(run => run.Subject).Include(run => run.Nodes).Include(run => run.Iterations)
                    .SingleAsync(run => run.Id == id, ct);
            }

            async Task<NodeResult> PollAsync()
            {
                await using var db = new AppDbContext(options);
                return await FanOutAsync(db, await LoadAsync(db));
            }

            async Task<NodeResult> FanOutAsync(AppDbContext db, ReviewRun run)
            {
                var walk = new ReviewWalk(services, db, run, run.Iterations.ShouldHaveSingleItem(), Workflow, TimeProvider.System);
                var context = new ReviewModelCacheContext(run.Id, dryRun: false, null);
                NodeResult result;
                using (ReviewModelCacheScope.Enter(context))
                    result = await ReviewReviewSteps.FanOutAsync(walk, FanOut, walk.Latest(FanOut.Id).ShouldNotBeNull(), ct);
                await cache.CommitAsync(context, ct);
                return result;
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static ReviewNodeExecution Child(ReviewRun run) =>
        run.Nodes.Where(node => node.NodeId == Reviewer && node.ItemKey == Group).ShouldHaveSingleItem();

    private static string Handle(ReviewNodeExecution child, int attempt)
    {
        child.Status.ShouldBe(ReviewNodeStatus.Waiting);
        return StoredHandle(child, attempt);
    }

    private static string StoredHandle(ReviewNodeExecution child, int attempt)
    {
        var output = ReviewWalk.Output<ReviewerOutput>(child).ShouldNotBeNull();
        output.Attempts.ShouldBe(attempt);
        return output.Handle.ShouldNotBeNull();
    }

    private static async Task<Guid> SeedAsync(AppDbContext db, ScriptedPr pr, CancellationToken ct, ReviewModelRoute? route = null)
    {
        var now = DateTime.UtcNow;
        var id = Guid.NewGuid();
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = pr.Number, Title = pr.Title,
            BaseRef = "main", BaseSha = pr.BaseSha, HeadRef = "fixture", HeadSha = pr.HeadSha, CreatedAt = now,
        };
        const string content = "## Selected check\nSEED-0001 Fixture check\n\n## Diff\n+ fixture change\n";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        db.ReviewRuns.Add(new ReviewRun
        {
            Id = id, Subject = subject, SubjectId = subject.Id, Status = ReviewRunStatus.Running,
            Stage = ReviewStage.Review, CliProfile = "codex", StartedAt = now, UpdatedAt = now, CostUsd = PriorSpend,
            Iterations = [new() { Id = Guid.NewGuid(), RunId = id, Iteration = 1, Round = 1,
                BaseSha = pr.BaseSha, HeadSha = pr.HeadSha, StartedAt = now }],
            Nodes =
            [
                SeedNode("groups", 1, ReviewNodeKind.Code, ReviewNodeStatus.Succeeded,
                    new GroupOutput([new(Group, [Check], false, "standard", 30) { Route = route }])),
                SeedNode("packs", 2, ReviewNodeKind.Code, ReviewNodeStatus.Succeeded,
                    new PacksOutput(hash, [new(Group, hash, 30)], 0, 0)),
                SeedNode(FanOut.Id, 3, FanOut.Kind, ReviewNodeStatus.Running),
            ],
        });
        db.ReviewContextPacks.Add(new ReviewContextPack
        {
            Id = Guid.NewGuid(), RunId = id, Iteration = 1, GroupKey = Group, Content = content,
            Hash = hash, PrefixHash = hash, TokenEstimate = 30, CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);
        return id;

        ReviewNodeExecution SeedNode(string nodeId, int sequence, ReviewNodeKind kind, ReviewNodeStatus status, object? output = null) =>
            new() { Id = Guid.NewGuid(), RunId = id, NodeId = nodeId, Iteration = 1, Sequence = sequence, Kind = kind,
                Status = status, StartedAt = now, OutputJson = output is null ? null : ReviewWalk.ToJson(output) };
    }

    private sealed class CompletionObserver(IReviewAgentRunner inner) : IReviewAgentRunner
    {
        public Func<Task>? BeforeReceipt { get; set; }

        public async Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct)
        {
            var result = await inner.RunAsync(request, ct);
            if (result.Status == ReviewAgentStatus.Completed && BeforeReceipt is { } beforeReceipt)
            {
                BeforeReceipt = null;
                await beforeReceipt();
            }
            return result;
        }
    }

    private sealed class FailRunCostSave : SaveChangesInterceptor
    {
        public const string Message = "fixture run cost write failed";

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<ReviewRun>().Any(entry => entry.Property(run => run.CostUsd).IsModified))
                throw new InvalidOperationException(Message);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class ScriptedCompletion : ICompletionModel
    {
        public const decimal CostUsd = 0.007m;

        public bool Serves(string dialect) => dialect == "scripted-review";

        public Task<CompletionResult> CompleteAsync(CompletionRequest request, CompletionOptions options, CancellationToken ct) =>
            Task.FromResult(new CompletionResult(ValidAnswer, new DecisionUsage(10, 5), CostUsd, "actual",
                new DecisionServedBy(options.ProviderId, nameof(ReviewTransport.OneShot), options.Model)));
    }

    private sealed class CodexVersionProbe : IClaudeCliVersionProbe
    {
        public Task<string?> VersionAsync(string? profile, CancellationToken ct) => Task.FromResult<string?>("0.172.0");
    }
}
