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

    private async Task<Seed> SeedAsync(CancellationToken ct, ReviewRunStatus status = ReviewRunStatus.Approved, string? sha = null)
    {
        await using var scope = Scope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        factory.Services.GetRequiredService<ReviewTriggerSnapshot>().Identify(Repository, Identity.Key);
        var number = ++factory.Number;
        var head = sha ?? number.ToString("x40");
        var pr = Host.Open(number, "Approval", "author", Base, head, [], "");
        var now = Clock.GetUtcNow().UtcDateTime;
        var definition = ReviewWorkflowYaml.LoadDefault();
        var hash = definition.Hash();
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
            ProviderRepositoryKey = Identity.Key, AuthorLogin = "author", BaseRef = "main", HeadRef = $"fix/pr-{number}",
            BaseSha = Base, HeadSha = head, CreatedAt = now,
        };
        var seed = new Seed(Guid.NewGuid(), number, pr, head);
        var held = status == ReviewRunStatus.AtGate;
        var run = new ReviewRun
        {
            Id = seed.Id, Subject = subject, SubjectId = subject.Id, Status = status, Stage = ReviewStage.HumanGate,
            WaitingOn = held ? ReviewWaitingOn.Humans : ReviewWaitingOn.Bot, Round = 3, BotOnlyRounds = held ? 3 : 0,
            GitHubRepositoryKey = Identity.Key, GitHubPrNumber = number,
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
        if (status == ReviewRunStatus.Approved)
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
        }, ct);
        seed.Current()!.State.ShouldBe(CodeHostStatusState.Pending, "drain");
        seed.Current(b)?.State.ShouldNotBe(CodeHostStatusState.Success);
    }

    [Test]
    public async Task C2294_Contention(CancellationToken ct)
    {
        var seed = await SeedAsync(ct, ReviewRunStatus.AtGate);
        await WhilePostingAsync(seed, CodeHostStatusState.Pending, () => PushAsync(seed, new string('c', 40), ct), async () =>
        {
            await using var scope = Scope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            string? error = null;
            try { await db.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "ReviewRuns" WHERE "Id"={seed.Id} FOR UPDATE NOWAIT""", ct); }
            catch (PostgresException ex) { error = ex.SqlState; }
            error.ShouldBeNull("row-free");
        }, ct);
    }

    [Test]
    public async Task C2294_Command(CancellationToken ct)
    {
        var seed = await SeedAsync(ct);
        Host.ContainsPullRequest = (_, number) => number == seed.Number;
        Host.Comment(seed.Number, "22941", "lee", "MEMBER", "/antiphon recheck", Clock.GetUtcNow().UtcDateTime);
        factory.Cut.Arm("SET \"Reply\"", rollback: true);
        try
        {
            using var poller = new ReviewPoller(Scopes, new ReviewPollingState(), Options.Create(new ReviewPollingSettings()),
                Clock, NullLogger<ReviewPoller>.Instance);
            await poller.PollRepositoryAsync(Repository, "test", ct);
        }
        finally { Host.ContainsPullRequest = null; }
        factory.Cut.Hits.ShouldBe(1);
        seed.Pr.Statuses.Count(s => s.Status.State == CodeHostStatusState.Pending).ShouldBe(0, "rollback-host");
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
        seed.Current().ShouldBeNull("lost-claim");
        lost.ShouldBeTrue();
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
    }

    private sealed class Interrupted : Exception;

    internal sealed class CutPoint : DbTransactionInterceptor
    {
        private string? _statement;
        private bool _rollback;
        private DbTransaction? _transaction;
        internal int Hits { get; private set; }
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
        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            cut.Observe(command);
            return new(result);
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
        internal FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
        internal CutPoint Cut { get; } = new();
        internal ScriptedCodeHost Host { get; } = new() { RepositoryIdentity = _ => Identity, RefuseReusedNumbers = true };

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.AddDbContext<AppDbContext>(o => o.AddInterceptors(Cut, new Commands(Cut)));
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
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
