using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Integration"), NotInParallel]
[ClassDataSource<ReviewApprovalPublicationTests.Factory>(Shared = SharedType.PerClass)]
public sealed partial class ReviewApprovalPublicationTests(ReviewApprovalPublicationTests.Factory factory)
{
    private const string Repo = "acme/approval";
    private const string Context = ReviewWalk.ApprovalStatusContext;
    private static readonly CodeHostRepositoryIdentity Identity = new(new Uri("https://github.example/api/v3/"), 2294);
    private static readonly ReviewPollingRepo Repository = new() { Repo = Repo };
    private static readonly string Base = new('f', 40);
    private ScriptedCodeHost Host => factory.Host;
    private FakeTimeProvider Clock => factory.Clock;
    private IServiceScopeFactory Scopes => factory.Services.GetRequiredService<IServiceScopeFactory>();
    private AsyncServiceScope Scope() => ReviewSystemViewer.CreateScope(Scopes, "lee");

    private sealed record Seed(Guid Id, int Number, ScriptedPr Pr, string Head)
    {
        public string Link => $"https://antiphon.test/base/reviews/{Id:D}";
        public CodeHostCommitStatus? Current(string? sha = null) => Pr.Status(Context, sha ?? Head);
        public CodeHostCommitStatus Withdrawal => new(Context, CodeHostStatusState.Pending, "Re-review requested by lee", Link);
    }

