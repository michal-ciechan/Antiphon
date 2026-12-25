using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="HerdrLane"/>'s persistence members over an in-memory <see cref="IHerdrLaneStore"/> (CARD-1729 Phase 9):
/// launch options resolve through the lane's own store, the placement edit load is the store's, and a policy-only lane
/// still refuses both. Phase9HerdrLaneStoreTests covers the lock and the reads on PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class HerdrLaneUnitTests
{
    private static readonly Project Alpha = new() { Id = Guid.NewGuid(), Name = "Alpha", LocalRepositoryPath = "/src/alpha" };

    [Test]
    public async Task Launch_options_resolve_the_card_project_through_the_lane_store_with_the_agent_pane_title()
    {
        var store = new FakeStore();
        var cardId = Guid.NewGuid();
        store.CardProjects[cardId] = Alpha;
        var lane = HerdrLane.ForContext(store);

        var options = await lane.ResolveLaunchOptionsAsync(
            new AgentSession { CardId = cardId, DefinitionName = "profile" }, new Agent { Name = " Worker " }, default);

        options.WorkspaceKey.ShouldBe($"project:{Alpha.Id:D}");
        options.PaneTitle.ShouldBe("Worker");
        store.Reads.ShouldBe([("card", cardId)]);
    }

    [Test]
    public async Task Runner_launch_options_map_the_session_kind_and_keep_the_queued_reuse_and_tab()
    {
        var store = new FakeStore();
        var lane = HerdrLane.ForContext(store);
        var previous = Guid.NewGuid();
        var queued = new HerdrLaunchOptions("none", "Antiphon", null, "old", ReusePaneOfSessionId: previous, TabLabel: "Tab");

        var options = await lane.ResolveRunnerLaunchOptionsAsync(
            new AgentSession { AgentKind = AgentKind.Grok }, new Agent { Name = "g", Slug = "g-slug" }, queued, default);

        options.AgentKind.ShouldBe(HerdrAgentKinds.Grok);
        options.AgentSlug.ShouldBe("g-slug");
        options.ReusePaneOfSessionId.ShouldBe(previous);
        options.TabLabel.ShouldBe("Tab");
        store.Reads.ShouldBeEmpty();
    }

    [Test]
    public async Task The_placement_edit_load_is_the_store_load()
    {
        var store = new FakeStore();
        var agent = new Agent { Id = Guid.NewGuid() };
        store.Locked[agent.Id] = agent;
        var lane = HerdrLane.ForContext(store);

        (await lane.LoadForPlacementEditAsync(agent.Id, default)).ShouldBeSameAs(agent);
        (await lane.LoadForPlacementEditAsync(Guid.NewGuid(), default)).ShouldBeNull();
        store.LockLoads.Count.ShouldBe(2);
        store.LockLoads[0].ShouldBe(agent.Id);
    }

    [Test]
    public async Task A_policy_only_lane_refuses_the_store_members()
    {
        var lane = HerdrLane.PolicyOnly;

        var load = await Should.ThrowAsync<InvalidOperationException>(() => lane.LoadForPlacementEditAsync(Guid.NewGuid(), default));
        load.Message.ShouldContain("no database context");
        await Should.ThrowAsync<InvalidOperationException>(() =>
            lane.ResolveLaunchOptionsAsync(new AgentSession(), null, default));
    }

    private sealed class FakeStore : IHerdrLaneStore
    {
        public Dictionary<Guid, Project> CardProjects { get; } = [];
        public Dictionary<Guid, Agent> Locked { get; } = [];
        public List<(string Kind, Guid Id)> Reads { get; } = [];
        public List<Guid> LockLoads { get; } = [];

        public Task<Project?> FindCardProjectAsync(Guid cardId, CancellationToken ct)
        {
            Reads.Add(("card", cardId));
            return Task.FromResult(CardProjects.GetValueOrDefault(cardId));
        }

        public Task<Project?> FindBoardProjectAsync(Guid boardId, CancellationToken ct)
        {
            Reads.Add(("board", boardId));
            return Task.FromResult<Project?>(null);
        }

        public Task<Project?> FindProjectAsync(Guid projectId, CancellationToken ct)
        {
            Reads.Add(("project", projectId));
            return Task.FromResult<Project?>(null);
        }

        public Task<Agent?> LoadForPlacementEditAsync(Guid agentId, CancellationToken ct)
        {
            LockLoads.Add(agentId);
            return Task.FromResult(Locked.GetValueOrDefault(agentId));
        }
    }
}
