using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="AgentTaskLandSourceResolver"/> over an in-memory <see cref="IAgentTaskLandSourceStore"/> (CARD-1729
/// Phase 9): the request is reloaded first, and a request that stopped being pending, or that the task no longer
/// points at, is stale with no further read and no write. The C0824 landing classes cover the resolver on
/// PostgreSQL and Git, and Phase9AgentTaskLandSourceStoreTests the queries.
/// </summary>
[Category("Unit")]
public sealed class AgentTaskLandSourceResolverUnitTests
{
    [Test]
    public async Task A_request_reloaded_as_no_longer_pending_is_stale_without_another_read()
    {
        var request = new AgentTaskLandRequest { Id = Guid.NewGuid(), IsPending = true };
        var task = new AgentTask { Id = Guid.NewGuid(), CurrentLandRequestId = request.Id };
        var store = new FakeStore(reloaded => reloaded.IsPending = false);

        var result = await Resolver(store).ResolveAsync(task, request, null!, default);

        result.StaleRequest.ShouldBeTrue();
        store.Calls.ShouldBe(["reload"]);
    }

    [Test]
    public async Task A_request_the_task_no_longer_points_at_is_stale_without_another_read()
    {
        var request = new AgentTaskLandRequest { Id = Guid.NewGuid(), IsPending = true };
        var task = new AgentTask { Id = Guid.NewGuid(), CurrentLandRequestId = Guid.NewGuid() };
        var store = new FakeStore(_ => { });

        var result = await Resolver(store).ResolveAsync(task, request, null!, default);

        result.StaleRequest.ShouldBeTrue();
        result.Operation.ShouldBeNull();
        store.Calls.ShouldBe(["reload"]);
    }

    // The writer's ports and Git are never reached on these paths; null proves it.
    private static AgentTaskLandSourceResolver Resolver(FakeStore store) =>
        new(store, null!, null!, null!, null!, null!, TimeProvider.System);

    private sealed class FakeStore(Action<AgentTaskLandRequest> onReload) : IAgentTaskLandSourceStore
    {
        public List<string> Calls { get; } = [];

        public ITaskWorkspaceContextStore WorkspaceContexts => throw Unexpected();
        public ILandApprovalStore Approvals => throw Unexpected();
        public ILandRecoveryWitnessStore Witnesses => throw Unexpected();

        public Task ReloadAsync(AgentTaskLandRequest request, CancellationToken ct)
        {
            Calls.Add("reload");
            onReload(request);
            return Task.CompletedTask;
        }

        public Task<AgentTaskLanding?> FindResolvedLandingAsync(Guid id, AgentTask task, CancellationToken ct) => throw Unexpected();
        public Task<AgentTaskLanding?> FindPredecessorLandingAsync(Guid activeId, AgentTask task, CancellationToken ct) => throw Unexpected();
        public Task<AgentTaskLanding> GetPreviousLandingAsync(Guid existingId, CancellationToken ct) => throw Unexpected();
        public Task<AgentTask?> FindRecoverySourceAsync(Guid sourceId, CancellationToken ct) => throw Unexpected();
        public Task<bool> SourceHasPendingRequestAsync(AgentTask source, CancellationToken ct) => throw Unexpected();
        public Task<AgentTaskLandRequest?> FindSupersededRequestAsync(Guid oldId, CancellationToken ct) => throw Unexpected();
        public Task<AgentTaskLandRequest?> FindCommittedRequestAsync(AgentTaskLandRequest request, CancellationToken ct) => throw Unexpected();
        public Task<AgentTask?> FindRequestOwnerAsync(AgentTaskLandRequest request, CancellationToken ct) => throw Unexpected();

        private static InvalidOperationException Unexpected() => new("unexpected store call");
    }
}
