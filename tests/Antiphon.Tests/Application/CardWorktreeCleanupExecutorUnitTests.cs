using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class CardWorktreeCleanupExecutorUnitTests
{
    [Test]
    public async Task Ref_only_replay_records_no_desktop_intent()
    {
        var binding = Guid.NewGuid();
        var task = new AgentTask { Id = Guid.NewGuid(), DesktopWorkspaceKind = DesktopWorkspaceKind.RefOnly,
            TaskRefWorkspaceBindingId = binding };
        var target = new CardWorktreeCleanupTarget { TaskId = task.Id };
        var endpoint = new CardWorktreeCleanupEndpoint { Id = Guid.NewGuid(), Target = target, OperationId = Guid.NewGuid() };
        var database = new InMemoryDatabase();
        var unit = database.OpenUnitOfWork();
        var store = new ReplayStore(unit, endpoint, task);
        var executor = new CardWorktreeCleanupExecutor(store, unit, new InMemorySetBasedWriter(database),
            new RefOnlyWorkspace(binding), null!, null!, null!, null!, TimeProvider.System, null!, null!, null!);
        var boundaries = new List<string>();
        executor.DesktopBoundaryAsync = (site, _, _) =>
        {
            boundaries.Add(site);
            return Task.CompletedTask;
        };

        var result = await executor.TryAsync(endpoint.Id, null, default);

        result.DesktopCleanupDisposition.ShouldBe(DesktopCleanupDisposition.NotRequired);
        boundaries.ShouldBe(["before:card-replay"]);
        var persisted = store.SavedEndpoint.ShouldNotBeNull();
        persisted.State.ShouldBe(CardWorktreeCleanupEndpointState.NotRequired);
        persisted.DirectoryRemoved.ShouldBe(false);
        persisted.RegistrationRemoved.ShouldBe(false);
        persisted.BranchRemoved.ShouldBe(false);
        persisted.IntentAt.ShouldBeNull();
        persisted.Target.TaskRefWorkspaceBindingId.ShouldBe(binding);
    }

    private sealed class ReplayStore : ICardWorktreeExecutorStore
    {
        private readonly CardWorktreeCleanupEndpoint _endpoint;
        private readonly AgentTask _task;

        public ReplayStore(InMemoryUnitOfWork unit, CardWorktreeCleanupEndpoint endpoint, AgentTask task)
        {
            _endpoint = endpoint;
            _task = task;
            unit.Participate(() => SavedEndpoint = InMemoryRows<CardWorktreeCleanupEndpoint>.Copy(_endpoint), () => { });
        }

        public CardWorktreeCleanupEndpoint? SavedEndpoint { get; private set; }

        public Task<CardWorktreeCleanupEndpoint> GetEndpointAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(id == _endpoint.Id ? _endpoint : throw new InvalidOperationException("Unknown cleanup endpoint."));

        public Task<AgentTask> GetTaskAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(id == _task.Id ? _task : throw new InvalidOperationException("Unknown cleanup task."));

        public Task<TaskWorktreeRetirement> GetRetirementAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListArtifactRootPathsAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<TaskWorktreeRetirement?> FindActiveRetirementAsync(Guid id, int attempt, CancellationToken ct) => throw new NotSupportedException();
        public ICardWorktreeMirrorAdmissionLock MeasureAdmissionLock() => throw new NotSupportedException();
        public Task<Card> LockCardAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<Guid> LatestDoneRevisionIdAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTask> LockTaskAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public void AddRetirement(TaskWorktreeRetirement retirement) => throw new NotSupportedException();
        public void AddAttempt(TaskWorktreeRetirementAttempt attempt) => throw new NotSupportedException();
        public void AddReservation(WorkspaceUseReservation reservation) => throw new NotSupportedException();
        public Task<bool?> FindPreviewAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<Card> GetCardAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasPendingLandRequestAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasActiveLandingAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<CleanupTaskCoordinates>> ListOtherTaskCoordinatesAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTaskLanding?> FindLandingAsync(Guid id, Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task ReloadEndpointAsync(CardWorktreeCleanupEndpoint endpoint, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<WorkspaceUseReservation>> ListActiveReservationsAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class RefOnlyWorkspace(Guid binding) : ITaskWorkspaceContextReader
    {
        public Task<TaskWorkspaceContext> ResolveAsync(AgentTask task, CancellationToken ct) =>
            Task.FromResult(new TaskWorkspaceContext(DesktopWorkspaceKind.RefOnly, binding,
                "/repo", "/repo", null, null, "refs/heads/work", null));

        public Task<TaskWorkspaceContext> RequireRemoteExecutionAsync(AgentTask task, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
