using System.Data;
using Antiphon.GitApi;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="RemoteWorkspaceService"/>'s mirror-binding persistence over an in-memory <see cref="IRemoteWorkspaceStore"/>
/// (CARD-1729 Phase 9). The slot decision stays in C0824WindowsSlotAdmissionTests and the capture in
/// CardWorktreeMirrorBindingTests and RemoteWorkspaceReadinessTests (PostgreSQL); Phase9RemoteWorkspaceStoreTests
/// covers the queries and the task lock.
/// </summary>
[Category("Unit")]
public sealed class RemoteWorkspaceServiceUnitTests
{
    private static readonly Guid LiveStore = Guid.Parse("17290000-0000-4000-8000-000000000005");

    [Test]
    public async Task Preparation_is_skipped_for_an_ineligible_task_or_a_runner_without_a_live_store()
    {
        var store = new Store();
        var work = new Work();
        var service = Service(liveStore: LiveStore);
        (await service.BeginMirrorPreparationAsync(store, work, NewTask(attempt: 0), "sha", "repo", default)).ShouldBeNull();
        (await service.BeginMirrorPreparationAsync(store, work, NewTask(branch: null), "sha", "repo", default)).ShouldBeNull();
        (await Service(liveStore: null).BeginMirrorPreparationAsync(store, work, NewTask(), "sha", "repo", default)).ShouldBeNull();
        store.Asked.ShouldBeEmpty();
        work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task Preparation_reuses_a_recorded_row_and_otherwise_records_one_before_returning()
    {
        var store = new Store();
        var work = new Work();
        var task = NewTask();
        var service = Service(liveStore: LiveStore);

        var first = await service.BeginMirrorPreparationAsync(store, work, task, "abc", "repo-id", default);

        var row = store.Bindings.ShouldHaveSingleItem();
        work.Saves.ShouldBe(1);
        first.ShouldBe(new MirrorBindingExpectation(task.Id, 2, row.PreparationId, "server2", LiveStore.ToString("D"),
            "repo-id", "refs/heads/task-branch", "abc"));
        row.BindingId.ShouldBe(Guid.Empty);
        store.Asked.ShouldBe([(task.Id, 2, "server2", LiveStore.ToString("D"))]);

        store.Existing = row;
        (await service.BeginMirrorPreparationAsync(store, work, task, "other", "repo-id", default)).ShouldBe(first);
        store.Bindings.Count.ShouldBe(1);
        work.Saves.ShouldBe(1);
    }

    [Test]
    public void A_cleared_decision_is_staged_after_the_decision_it_clears()
    {
        var store = new Store();
        var taskId = Guid.NewGuid();
        var expectation = new MirrorBindingExpectation(taskId, 1, Guid.NewGuid(), "server2", "s", "r", "refs/heads/b", "c");
        var decided = new DateTime(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);

        RemoteWorkspaceService.RecordSlotDecisionCleared(store, taskId, expectation,
            new WorkspaceSlotDecision(true, "listed", true, decided), "slot_busy", decided);

        var entry = store.Events.ShouldHaveSingleItem();
        entry.AgentTaskId.ShouldBe(taskId);
        entry.Type.ShouldBe(AgentTaskEventType.WorkspaceSlotDecision);
        entry.At.ShouldBe(decided.AddTicks(10));
        entry.Detail.ShouldBe($"{RemoteWorkspaceService.SlotDecisionPrefix}cleared preparation={expectation.PreparationId:D} refusal=slot_busy");
    }

    [Test]
    public async Task Capture_locks_the_task_inside_its_own_transaction_and_refuses_a_binding_from_another_store()
    {
        var store = new Store();
        var work = new Work();
        var binding = new CompletedCardWorkspaceBinding(Guid.NewGuid(), 1, Guid.NewGuid(), Guid.NewGuid(), "server2",
            "store-a", "repo", "/c", "/g", "/w", "refs/heads/b", "sha");
        var readiness = new RemoteWorkspaceReadiness(new NoTaskReadiness(), work);

        (await RemoteWorkspaceService.CaptureMirrorBindingAsync(store, work, readiness, binding, default)).ShouldBeTrue();
        store.Locked.ShouldBe([binding.TaskId]);
        var row = store.Bindings.ShouldHaveSingleItem();
        row.BindingId.ShouldBe(binding.BindingId);
        row.WorktreePath.ShouldBe("/w");
        work.Saves.ShouldBe(1);
        work.Commits.ShouldBe(1, "the capture commits its own transaction (the readiness scope joins it)");

        store.ByPreparation = new TaskWorktreeMirrorBinding { Id = Guid.NewGuid(), RunnerStoreId = "store-b" };
        (await RemoteWorkspaceService.CaptureMirrorBindingAsync(store, work, readiness, binding, default)).ShouldBeFalse();
        work.Saves.ShouldBe(1);
        work.Commits.ShouldBe(1);
        work.Disposed.ShouldBe(2);
    }

    private static AgentTask NewTask(int attempt = 2, string? branch = "task-branch") => new()
    {
        Id = Guid.NewGuid(), Attempt = attempt, RunnerId = "server2", WorktreeBranch = branch,
    };

    private static RemoteWorkspaceService Service(Guid? liveStore) =>
        new(new Directory(liveStore), new UnusedGit(), NullLogger<RemoteWorkspaceService>.Instance);

    private sealed class Store : IRemoteWorkspaceStore
    {
        public List<TaskWorktreeMirrorBinding> Bindings { get; } = [];
        public List<AgentTaskEvent> Events { get; } = [];
        public List<(Guid, int, string, string)> Asked { get; } = [];
        public List<Guid> Locked { get; } = [];
        public TaskWorktreeMirrorBinding? Existing { get; set; }
        public TaskWorktreeMirrorBinding? ByPreparation { get; set; }

        public Task<TaskWorktreeMirrorBinding?> FindPreparationAsync(Guid taskId, int attempt, string runnerId, string runnerStoreId, CancellationToken ct)
        {
            Asked.Add((taskId, attempt, runnerId, runnerStoreId));
            return System.Threading.Tasks.Task.FromResult(Existing);
        }

        public void AddMirrorBinding(TaskWorktreeMirrorBinding row) => Bindings.Add(row);

        public Task<List<WorkspaceSlotDecisionEvent>> ListSlotDecisionEventsAsync(Guid taskId, string preparation, CancellationToken ct) =>
            throw new NotSupportedException();

        public void AddEvent(AgentTaskEvent entry) => Events.Add(entry);

        public Task LockTaskAsync(Guid taskId, CancellationToken ct)
        {
            Locked.Add(taskId);
            return System.Threading.Tasks.Task.CompletedTask;
        }

        public Task<TaskWorktreeMirrorBinding?> FindBindingByPreparationAsync(Guid preparationId, CancellationToken ct) =>
            System.Threading.Tasks.Task.FromResult(ByPreparation);
    }

    /// <summary>A readiness store whose task is gone: the path record answers false without writing.</summary>
    private sealed class NoTaskReadiness : IRemoteWorkspaceReadinessStore
    {
        public Task<AgentTask?> ReadLockedTaskAsync(Guid taskId, CancellationToken ct) =>
            System.Threading.Tasks.Task.FromResult<AgentTask?>(null);
        public Task<AgentTaskEvent?> ReadLatestSlotLeaseAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task RecordPathAsync(Guid taskId, int attempt, string? runnerId, string path, bool replaceCheckout,
            string? slotId, int? slotGeneration, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTaskEvent?> ReadLatestDispatchEventAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public void AddEvent(AgentTaskEvent entry) => throw new NotSupportedException();
        public Task<ReadyWorkspaceTask?> ReadReadyTaskAsync(Guid taskId, int attempt, string? runnerId, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class Work : IUnitOfWork
    {
        private bool _open;
        public int Saves { get; private set; }
        public int Commits { get; private set; }
        public int Disposed { get; private set; }
        public bool InTransaction => _open;

        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true)
        {
            if (_open)
                return System.Threading.Tasks.Task.FromResult<ITransactionScope>(new Scope(this, owned: false));
            _open = true;
            return System.Threading.Tasks.Task.FromResult<ITransactionScope>(new Scope(this, owned: true));
        }

        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return System.Threading.Tasks.Task.CompletedTask;
        }

        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) => throw new NotSupportedException();
        public void Discard() => throw new NotSupportedException();

        private sealed class Scope(Work work, bool owned) : ITransactionScope
        {
            public bool Owned => owned;

            public Task CommitAsync(CancellationToken ct)
            {
                if (owned)
                    work.Commits++;
                return System.Threading.Tasks.Task.CompletedTask;
            }

            public Task RollbackAsync(CancellationToken ct) => System.Threading.Tasks.Task.CompletedTask;

            public ValueTask DisposeAsync()
            {
                if (owned)
                {
                    work._open = false;
                    work.Disposed++;
                }
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class Directory(Guid? liveStore) : ISessionRunnerDirectory
    {
        public IReadOnlyList<string> KnownRunnerIds => ["server2"];
        public ISessionRunnerClient Local => throw new NotSupportedException();
        public ISessionRunnerClient Resolve(string? runnerId) => throw new NotSupportedException();
        public Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public int? DeclaredCapacity(string runnerId) => throw new NotSupportedException();
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public Guid? GetLiveStoreId(string? runnerId) => liveStore;
    }

    private sealed class UnusedGit : ILandingGit
    {
        public Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingGitResult> RunOwnedAsync(string repository, IReadOnlyList<string> arguments, Func<int, long, CancellationToken, Task> started, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool?> IsProcessAliveAsync(int processId, long startTicks, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string> CanonicalDirectoryAsync(string path, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string> CommonDirectoryAsync(string repository, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> HasActiveSequencerAsync(string repository, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<LandingRegistration>> RegistrationsAsync(string repository, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandSourceInspection> InspectAsync(LandSourceCoordinates coordinates, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingDestination> DestinationAsync(string repository, string targetFullRef, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingRemoteObservation> ObserveAsync(string repository, LandingDestination destination, string sourceSha, string observationRef, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingSourceObservation> ObserveSourceAsync(string repository, string sourceFullRef, string observationPrefix, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingGitResult> PinAsync(string repository, string recoveryRef, string sha, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingGitResult> PushAsync(string repository, LandingDestination destination, string sha, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingGitResult> PushOwnedAsync(string repository, LandingDestination destination, string sha, Func<int, long, CancellationToken, Task> started, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingIndexLockObservation> InspectIndexLockAsync(string checkout, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
