using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.C0824PublishedBranchDeletionTests;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="PublishedBranchDeletionService"/> over in-memory stores and C0824's recording git (CARD-1729 Phase 9): the
/// saves, the fresh concurrency token, one event per state or reason change, dry run and the run bound.
/// C0824PublishedBranchDeletionTests keeps the real-land cases; Phase9PublishedBranchDeletionStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class PublishedBranchDeletionServiceUnitTests
{
    private static readonly DateTime Now = new(2026, 11, 10, 9, 0, 0, DateTimeKind.Utc);
    private const string Branch = "feat/card-task-0824abcd";

    [Test]
    public async Task A_kept_row_records_one_event_per_change_and_saves_each_settle_with_a_fresh_token()
    {
        var world = new World();
        var op = world.Add();
        op.SchemaVersion = 2;
        var token = op.ConcurrencyToken;

        var first = await world.RunAsync();
        first.Rows.ShouldHaveSingleItem().ShouldBe(new PublishedBranchDeletionRow(op.Id, op.TaskId, op.SourceFullRef, "kept", "legacy_schema"));
        op.BranchDeletionState.ShouldBe(LandBranchDeletionState.Kept);
        op.BranchDeletionAt.ShouldBe(Now);
        op.ConcurrencyToken.ShouldNotBe(token);
        var evt = world.Store.Events.ShouldHaveSingleItem();
        evt.Type.ShouldBe(AgentTaskEventType.LandingBranchDeletion);
        evt.LandingOperationId.ShouldBe(op.Id);
        evt.Detail.ShouldBe($"Kept legacy_schema: {op.SourceFullRef}");
        world.Work.Saves.ShouldBe(1);
        world.Git.Touched.ShouldBeEmpty();
        world.Store.CutoffReads.ShouldBe([Now.AddDays(-10)]);
    }

    [Test]
    public async Task An_open_dependent_defers_and_the_same_reason_again_saves_without_a_second_event()
    {
        var world = new World();
        var op = world.Add();
        var dependent = Guid.NewGuid();
        world.Dependents.Open = dependent;

        (await world.RunAsync()).Rows.ShouldHaveSingleItem().Outcome.ShouldBe("deferred");
        op.BranchDeletionReason.ShouldBe("dependent_open");
        op.BranchDeletionDetail.ShouldBe($"owner_open: {dependent}");
        (await world.RunAsync()).Rows.ShouldHaveSingleItem().Reason.ShouldBe("dependent_open");

        world.Store.Events.Count.ShouldBe(1);
        world.Work.Saves.ShouldBe(2);
        world.Git.Touched.ShouldBeEmpty();
    }

    [Test]
    public async Task A_dry_run_and_a_zero_run_bound_write_nothing()
    {
        var world = new World();
        world.Add();
        world.Settings.Value.SourceBranchDeletionDryRun = true;
        (await world.RunAsync()).Rows.ShouldHaveSingleItem().Outcome.ShouldBe("would_delete");

        world.Settings.Value.SourceBranchDeletionDryRun = false;
        world.Settings.Value.MaxSourceBranchDeletionsPerRun = 0;
        var bound = await world.RunAsync();
        bound.Stopped.ShouldBe("run_bound");
        bound.Rows.ShouldBeEmpty();

        world.Work.Saves.ShouldBe(0);
        world.Store.Events.ShouldBeEmpty();
        world.Git.Deleted.ShouldBeEmpty();
    }

    [Test]
    public async Task An_eligible_row_saves_the_deleting_intent_before_the_push_and_settles_deleted()
    {
        var world = new World();
        var op = world.Add();
        var savesAtPush = -1;
        world.Git.OnDelete = () =>
        {
            savesAtPush = world.Work.Saves;
            op.BranchDeletionState.ShouldBe(LandBranchDeletionState.Deleting);
        };

        (await world.RunAsync()).Rows.ShouldHaveSingleItem().ShouldBe(
            new PublishedBranchDeletionRow(op.Id, op.TaskId, op.SourceFullRef, "deleted", PublishedBranchDeletionService.ReasonDeleted));

        savesAtPush.ShouldBe(1, "the intent is durable before the push");
        world.Work.Saves.ShouldBe(2);
        op.BranchDeletionState.ShouldBe(LandBranchDeletionState.Deleted);
        world.Store.Events.ShouldHaveSingleItem().Detail.ShouldStartWith("Deleted deleted:");
        world.Dependents.Asks.ShouldBe(2, "checked before the lease and again under it");
        var runnerRead = world.Store.RunnerReads.ShouldHaveSingleItem();
        runnerRead.TaskId.ShouldBe(op.TaskId);
        runnerRead.Names.ShouldBe(PublishedBranchDeletionDependents.BranchNames(op.SourceFullRef));
    }

    private sealed class World
    {
        public FakeStore Store { get; } = new();
        public FakeDependents Dependents { get; } = new();
        public CountingWork Work { get; } = new();
        public RecordingLandingGit Git { get; } = new();
        public MutableMonitor Settings { get; } = new(Enabled(Now.AddDays(-10)));

        public AgentTaskLanding Add()
        {
            var op = PublishedLandingRow.Build(Guid.NewGuid(), Branch, Now.AddDays(-2));
            Store.Landings.Add(op);
            return op;
        }

        public Task<PublishedBranchDeletionRunResult> RunAsync() => new PublishedBranchDeletionService(
            Store, Dependents, Work, Git, new FreeLease(), new RecordingRunnerBranchRefs(), Settings,
            new FakeTimeProvider(new DateTimeOffset(Now)), NullLogger<PublishedBranchDeletionService>.Instance).RunAsync(default);
    }

    private sealed class FakeStore : IPublishedBranchDeletionStore
    {
        public List<AgentTaskLanding> Landings { get; } = [];
        public List<AgentTaskEvent> Events { get; } = [];
        public List<DateTime> CutoffReads { get; } = [];
        public List<(Guid TaskId, string[] Names)> RunnerReads { get; } = [];

        public Task<List<AgentTaskLanding>> ListCandidatesAsync(DateTime cutoff, CancellationToken ct)
        {
            CutoffReads.Add(cutoff);
            return Task.FromResult(Landings.Where(o => o.BranchDeletionState is LandBranchDeletionState.None
                or LandBranchDeletionState.Deferred or LandBranchDeletionState.Deleting).ToList());
        }

        public Task<List<string>> ListRunnerIdsAsync(Guid ownerTaskId, string[] branchNames, CancellationToken ct)
        {
            RunnerReads.Add((ownerTaskId, branchNames));
            return Task.FromResult(new List<string>());
        }

        public void AddEvent(AgentTaskEvent taskEvent) => Events.Add(taskEvent);
    }

    private sealed class FakeDependents : IPublishedBranchDeletionDependentsStore
    {
        public Guid? Open { get; set; }
        public int Asks { get; private set; }

        public Task<Guid?> FindOpenOwnerAsync(Guid owner, CancellationToken ct)
        {
            Asks++;
            return Task.FromResult(Open);
        }

        public Task<Guid?> FindOpenOnBaseBranchAsync(Guid owner, string[] names, CancellationToken ct) => None();
        public Task<Guid?> FindOpenOnBaseTaskAsync(Guid owner, CancellationToken ct) => None();
        public Task<Guid?> FindOpenRequestingBaseTaskAsync(Guid owner, CancellationToken ct) => None();
        public Task<Guid?> FindOpenRepairAsync(Guid owner, CancellationToken ct) => None();
        public Task<Guid?> FindOpenOnSameBranchAsync(Guid owner, string[] names, CancellationToken ct) => None();
        public Task<List<OpenTaskBranchLinks>> ListOpenLinksAsync(Guid owner, CancellationToken ct) => Task.FromResult(new List<OpenTaskBranchLinks>());
        public Task<Guid?> FindPendingLandRequestAsync(Guid owner, string[] names, CancellationToken ct) => None();
        public Task<Guid?> FindCardNotDoneAsync(Guid owner, string[] names, CancellationToken ct) => None();
        private static Task<Guid?> None() => Task.FromResult<Guid?>(null);
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;

        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new NotSupportedException();

        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }

        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new NotSupportedException();

        public void Discard() => throw new NotSupportedException();
    }
}