    private async Task<Seed> SeedAsync(CancellationToken ct, ReviewRunStatus status = ReviewRunStatus.Approved, string? sha = null,
        Seed? replacing = null, CodeHostRepositoryIdentity? repository = null)
    {
        await using var scope = Scope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        factory.Services.GetRequiredService<ReviewTriggerSnapshot>().Identify(Repository, Identity.Key);
        var key = (repository ?? Identity).Key;
        var number = replacing?.Number ?? ++factory.Number;
        var head = replacing?.Head ?? sha ?? number.ToString("x40");
        var pr = replacing?.Pr ?? Host.Open(number, "Approval", "author", Base, head, [], "");
        var now = Clock.GetUtcNow().UtcDateTime;
        var definition = factory.Definition;
        var hash = factory.Hash;
        var revision = await db.ReviewWorkflowRevisions.SingleOrDefaultAsync(r => r.Hash == hash, ct);
        if (revision is null)
        {
            revision = new ReviewWorkflowRevision
            {
                Id = Guid.NewGuid(), Name = definition.Name, Hash = hash, CreatedAt = now,
                GraphJson = JsonSerializer.Serialize(ReviewWorkflowService.ToDto(definition, null), ReviewWorkflowService.GraphJsonOptions),
            };
            db.Add(revision);
            await db.SaveChangesAsync(ct);
        }

        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = Repo, PrNumber = number, Title = "Approval",
            ProviderRepositoryKey = key, AuthorLogin = "author", BaseRef = "main", HeadRef = $"fix/pr-{number}",
            BaseSha = Base, HeadSha = head, CreatedAt = now,
        };
        var seed = new Seed(Guid.NewGuid(), number, pr, head);
        var held = status == ReviewRunStatus.AtGate;
        var run = new ReviewRun
        {
            Id = seed.Id, Subject = subject, SubjectId = subject.Id, Status = status, Stage = ReviewStage.HumanGate,
            WaitingOn = held ? ReviewWaitingOn.Humans : ReviewWaitingOn.Bot, Round = 3, BotOnlyRounds = held ? 3 : 0,
            GitHubRepositoryKey = key, GitHubPrNumber = number,
            WorkflowRevisionId = revision.Id, WorkflowHash = hash, WorkflowName = definition.Name,
            StartedAt = now, UpdatedAt = now, ExecutorClaimId = status == ReviewRunStatus.Running ? Guid.NewGuid() : null,
            Iterations = [new ReviewIteration
            {
                Id = Guid.NewGuid(), RunId = seed.Id, Iteration = 1, Round = 3, Trigger = "push", HeadSha = head, BaseSha = Base, StartedAt = now,
            }],
        };
        void Node(string name, ReviewNodeKind kind, string? outcome, bool waiting = false) => run.Nodes.Add(new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = seed.Id, NodeId = name, Kind = kind, Iteration = 1, Sequence = run.Nodes.Count + 1,
            Status = waiting ? ReviewNodeStatus.Waiting : ReviewNodeStatus.Succeeded, Outcome = outcome,
            StartedAt = now, CompletedAt = waiting ? null : now,
        });
        Node(ReviewIntake.NodeId, ReviewNodeKind.Code, null);
        if (held || status == ReviewRunStatus.Running)
        {
            Node("route", ReviewNodeKind.Code, held ? ReviewRoundsPolicy.RouteBotRoundLimit : "clean");
            var name = held ? "human-review" : "human-approve";
            Node(name, ReviewNodeKind.Gate, held ? null : "approve", held);
            run.Gates.Add(new ReviewGate
            {
                Id = Guid.NewGuid(), RunId = seed.Id, Kind = held ? ReviewGateKind.ReviewGate : ReviewGateKind.ApprovalGate,
                NodeId = name, Iteration = 1, OpenedAt = now, Status = held ? ReviewQueueItemStatus.Unassigned : ReviewQueueItemStatus.Done,
                DecidedAt = held ? null : now, Decision = held ? null : ReviewGateDecision.Approve, DecidedBy = held ? null : "kim",
            });
        }
        db.Add(run);
        await db.SaveChangesAsync(ct);
        if (status == ReviewRunStatus.Approved && replacing is null)
            pr.Statuses.Add((head, new(Context, CodeHostStatusState.Success, "Approved by kim", seed.Link)));
        return seed;
    }

    private async Task<ReviewWalk> WalkAsync(AsyncServiceScope scope, Seed seed, CancellationToken ct)
    {
        var services = scope.ServiceProvider;
        var run = await services.GetRequiredService<IReviewWorkflowExecutorStore>().TrackedWalkRunAsync(seed.Id, ct);
        var workflow = await services.GetRequiredService<ReviewWorkflowService>().LoadPinnedAsync(
            services.GetRequiredService<IReviewStore>(), run.WorkflowRevisionId, ct);
        return new ReviewWalk(services, services.GetRequiredService<IReviewWalkStore>(), services.GetRequiredService<IUnitOfWork>(),
            run, run.Iterations.MaxBy(i => i.Iteration)!, workflow, Clock) { ClaimId = run.ExecutorClaimId };
    }

    private async Task ServiceAsync(Func<ReviewService, Task> action)
    {
        await using var scope = Scope();
        await action(scope.ServiceProvider.GetRequiredService<ReviewService>());
    }

    private Task RoundAsync(Seed seed, CancellationToken ct) =>
        ServiceAsync(service => service.RequestRoundAsync(seed.Id, null, "lee", ct));

    private Task PushAsync(Seed seed, string head, CancellationToken ct)
    {
        seed.Pr.Push(head, [], "");
        return ServiceAsync(service => service.RefreshAsync(seed.Id, ct));
    }

    private async Task RecoverAsync(CancellationToken ct)
    {
        Clock.Advance(TimeSpan.FromMinutes(15));
        using var worker = new ReviewCodeHostWriteReconciler(Scopes, Options.Create(new ReviewKafkaEventSettings { Enabled = false }),
            Clock, NullLogger<ReviewCodeHostWriteReconciler>.Instance);
        await worker.RunPassAsync(ct);
    }

    [Test]
    public async Task C2294_Withdrawal(CancellationToken ct)
    {
        var seed = await SeedAsync(ct);
        Host.RefuseStatuses = true;
        try { await RoundAsync(seed, ct); }
        finally { Host.RefuseStatuses = false; }
        seed.Current()!.State.ShouldBe(CodeHostStatusState.Success);
        await RecoverAsync(ct);
        seed.Current().ShouldBe(seed.Withdrawal, "startup");
        await StartupAndTickAsync(ct);
        await WithdrawalCutsAsync(ct);
        await ReplacementIntakeAsync(ct);
    }

    private static async Task<bool> ApproveAsync(ReviewWalk walk, CancellationToken ct)
    {
        await ReviewDecideSteps.ApplyGateApprovalAsync(walk, walk.Run.Nodes.Single(n => n.NodeId == "human-approve"), ct);
        return await walk.SaveIfOpenAsync(ct);
    }

    private async Task WhilePostingAsync(Seed seed, CodeHostStatusState state, Func<Task> start, Func<Task> observe, CancellationToken ct)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Host.BeforeStatus = async (target, status, token) =>
        {
            if (target.PrNumber == seed.Number && status.Context == Context && status.State == state && entered.TrySetResult())
                await release.Task.WaitAsync(token);
        };
        var sending = start();
        try
        {
            if (await Task.WhenAny(entered.Task, sending).WaitAsync(ct) == sending)
            {
                await sending;
                throw new InvalidOperationException("Sender finished before reaching the adapter");
            }
            await observe();
        }
        finally
        {
            Host.BeforeStatus = null;
            release.TrySetResult();
            await sending;
        }
    }

    [Test]
    public async Task C2294_Supersession(CancellationToken ct)
    {
        var seed = await SeedAsync(ct, ReviewRunStatus.Running);
        await using var old = Scope();
        var walk = await WalkAsync(old, seed, ct);
        var b = new string('b', 40);
        await WhilePostingAsync(seed, CodeHostStatusState.Success, () => ApproveAsync(walk, ct), async () =>
        {
            await PushAsync(seed, b, ct);
            await PushAsync(seed, seed.Head, ct);
            await using var current = Scope();
            var next = await WalkAsync(current, seed, ct);
            next.Iteration.Iteration.ShouldBe(3);
            var execution = new ReviewNodeExecution
            {
                Id = Guid.NewGuid(), RunId = seed.Id, Iteration = 3, NodeId = "human-approve", Kind = ReviewNodeKind.Gate,
                Status = ReviewNodeStatus.Waiting, Sequence = next.Run.Nodes.Max(n => n.Sequence) + 1, StartedAt = next.Now(),
            };
            next.Run.Nodes.Add(execution);
            current.ServiceProvider.GetRequiredService<AppDbContext>().Add(execution);
            await ReviewDecideSteps.GateAsync(next, next.Workflow.Node(execution.NodeId)!, execution, ct);
            (await next.SaveIfOpenAsync(ct)).ShouldBeTrue();
            var decisions = await HistoryAsync(seed, ct);
            decisions.Last().Description.ShouldBe("Human approval: the workflow routes here", "gate-reason");
            decisions.Last().Delivery.ShouldBe(ReviewApprovalDelivery.PendingPublish);
            decisions.First().Delivery.ShouldBe(ReviewApprovalDelivery.Superseded);
        }, ct);
        seed.Current()!.State.ShouldBe(CodeHostStatusState.Pending, "drain");
        seed.Current(b)?.State.ShouldNotBe(CodeHostStatusState.Success);
        seed.Current().ShouldBe(new CodeHostCommitStatus(Context, CodeHostStatusState.Pending,
            "Human approval: the workflow routes here", seed.Link), "drain");
        await CheckSupersessionAsync(ct);
    }

    [Test]
    public async Task C2294_Contention(CancellationToken ct)
    {
        await ContentionAsync(close: true, ct);
        await ContentionAsync(close: false, ct);
        await DeadlineAsync(ct);
        await ContestedPromotionAsync(ct);
        await UnavailablePromotionAsync(interrupt: false, ct);
        await UnavailablePromotionAsync(interrupt: true, ct);
    }

    [Test]
    public async Task C2294_Command(CancellationToken ct)
    {
        var seed = await SeedAsync(ct);
        await CommandsAsync(seed, ct);
    }

    [Test]
    public async Task C2294_Recovery(CancellationToken ct)
    {
        var seed = await SeedAsync(ct);
        Host.BeforeStatus = (_, _, _) => throw new CodeHostException(CodeHostFailureKind.Unavailable, "transport");
        try { await RoundAsync(seed, ct); }
        finally { Host.BeforeStatus = null; }
        await RecoverAsync(ct);
        seed.Current().ShouldBe(seed.Withdrawal, "retry");
        await SelectionAsync(ct);
        await OverlapAsync(ct);
        await UncertaintyAsync(ct);
        await RetriesAsync(ct);
        await PagingAsync(ct);
        await CourtesyRestartAsync(ct);
        await WatchRecoveryAsync(waived: true, withdraw: false, ct);
        await InterruptedPromotionAttemptAsync(ct);
        await LivePromotionCorrectionAsync(ct);
    }

    [Test]
    public async Task C2294_Refusal(CancellationToken ct)
    {
        var seed = await SeedAsync(ct, ReviewRunStatus.Running);
        await using var scope = Scope();
        var walk = await WalkAsync(scope, seed, ct);
        await using var takeover = Scope();
        var store = takeover.ServiceProvider.GetRequiredService<IReviewWorkflowExecutorStore>();
        var now = Clock.GetUtcNow().UtcDateTime.AddHours(1);
        (await store.ClaimAsync(seed.Id, Guid.NewGuid(), now, now.AddMinutes(-1), ct)).ShouldBe(1);
        var lost = false;
        try { await ApproveAsync(walk, ct); }
        catch (ClaimLostException) { lost = true; }
        (await HistoryAsync(seed, ct)).ShouldBeEmpty("lost-claim");
        seed.Current().ShouldBeNull("lost-claim");
        (await ReadRunAsync(seed, ct)).Nodes.MaxBy(n => n.Sequence)!.OutputJson.ShouldBeNull();
        lost.ShouldBeTrue();
        await RequiredAsync(ct);
        await RequiredProducersAsync(ct);
        await InterruptedBotApprovalAsync(ct);
    }

    [Test]
    public async Task C2294_Targets(CancellationToken ct)
    {
        var seed = await SeedAsync(ct);
        var behind = new string('d', 40);
        seed.Pr.Push(behind, [], "");
        await ServiceAsync(service => service.RefreshAsync(seed.Id, null, ct, updateOnly: true));
        seed.Current(behind)!.State.ShouldBe(CodeHostStatusState.Pending);
        factory.Cut.Arm("review_trigger_override", rollback: false);
        await Should.ThrowAsync<Interrupted>(() => ServiceAsync(async service =>
            await factory.Services.GetRequiredService<ReviewPoller>().ChangePauseAsync(await service.GetRunAsync(seed.Id, ct),
                true, "editing", "lee", ct)));
        factory.Cut.Hits.ShouldBe(1);
        await RecoverAsync(ct);
        seed.Current(behind)!.Description.ShouldBe(ReviewPause.StatusDescription("lee"), "pause-owner");
        seed.Current()!.State.ShouldBe(CodeHostStatusState.Success);
        await TargetsAsync(seed, behind, ct);
        await BranchAsync(ct);
        await PromotionAsync(ct);
        await WatchAsync(ct);
        await WatchRecoveryAsync(waived: false, withdraw: false, ct);
        await WatchRecoveryAsync(waived: false, withdraw: true, ct);
    }

    private sealed class Interrupted : Exception;

    internal sealed class CutPoint : DbTransactionInterceptor
    {
        private string? _statement;
        private bool _rollback;
        private DbTransaction? _transaction;
        internal int Hits { get; private set; }
        internal bool FailAudit;
        internal bool FailRecovery;
        internal int RecoveryFaults;
        internal readonly List<int> SenderBackends = [];
        internal int AuditFaults;
        internal Func<Task>? AfterResult;
        internal bool ResultObserved;
        internal TaskCompletionSource? SenderWaiting;
        internal void Arm(string statement, bool rollback)
        {
            Hits = 0;
            _statement = statement;
            _rollback = rollback;
        }
        internal void Observe(DbCommand command)
        {
            if (_statement is null || command.Transaction is null || !command.CommandText.Contains(_statement, StringComparison.Ordinal)
                || command.CommandText.StartsWith("SELECT", StringComparison.Ordinal))
                return;
            _statement = null;
            _transaction = command.Transaction;
        }
        private void Interrupt(DbTransaction transaction, bool rollback)
        {
            if (_rollback == rollback && ReferenceEquals(transaction, _transaction))
            {
                _transaction = null;
                Hits++;
                throw new Interrupted();
            }
        }
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Interrupt(transaction, true);
            return new(result);
        }
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            Interrupt(transaction, false);
            return Task.CompletedTask;
        }
    }

    private sealed class Commands(CutPoint cut) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData data,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("pg_try_advisory_xact_lock")
                && command.Parameters.Cast<DbParameter>().Any(p => p.Value is string key && key.StartsWith("review-approval:")))
                cut.SenderBackends.Add(((NpgsqlConnection)command.Connection!).ProcessID);
            if (cut.FailRecovery && command.CommandText.Contains("FROM \"ReviewApprovalIntents\""))
            {
                cut.RecoveryFaults++;
                throw new Interrupted();
            }
            if (cut.FailAudit && command.CommandText.Contains("SELECT intent.*"))
            {
                cut.AuditFaults++;
                throw new Interrupted();
            }
            return new(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (cut.SenderWaiting is { } waiting && command.CommandText.Contains("pg_advisory_xact_lock(")
                && command.Parameters.Cast<DbParameter>().Any(p => p.Value is string key && key.StartsWith("review-approval:")))
                waiting.TrySetResult();
            return new(result);
        }

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            cut.Observe(command);
            if (cut.AfterResult is { } read && command.CommandText.Contains("UPDATE \"ReviewApprovalIntents\"")
                && command.CommandText.Contains("\"Outcome\"") && !command.CommandText.Contains("\"AttemptedAt\""))
            {
                cut.AfterResult = null;
                await read();
                cut.ResultObserved = true;
            }
            return result;
        }
        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            cut.Observe(command);
            return new(result);
        }
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        internal int Number = 229400;
        internal WorkflowDefinition Definition { get; } = ReviewWorkflowYaml.LoadDefault();
        internal string Hash => Definition.Hash();
        internal ICodeHost? Adapter;
        internal ConcurrentQueue<(CodeHostTarget Target, string Sha, CodeHostCommitStatus Status)> Applied { get; } = new();
        internal Action<CodeHostTarget, string, CodeHostCommitStatus>? Accepted;
        internal int Reads;
        internal IOptions<ReviewKafkaEventSettings> Audit { get; } = Options.Create(new ReviewKafkaEventSettings { Enabled = false });
        internal FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
        internal CutPoint Cut { get; } = new();
        internal ScriptedCodeHost Host { get; } = new() { RepositoryIdentity = _ => Identity, RefuseReusedNumbers = true };

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.AddDbContext<AppDbContext>(o => o.AddInterceptors(Cut, new Commands(Cut)));
            services.RemoveAll<ICodeHost>();
            Host.AfterStatus = (target, sha, status) =>
            {
                var wire = status with { Description = CodeHostCommitStatus.RenderDescription(status.Description) };
                Applied.Enqueue((target, sha, wire));
                Accepted?.Invoke(target, sha, wire);
            };
            Host.ReadStatus = (target, sha, context) =>
            {
                Interlocked.Increment(ref Reads);
                return Applied.LastOrDefault(item => item.Target.Repository == target.Repository && item.Sha == sha
                    && item.Status.Context == context).Status;
            };
            services.AddScoped<ICodeHost>(_ => Adapter ?? Host);
            services.RemoveAll<IDecisionModel>();
            services.AddSingleton<IDecisionModel>(new ScriptedDecisions().Yes(ReviewBranchSteps.BaseDriftQuestion, 0.99));
            // Exercise the real audit outbox without ever enabling the hosted Kafka transport.
            services.AddScoped(sp => ActivatorUtilities.CreateInstance<CodeHostRouter>(sp, Audit));
            services.AddScoped(sp => ActivatorUtilities.CreateInstance<ReviewApprovalPublisher>(sp, Clock, Audit));
            foreach (var descriptor in services.Where(d => d.ImplementationType == typeof(ReviewCodeHostWriteReconciler)).ToArray())
                services.Remove(descriptor);
            services.PostConfigure<ReviewExecutorSettings>(s => s.Enabled = false);
            services.PostConfigure<ReviewPollingSettings>(s =>
            {
                s.Enabled = false;
                s.ChecksRefreshSeconds = 0;
                s.Repos = [Repository];
            });
            services.AddSingleton(Options.Create(new ReviewTriggerRuleSettings { Updates = ReviewUpdateMode.Auto, UpdateDebounceSeconds = 0 }));
            services.PostConfigure<ReviewKafkaEventSettings>(s => s.Enabled = false);
            services.PostConfigure<ReviewSettings>(s => s.PublicBaseUrl = " https://ANTIPHON.test/base/// ");
            services.PostConfigure<ReviewCodeHostSettings>(s => s.Hosts["github"].BaseUrl = Identity.Issuer.AbsoluteUri);
        }
    }
}
