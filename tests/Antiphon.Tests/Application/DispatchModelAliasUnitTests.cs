using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="DispatchModelAlias"/> over an in-memory <see cref="IDispatchModelAliasStore"/> (CARD-1729 Phase 9): the
/// specialist snapshot and an explicit alias win without a read; otherwise the pinned agent's model is read once and
/// wins when it normalizes, else the tier ladder; a requeue keeps a pinned agent and retires an ephemeral one.
/// Phase9DispatchModelAliasStoreTests covers the read on PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class DispatchModelAliasUnitTests
{
    [Test]
    public async Task Snapshot_and_explicit_alias_win_without_a_read()
    {
        var store = new FakeStore();
        var agent = store.Add(ModelAlias.Gpt6Sol);

        (await DispatchModelAlias.ForTaskAsync(store, Shape(agent) with { SpecialistModelAlias = "snap" },
            AgentModelLevel.High, agent, default)).ShouldBe("snap");
        (await DispatchModelAlias.ForTaskAsync(store, Shape(agent) with { RequestedModelAlias = "  asked  " },
            AgentModelLevel.High, agent, default)).ShouldBe("asked");
        store.Reads.ShouldBeEmpty();
    }

    [Test]
    public async Task A_pinned_agent_model_wins_when_it_normalizes_else_the_tier_ladder()
    {
        var store = new FakeStore();
        var pinned = store.Add(ModelAlias.Gpt6Sol);
        var bare = store.Add(null);

        (await DispatchModelAlias.ForTaskAsync(store, Shape(pinned), AgentModelLevel.High, pinned, default))
            .ShouldBe(DispatchModelAlias.Resolve(AgentKind.Codex, AgentModelLevel.High, ModelAlias.Gpt6Sol));
        (await DispatchModelAlias.ForTaskAsync(store, Shape(bare), AgentModelLevel.High, bare, default))
            .ShouldBe(DispatchModelAlias.Resolve(AgentKind.Codex, AgentModelLevel.High, null));
        (await DispatchModelAlias.ForTaskAsync(store, Shape(null), AgentModelLevel.Medium, null, default))
            .ShouldBe(DispatchModelAlias.Resolve(AgentKind.Codex, AgentModelLevel.Medium, null));
        store.Reads.ShouldBe([pinned, bare]);
    }

    [Test]
    public async Task A_requeue_keeps_a_pinned_agent_and_the_standing_model_skips_an_ephemeral_one()
    {
        var store = new FakeStore();
        var agent = store.Add(ModelAlias.Gpt6Sol);

        (await DispatchModelAlias.AfterRequeueAsync(store, Shape(agent) with { Ephemeral = true }, AgentModelLevel.High, default))
            .ShouldBe(DispatchModelAlias.Resolve(AgentKind.Codex, AgentModelLevel.High, null));
        store.Reads.ShouldBeEmpty();
        (await DispatchModelAlias.AfterRequeueAsync(store, Shape(agent), AgentModelLevel.High, default)).ShouldBe(ModelAlias.Gpt6Sol);
        (await DispatchModelAlias.StandingAgentModelAsync(store, Shape(agent) with { Ephemeral = true }, AgentKind.Codex, default))
            .ShouldBeNull();
        (await DispatchModelAlias.StandingAgentModelAsync(store, Shape(null), AgentKind.Codex, default)).ShouldBeNull();
        (await DispatchModelAlias.StandingAgentModelAsync(store, Shape(agent), AgentKind.Codex, default))
            .ShouldBe(ModelAlias.Normalize(AgentKind.Codex, ModelAlias.Gpt6Sol));
        store.Reads.ShouldBe([agent, agent]);
    }

    private static TaskShape Shape(Guid? agentId) => new(agentId);

    /// <summary>An <see cref="AgentTask"/> built per case; <c>with</c> keeps the cases short.</summary>
    private sealed record TaskShape(Guid? AgentId, string? SpecialistModelAlias = null, string? RequestedModelAlias = null,
        bool Ephemeral = false)
    {
        public static implicit operator AgentTask(TaskShape shape) => new()
        {
            Id = Guid.NewGuid(), AgentId = shape.AgentId, AgentKind = AgentKind.Codex, Ephemeral = shape.Ephemeral,
            SpecialistModelAlias = shape.SpecialistModelAlias, RequestedModelAlias = shape.RequestedModelAlias,
        };
    }

    private sealed class FakeStore : IDispatchModelAliasStore
    {
        private readonly Dictionary<Guid, string?> _models = [];
        public List<Guid> Reads { get; } = [];

        public Guid Add(string? model)
        {
            var id = Guid.NewGuid();
            _models[id] = model;
            return id;
        }

        public Task<string?> FindAgentModelIdAsync(Guid agentId, CancellationToken ct)
        {
            Reads.Add(agentId);
            return Task.FromResult(_models.GetValueOrDefault(agentId));
        }
    }
}
