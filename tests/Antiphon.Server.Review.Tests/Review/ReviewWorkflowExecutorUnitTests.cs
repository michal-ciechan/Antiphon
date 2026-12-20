using System.Data;
using System.Reflection;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// <see cref="ReviewWorkflowExecutor"/>'s claim over an in-memory <see cref="IReviewWorkflowExecutorStore"/> and unit of work
/// (CARD-1729 Phase 9): the pass reads candidates against the lease, a lost claim walks nothing, with review events off the
/// claim is one conditional update and opens no transaction, and with them on a lapsed lease is renewed inside its own
/// transaction without an event; node effects enqueue their outbox rows through the store. Phase9ReviewWorkflowExecutorStoreTests
/// covers the queries.
/// </summary>
[Category("Unit")]
public sealed class ReviewWorkflowExecutorUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task A_lost_claim_walks_nothing_and_without_events_opens_no_transaction()
    {
        var runId = Guid.NewGuid();
        var store = new FakeStore([runId]);
        var work = new RecordingWork();

        (await Executor(store, work, events: false).RunPendingAsync(default)).ShouldBe(0);

        var staleBefore = Now.UtcDateTime.AddSeconds(-300);
        store.Calls.ShouldBe([$"candidates {staleBefore:O}", $"claim {runId} {Now.UtcDateTime:O} {staleBefore:O}"]);
        work.Calls.ShouldBeEmpty();
    }

    [Test]
    public async Task With_events_a_lapsed_lease_is_renewed_in_its_own_transaction_without_an_event()
    {
        var runId = Guid.NewGuid();
        var store = new FakeStore([runId]);
        var work = new RecordingWork();

        (await Executor(store, work, events: true).RunPendingAsync(default)).ShouldBe(0, "the renewal changed no row, so nothing is walked");

        store.Calls.Skip(1).Select(c => c.Split(' ')[0]).ShouldBe(["queued", "reclaim"]);
        store.Enqueued.ShouldBeEmpty();
        work.Calls.ShouldBe(["begin owned", "commit", "dispose"]);
    }

    [Test]
    public void Node_effects_enqueue_their_outbox_rows_through_the_store()
    {
        var store = new FakeStore([]);
        var node = new ReviewNodeExecution { Id = Guid.NewGuid(), RunId = Guid.NewGuid(), NodeId = "approval", Iteration = 2 };

        ReviewWorkflowExecutor.CaptureNodeEffects(store, node, new ApprovalVerdict(true, ["labels requires a human"], [], "repo"));
        ReviewWorkflowExecutor.CaptureNodeEffects(store, node, "no effect");

        store.Enqueued.ShouldBe([(node.RunId, "review.needs_human.decided")]);
    }

    /// <summary>
    /// CARD-2493: Review:Executor is live. An executor started while it is off keeps its loop and takes up work on the next tick once
    /// Enabled is turned on, with no restart (the options object stands in for the live options: the executor reads it every tick).
    /// </summary>
    [Test]
    public async Task C2493_an_executor_started_off_takes_up_work_on_the_next_tick_once_enabled()
    {
        var store = new FakeStore([]);
        var settings = new ReviewExecutorSettings { Enabled = false, PollSeconds = 1 };
        var signal = new ReviewExecutorSignal();
        using var executor = Executor(store, new RecordingWork(), events: false, settings, signal);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await executor.StartAsync(stop.Token);
        try
        {
            signal.Wake();
            await Task.Delay(TimeSpan.FromMilliseconds(300));
            Calls(store).ShouldBeEmpty("while Review:Executor:Enabled is off a tick claims nothing");

            settings.Enabled = true;
            signal.Wake();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (Calls(store).Length == 0 && DateTime.UtcNow < deadline)
                await Task.Delay(TimeSpan.FromMilliseconds(20));
            Calls(store).ShouldNotBeEmpty("the next tick after Enabled is turned on runs a pass");
            Calls(store)[0].ShouldStartWith("candidates ");
        }
        finally
        {
            await executor.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// CARD-2309 V-2d: a walk error fails the run from a fresh scope only while this executor still holds the claim it walked under.
    /// <c>error-held</c> is today's behaviour (the running nodes and the run are failed and saved). <c>error-lost</c>: another executor
    /// took the lease over, so the failure write is refused under the run's lock and nothing is failed or saved. <c>claim-lost</c>: the
    /// walk itself found its claim lost, so the executor ends it quietly with an Information line and never enters the failure write.
    /// </summary>
    [Test]
    [Arguments("error-held")]
    [Arguments("error-lost")]
    [Arguments("claim-lost")]
    public async Task C2309_a_walk_error_fails_the_run_only_while_the_executor_holds_its_claim(string kind)
    {
        var runId = Guid.NewGuid();
        var store = new FakeStore([runId])
        {
            ClaimResult = 1,
            WalkThrows = kind == "claim-lost" ? new ClaimLostException(runId) : new InvalidOperationException("c2309 walk broke"),
        };
        var work = new RecordingWork();
        var walkStore = WalkStoreProxy.Create(store.Calls, holds: kind == "error-held");
        var log = new RecordingLogger();

        (await Executor(store, work, events: false, walkStore, log).RunPendingAsync(default)).ShouldBe(1);

        switch (kind)
        {
            case "error-held":
                store.Calls.ShouldContain("fail-nodes");
                work.Calls.ShouldContain("save");
                work.Calls.ShouldContain("commit");
                break;
            case "error-lost":
                store.Calls.ShouldNotContain("fail-nodes", "a stale executor never fails the new owner's run");
                work.Calls.ShouldNotContain("save");
                work.Calls.ShouldNotContain("commit");
                break;
            default:
                work.Calls.ShouldBeEmpty("a lost claim never enters the failure write (no transaction is begun after the walk)");
                store.Calls.ShouldNotContain("fail-nodes");
                log.Entries.Where(e => e.Level >= LogLevel.Error).ShouldBeEmpty();
                log.Entries.Count(e => e.Level == LogLevel.Information && e.Message.Contains(runId.ToString())).ShouldBe(1);
                break;
        }
    }

    private static string[] Calls(FakeStore store)
    {
        lock (store.Calls)
            return store.Calls.ToArray();
    }

    private static ReviewWorkflowExecutor Executor(FakeStore store, RecordingWork work, bool events) =>
        Executor(store, work, events, new ReviewExecutorSettings { LeaseSeconds = 300 }, new ReviewExecutorSignal());

    private static ReviewWorkflowExecutor Executor(FakeStore store, RecordingWork work, bool events, IReviewWalkStore walkStore,
        ILogger<ReviewWorkflowExecutor> logger) =>
        Executor(store, work, events, new ReviewExecutorSettings { LeaseSeconds = 300 }, new ReviewExecutorSignal(), walkStore, logger);

    private static ReviewWorkflowExecutor Executor(FakeStore store, RecordingWork work, bool events, ReviewExecutorSettings settings,
        ReviewExecutorSignal signal, IReviewWalkStore? walkStore = null, ILogger<ReviewWorkflowExecutor>? logger = null)
    {
        var services = new ServiceCollection();
        services.AddScoped<IReviewWorkflowExecutorStore>(_ => store);
        services.AddScoped<IUnitOfWork>(_ => work);
        if (walkStore is not null)
            services.AddScoped(_ => walkStore);
        services.AddSingleton<IEventBus, NoEvents>();
        services.AddSingleton(Options.Create(new ReviewKafkaEventSettings { Enabled = events }));
        var provider = services.BuildServiceProvider();
        return new ReviewWorkflowExecutor(provider.GetRequiredService<IServiceScopeFactory>(), signal,
            Options.Create(settings), new FakeTimeProvider(Now), logger ?? NullLogger<ReviewWorkflowExecutor>.Instance);
    }

    private sealed class NoEvents : IEventBus
    {
        public Task PublishToGroupAsync(string group, string eventName, object payload, CancellationToken ct = default) => Task.CompletedTask;
        public Task PublishToAllAsync(string eventName, object payload, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class RecordingLogger : ILogger<ReviewWorkflowExecutor>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
                Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    /// <summary>A walk store whose only members are the run's write lock and the claim read (what the failure write takes).</summary>
    public class WalkStoreProxy : DispatchProxy
    {
        private List<string> _calls = [];
        private bool _holds;

        public static IReviewWalkStore Create(List<string> calls, bool holds)
        {
            var store = DispatchProxy.Create<IReviewWalkStore, WalkStoreProxy>();
            var proxy = (WalkStoreProxy)(object)store;
            (proxy._calls, proxy._holds) = (calls, holds);
            return store;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(IReviewWalkStore.LockRunWriteAsync):
                    _calls.Add($"lock {args![0]}");
                    return Task.CompletedTask;
                case nameof(IReviewWalkStore.HoldsClaimAsync):
                    _calls.Add($"holds {args![1]}");
                    return Task.FromResult(_holds);
                default:
                    throw new NotSupportedException(targetMethod?.Name);
            }
        }
    }

    private sealed class FakeStore(List<Guid> candidates) : IReviewWorkflowExecutorStore
    {
        public List<string> Calls { get; } = [];
        public List<(Guid RunId, string Type)> Enqueued { get; } = [];
        public int ClaimResult { get; init; }
        public Exception? WalkThrows { get; init; }
        public List<Guid> ClaimIds { get; } = [];

        public IReviewCredentialSpendReader CredentialSpend => throw new NotSupportedException();

        public Task<List<Guid>> ClaimableRunIdsAsync(DateTime staleBefore, CancellationToken ct)
        {
            lock (Calls)
                Calls.Add($"candidates {staleBefore:O}");
            return Task.FromResult(candidates.ToList());
        }

        public Task<int> ClaimAsync(Guid runId, Guid claimId, DateTime now, DateTime staleBefore, CancellationToken ct)
        {
            Calls.Add($"claim {runId} {now:O} {staleBefore:O}");
            ClaimIds.Add(claimId);
            return Task.FromResult(ClaimResult);
        }

        public Task<int> ClaimQueuedAsync(Guid runId, Guid claimId, DateTime now, DateTime staleBefore, CancellationToken ct)
        {
            Calls.Add($"queued {runId}");
            return Task.FromResult(0);
        }

        public Task<int> ReclaimRunningAsync(Guid runId, Guid claimId, DateTime now, DateTime staleBefore, CancellationToken ct)
        {
            Calls.Add($"reclaim {runId}");
            return Task.FromResult(0);
        }

        public Task<ReviewRunClaimState> ClaimStateAsync(Guid runId, CancellationToken ct) => throw new NotSupportedException();

        public void EnqueueOutbox(Guid runId, string type, object data) => Enqueued.Add((runId, type));

        public Task<int> FailRunningNodesAsync(Guid runId, string reason, DateTime now, bool emitEvents, CancellationToken ct)
        {
            Calls.Add("fail-nodes");
            return Task.FromResult(1);
        }

        public Task<ReviewRun?> TrackedOpenRunAsync(Guid runId, CancellationToken ct) => Task.FromResult<ReviewRun?>(null);

        public Task<ReviewRun> TrackedWalkRunAsync(Guid runId, CancellationToken ct) =>
            WalkThrows is { } thrown ? Task.FromException<ReviewRun>(thrown) : throw new NotSupportedException();

        public void AddIteration(ReviewIteration iteration) => throw new NotSupportedException();

        public Task<ReviewPendingRevisionRow?> PendingRevisionAsync(Guid pending, CancellationToken ct) => throw new NotSupportedException();

        public Task<ReviewRunProgressRow> RunProgressAsync(ReviewWalkKey walk, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RetireNodesAsync(ReviewWalkKey walk, bool advanced, string summary, DateTime now, bool emitEvents, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<int> ResumeRunningNodesAsync(ReviewWalkKey walk, string summary, bool emitEvents, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<List<ReviewFinding>> FindingsAsync(ReviewRun run, CancellationToken ct) => throw new NotSupportedException();

        public Task<string?> EvalIdAsync(Guid runId, CancellationToken ct) => Task.FromResult<string?>(null);

        public Task<decimal> TerminalSpendAsync(string evalId, CancellationToken ct) => Task.FromResult(0m);

        public Task<int> SkipQueuedAsync(Guid runId, DateTime now, CancellationToken ct) => Task.FromResult(0);
        public Task<(ReviewRun? Run, ReviewVerifyPayment? Receipt)> ReadVerifyPaymentAsync(VerifyPayment payment, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task StageVerifyPaymentAsync(ReviewRun run, VerifyPayment payment, bool runOnly, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingWork : IUnitOfWork
    {
        public List<string> Calls { get; } = [];
        public bool InTransaction => false;

        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true)
        {
            Calls.Add(joinExisting ? "begin joined" : "begin owned");
            return Task.FromResult<ITransactionScope>(new Scope(Calls));
        }

        public Task SaveAsync(CancellationToken ct)
        {
            Calls.Add("save");
            return Task.CompletedTask;
        }

        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) => throw new NotSupportedException();

        public void Discard() => Calls.Add("discard");

        private sealed class Scope(List<string> calls) : ITransactionScope
        {
            public bool Owned => true;

            public Task CommitAsync(CancellationToken ct)
            {
                calls.Add("commit");
                return Task.CompletedTask;
            }

            public Task RollbackAsync(CancellationToken ct)
            {
                calls.Add("rollback");
                return Task.CompletedTask;
            }

            public ValueTask DisposeAsync()
            {
                calls.Add("dispose");
                return ValueTask.CompletedTask;
            }
        }
    }
}
