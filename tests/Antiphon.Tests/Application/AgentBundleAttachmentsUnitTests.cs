using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="AgentBundleAttachments"/> over an in-memory <see cref="IAgentBundleAttachmentStore"/> (CARD-1729
/// Phase 9): no agents means no read, stale keys are dropped per agent, the same set changes nothing, and a new set
/// replaces the rows wholesale in the submitted order. AgentBundleAttachmentTests covers the helpers on PostgreSQL
/// and Phase9AgentBundleAttachmentStoreTests the queries.
/// </summary>
[Category("Unit")]
public sealed class AgentBundleAttachmentsUnitTests
{
    [Test]
    public async Task No_agents_reads_nothing_and_stale_keys_are_dropped_per_agent()
    {
        var store = new FakeStore();
        (await AgentBundleAttachments.LoadAsync(store, Array.Empty<Guid>(), null, default)).ShouldBeEmpty();
        store.KeyReads.ShouldBe(0);

        var kept = Guid.NewGuid();
        var stale = Guid.NewGuid();
        store.Keys.AddRange(
        [
            new AgentBundleKey(kept, InstructionBundles.Orchestrator),
            new AgentBundleKey(stale, "no-such-bundle"),
            new AgentBundleKey(kept, InstructionBundles.BoardApi),
        ]);

        var loaded = await AgentBundleAttachments.LoadAsync(store, [kept, stale], null, default);

        loaded.Keys.ShouldBe([kept]);
        loaded[kept].ShouldBe([InstructionBundles.Orchestrator, InstructionBundles.BoardApi]);
        (await AgentBundleAttachments.LoadAsync(store, stale, null, default)).ShouldBeEmpty();
        store.KeyReads.ShouldBe(2);
    }

    [Test]
    public async Task The_same_set_changes_nothing_and_a_new_set_replaces_the_rows_in_order()
    {
        var agent = new Agent { Id = Guid.NewGuid() };
        var store = new FakeStore();
        store.Rows.AddRange(
        [
            new AgentBundleAttachment { AgentId = agent.Id, BundleKey = InstructionBundles.BoardApi, Position = 1 },
            new AgentBundleAttachment { AgentId = agent.Id, BundleKey = InstructionBundles.Orchestrator, Position = 0 },
        ]);
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

        (await AgentBundleAttachments.SetAsync(
            store, agent, [InstructionBundles.Orchestrator, InstructionBundles.BoardApi], now, default)).ShouldBeFalse();
        store.Removed.ShouldBeEmpty();
        store.Added.ShouldBeEmpty();

        (await AgentBundleAttachments.SetAsync(
            store, agent, [InstructionBundles.BoardApi, InstructionBundles.Orchestrator], now, default)).ShouldBeTrue();
        store.Removed.Count.ShouldBe(2);
        store.Added.Select(a => (a.AgentId, a.BundleKey, a.Position, a.CreatedAt)).ShouldBe(
        [
            (agent.Id, InstructionBundles.BoardApi, 0, now),
            (agent.Id, InstructionBundles.Orchestrator, 1, now),
        ]);

        await Should.ThrowAsync<ValidationException>(() =>
            AgentBundleAttachments.SetAsync(store, agent, ["no-such-bundle"], now, default));
        store.RowReads.ShouldBe(2);
    }

    private sealed class FakeStore : IAgentBundleAttachmentStore
    {
        public List<AgentBundleKey> Keys { get; } = [];
        public List<AgentBundleAttachment> Rows { get; } = [];
        public List<AgentBundleAttachment> Removed { get; } = [];
        public List<AgentBundleAttachment> Added { get; } = [];
        public int KeyReads { get; private set; }
        public int RowReads { get; private set; }

        public Task<List<AgentBundleKey>> ReadKeysAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct)
        {
            KeyReads++;
            return Task.FromResult(Keys.Where(k => agentIds.Contains(k.AgentId)).ToList());
        }

        public Task<List<AgentBundleAttachment>> ListTrackedAsync(Agent agent, CancellationToken ct)
        {
            RowReads++;
            return Task.FromResult(Rows.Where(r => r.AgentId == agent.Id).ToList());
        }

        public void RemoveRange(IEnumerable<AgentBundleAttachment> attachments) => Removed.AddRange(attachments);

        public void Add(AgentBundleAttachment attachment) => Added.Add(attachment);
    }
}
