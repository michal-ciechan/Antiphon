using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// The owner lookup's order (standing pointer first, then the newest live task agent) over an in-memory
/// <see cref="ISessionOwnerLookupStore"/> (CARD-1729 Phase 9). The CARD-0195 dangling-agent filter is the store's, in
/// <c>Phase9SessionOwnerLookupStoreTests</c>.
/// </summary>
[Category("Unit")]
public sealed class SessionOwnerLookupUnitTests
{
    [Test]
    public async Task A_standing_owner_wins_without_the_task_read()
    {
        var standing = Guid.NewGuid();
        var store = new Store(standing, Guid.NewGuid());

        (await SessionOwnerLookup.ResolveOwningAgentIdAsync(store, Guid.NewGuid(), default)).ShouldBe(standing);
        store.TaskReads.ShouldBe(0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Without_a_standing_owner_the_task_agent_answers(bool hasTaskAgent)
    {
        var agent = hasTaskAgent ? Guid.NewGuid() : (Guid?)null;
        var store = new Store(null, agent);

        (await SessionOwnerLookup.ResolveOwningAgentIdAsync(store, Guid.NewGuid(), default)).ShouldBe(agent);
        store.TaskReads.ShouldBe(1);
    }

    private sealed class Store(Guid? standing, Guid? taskAgent) : ISessionOwnerLookupStore
    {
        public int TaskReads { get; private set; }

        public Task<Guid?> FindStandingOwnerAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(standing);

        public Task<Guid?> FindNewestExistingTaskAgentAsync(Guid sessionId, CancellationToken ct)
        {
            TaskReads++;
            return Task.FromResult(taskAgent);
        }
    }
}
