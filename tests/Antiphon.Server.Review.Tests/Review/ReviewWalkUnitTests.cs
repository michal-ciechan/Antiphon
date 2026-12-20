using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// <see cref="ReviewWalk"/>'s saves over an in-memory <see cref="IReviewWalkStore"/> and <see cref="IUnitOfWork"/>
/// (CARD-1729 Phase 9): each save opens its transaction, takes the run's write lock, re-reads the run and then saves and
/// commits, or discards (a run closed under the walk) or leaves unsaved (a reviewer iteration that ended). The
/// reviewer save opens its own transaction; the walk save joins one. Phase9ReviewWalkStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class ReviewWalkUnitTests
{
    [Test]
    public async Task An_open_run_is_saved_under_its_lock_and_a_closed_one_is_discarded()
    {
        var calls = new List<string>();
        var store = new FakeStore(calls) { Status = ReviewRunStatus.Running };
        var walk = Walk(store, new RecordingWork(calls));

        (await walk.SaveIfOpenAsync(default)).ShouldBeTrue();
        calls.ShouldBe(["begin join=True", $"lock {walk.Run.Id}", "status", $"rebase {walk.Run.Id}", "save", "commit"]);

        calls.Clear();
        store.Status = ReviewRunStatus.Closed;
        (await walk.SaveIfOpenAsync(default)).ShouldBeFalse();
        calls.ShouldBe(["begin join=True", $"lock {walk.Run.Id}", "status", "discard"]);
    }

    [Test]
    public async Task A_reviewer_is_saved_in_its_own_transaction_only_while_its_iteration_is_current()
    {
        var calls = new List<string>();
        var store = new FakeStore(calls) { Current = true };
        var walk = Walk(store, new RecordingWork(calls));

        (await walk.SaveReviewerIfCurrentAsync(default)).ShouldBeTrue();
        calls.ShouldBe(["begin join=False", $"lock {walk.Run.Id}", "current 2", $"rebase {walk.Run.Id}", "save", "commit"]);

        calls.Clear();
        store.Current = false;
        (await walk.SaveReviewerIfCurrentAsync(default)).ShouldBeFalse();
        calls.ShouldBe(["begin join=False", $"lock {walk.Run.Id}", "current 2"]);
    }

    /// <summary>
    /// CARD-2309 V-2c: a walk whose executor lost the run's claim (another executor took the lease over) commits nothing. The claim is
    /// read right after the run's write lock; on a mismatch the walk's changes are discarded and <see cref="ClaimLostException"/> is
    /// thrown, before any status, iteration, save or commit. While the claim is held the save goes on as before, with the claim read added.
    /// </summary>
    [Test]
    [Arguments("open")]
    [Arguments("reviewer")]
    public async Task C2309_a_walk_that_lost_its_claim_discards_its_changes_and_throws(string save)
    {
        var calls = new List<string>();
        var store = new FakeStore(calls) { Status = ReviewRunStatus.Running, Current = true, Holds = false };
        var claimId = Guid.NewGuid();
        var walk = Walk(store, new RecordingWork(calls), claimId);
        var join = save == "open";

        Exception? thrown = null;
        try
        {
            await SaveAsync(walk, save);
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        calls.ShouldBe([$"begin join={join}", $"lock {walk.Run.Id}", $"holds {walk.Run.Id} {claimId}", "discard"],
            "a walk that lost its claim saves and commits nothing");
        thrown.ShouldBeOfType<ClaimLostException>().RunId.ShouldBe(walk.Run.Id);

        calls.Clear();
        store.Holds = true;
        (await SaveAsync(walk, save)).ShouldBeTrue();
        calls.ShouldBe([$"begin join={join}", $"lock {walk.Run.Id}", $"holds {walk.Run.Id} {claimId}", join ? "status" : "current 2",
            $"rebase {walk.Run.Id}", "save", "commit"]);
    }

    private static Task<bool> SaveAsync(ReviewWalk walk, string save) =>
        save == "open" ? walk.SaveIfOpenAsync(default) : walk.SaveReviewerIfCurrentAsync(default);

    [Test]
    public void A_new_execution_is_added_through_the_store_and_joins_the_run()
    {
        var store = new FakeStore([]);
        var walk = Walk(store, new RecordingWork([]));

        var execution = walk.NewExecution("Intake", ReviewNodeKind.Code);

        store.Added.ShouldBe([execution]);
        walk.Run.Nodes.ShouldContain(execution);
        execution.Iteration.ShouldBe(2);
    }

    private static ReviewWalk Walk(IReviewWalkStore store, IUnitOfWork work, Guid? claimId = null)
    {
        var run = new ReviewRun { Id = Guid.NewGuid(), Subject = new ReviewSubject { Repo = "org/repo" } };
        var iteration = new ReviewIteration { Iteration = 2 };
        run.Iterations.Add(iteration);
        return new ReviewWalk(null!, store, work, run, iteration, ReviewWorkflowYaml.LoadDefault(), TimeProvider.System) { ClaimId = claimId };
    }

    private sealed class RecordingWork(List<string> calls) : IUnitOfWork
    {
        public bool InTransaction => false;

        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true)
        {
            calls.Add($"begin join={joinExisting}");
            return Task.FromResult<ITransactionScope>(new Scope(calls));
        }

        public Task SaveAsync(CancellationToken ct)
        {
            calls.Add("save");
            return Task.CompletedTask;
        }

        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) => throw new NotSupportedException();

        public void Discard() => calls.Add("discard");

        private sealed class Scope(List<string> calls) : ITransactionScope
        {
            public bool Owned => true;
            public Task CommitAsync(CancellationToken ct) { calls.Add("commit"); return Task.CompletedTask; }
            public Task RollbackAsync(CancellationToken ct) { calls.Add("rollback"); return Task.CompletedTask; }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeStore(List<string> calls) : IReviewWalkStore
    {
        public ReviewRunStatus Status { get; set; }
        public bool Current { get; set; }
        public bool Holds { get; set; } = true;
        public List<ReviewNodeExecution> Added { get; } = [];

        public IReviewSourcePinStore SourcePins => throw new NotSupportedException();
        public IReviewContextReadStore ContextReads => throw new NotSupportedException();
        public IReviewModelCacheReadStore CacheReads => throw new NotSupportedException();

        public Task LockRunWriteAsync(Guid runId, CancellationToken ct)
        {
            calls.Add($"lock {runId}");
            return Task.CompletedTask;
        }

        public Task RebaseRunCostAsync(ReviewRun run, CancellationToken ct)
        {
            calls.Add($"rebase {run.Id}");
            return Task.CompletedTask;
        }

        public Task<bool> HoldsClaimAsync(Guid runId, Guid claimId, CancellationToken ct)
        {
            calls.Add($"holds {runId} {claimId}");
            return Task.FromResult(Holds);
        }

        public Task<bool> ReviewerIterationCurrentAsync(ReviewRun run, ReviewIteration iteration, CancellationToken ct)
        {
            calls.Add($"current {iteration.Iteration}");
            return Task.FromResult(Current);
        }

        public Task<ReviewRunStatus> RunStatusAsync(ReviewRun run, CancellationToken ct)
        {
            calls.Add("status");
            return Task.FromResult(Status);
        }

        public void AddNodeExecution(ReviewNodeExecution execution) => Added.Add(execution);

        public void AddGate(ReviewGate gate) => throw new NotSupportedException();
        public void AddFinding(ReviewFinding finding) => throw new NotSupportedException();
        public void AddFindingEvent(ReviewFindingEvent evt) => throw new NotSupportedException();
        public Task<List<ReviewFinding>> TrackedFindingsAsync(ReviewRun run, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ReviewFinding>> TrackedFindingsWithEventsAsync(ReviewWalkKey walk, CancellationToken ct) => throw new NotSupportedException();

        public Task<List<ReviewFinding>> TrackedOpenFindingsAsync(ReviewWalkKey walk, List<ReviewFindingStatus> open, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<List<ReviewFinding>> TrackedOpenFindingsWithEventsAsync(ReviewWalkKey walk, List<ReviewFindingStatus> open, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<int> ConcededDisputesAsync(ReviewRun run, CancellationToken ct) => throw new NotSupportedException();

        public Task<List<ReviewFinding>> EarlierRoundFindingsAsync(ReviewWalkKey walk, CancellationToken ct) => Task.FromResult(new List<ReviewFinding>());

        public Task<Dictionary<string, ReviewFinding>> FindingsByKeyAsync(ReviewWalkKey walk, List<string> keys, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ReviewGate?> TrackedOpenGateAsync(ReviewWalkKey walk, ReviewWalkNodeKey node, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReviewGate?> ApprovingGateAsync(ReviewWalkKey walk, ReviewNodeExecution execution, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<string, ReviewContextPack>> ContextPacksAsync(ReviewWalkKey walk, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ReviewContextPack>> TrackedContextPacksAsync(ReviewWalkKey walk, int iteration, CancellationToken ct) => throw new NotSupportedException();
        public void AddContextPack(ReviewContextPack pack) => throw new NotSupportedException();
        public void RemoveContextPack(ReviewContextPack pack) => throw new NotSupportedException();
        public Task DeletePackLedgerAsync(ReviewWalkKey walk, int iteration, CancellationToken ct) => throw new NotSupportedException();
        public void AddPackLedgerEntry(ReviewPackLedgerEntry entry) => throw new NotSupportedException();
        public Task<List<string>> DiffLedgerPathsAsync(ReviewWalkKey walk, int iteration, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> PinTemplateSnapshotAsync(ReviewWalkKey walk, string? original, string candidate, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string?> TemplateSnapshotAsync(ReviewWalkKey walk, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReviewEarlierRunRow?> EarlierRunAsync(ReviewWalkKey walk, ReviewSubject subject, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ReviewEarlierVerdictRow>> EarlierVerdictsAsync(ReviewEarlierRunRow earlier, CancellationToken ct) => throw new NotSupportedException();

        public Task<List<ReviewEarlierFindingRow>> EarlierFindingsAsync(ReviewWalkKey walk, ReviewSubject subject, string path, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
