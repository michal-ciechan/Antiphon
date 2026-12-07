using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="AgentPinSnapshotLoader"/> over an in-memory <see cref="IAgentPinSnapshotLoaderStore"/> (CARD-1729
/// Phase 9): an agent the read does not return is not found, one with no state row is a revision-0 empty snapshot,
/// and a state hash that disagrees with the active pins throws. AgentPinnedInstructionCompositionTests covers the
/// loader on PostgreSQL and Phase9AgentPinSnapshotLoaderStoreTests the query.
/// </summary>
[Category("Unit")]
public sealed class AgentPinSnapshotLoaderUnitTests
{
    [Test]
    public async Task A_missing_agent_is_not_found_and_one_without_state_is_an_empty_first_revision()
    {
        var fresh = Guid.NewGuid();
        var loader = new AgentPinSnapshotLoader(new FakeStore([new AgentPinSnapshotRow(fresh, null, null, null)]));

        await Should.ThrowAsync<NotFoundException>(() => loader.LoadAsync(Guid.NewGuid(), default));
        var snapshot = await loader.LoadAsync(fresh, default);
        (snapshot.Revision, snapshot.HasHistory, snapshot.Pins.Length).ShouldBe((0, false, 0));
        (await loader.LoadManyAsync([], default)).ShouldBeEmpty();
    }

    [Test]
    public async Task A_state_hash_that_disagrees_with_the_active_pins_throws()
    {
        var agentId = Guid.NewGuid();
        var pin = new AgentPinnedInstruction { Id = Guid.NewGuid(), AgentId = agentId, Text = "pin", CreatedAt = DateTime.UtcNow };
        var matching = AgentPinSnapshot.Create(agentId, 2, true, [pin]).ContentHash;

        var ok = await new AgentPinSnapshotLoader(new FakeStore([new AgentPinSnapshotRow(agentId, 2, matching, pin)]))
            .LoadAsync(agentId, default);
        ok.Pins.Select(p => p.Text).ShouldBe(["pin"]);
        await Should.ThrowAsync<InvalidOperationException>(() =>
            new AgentPinSnapshotLoader(new FakeStore([new AgentPinSnapshotRow(agentId, 2, "stale", pin)])).LoadAsync(agentId, default));
    }

    private sealed class FakeStore(List<AgentPinSnapshotRow> rows) : IAgentPinSnapshotLoaderStore
    {
        public Task<List<AgentPinSnapshotRow>> ListSnapshotRowsAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct) =>
            Task.FromResult(rows.Where(r => agentIds.Contains(r.Id)).ToList());
    }
}
