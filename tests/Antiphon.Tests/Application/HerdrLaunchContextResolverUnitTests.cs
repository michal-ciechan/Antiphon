using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="HerdrLaunchContextResolver"/> over an in-memory <see cref="IHerdrLaunchContextStore"/> (CARD-1729 Phase 9):
/// which project read each session shape asks for, in which order, and the catch-all when none resolves.
/// HerdrLaunchContextResolverTests keeps the override cases on PostgreSQL; Phase9HerdrLaunchContextStoreTests covers the
/// three reads.
/// </summary>
[Category("Unit")]
public sealed class HerdrLaunchContextResolverUnitTests
{
    private static readonly Project Alpha = new() { Id = Guid.NewGuid(), Name = "Alpha", LocalRepositoryPath = "/src/alpha" };
    private static readonly Project Pool = new() { Id = Guid.NewGuid(), Name = "", LocalRepositoryPath = "  " };

    [Test]
    public async Task A_card_session_reads_only_the_card_project_even_when_the_agent_has_a_board()
    {
        var store = new FakeStore();
        var cardId = Guid.NewGuid();
        store.CardProjects[cardId] = Alpha;
        var agent = new Agent { Id = Guid.NewGuid(), BoardId = Guid.NewGuid(), PoolProjectId = Pool.Id };

        var options = await new HerdrLaunchContextResolver(store)
            .ResolveAsync(new AgentSession { CardId = cardId }, agent, "pane", default);

        options.WorkspaceKey.ShouldBe($"project:{Alpha.Id:D}");
        options.WorkspaceLabel.ShouldBe("Alpha");
        options.WorkspaceCwd.ShouldBe("/src/alpha");
        options.PaneTitle.ShouldBe("pane");
        store.Reads.ShouldBe([("card", cardId)]);
    }

    [Test]
    public async Task A_missing_card_is_the_catch_all_without_any_other_read()
    {
        var store = new FakeStore();
        var cardId = Guid.NewGuid();

        var options = await new HerdrLaunchContextResolver(store)
            .ResolveAsync(new AgentSession { CardId = cardId }, new Agent { BoardId = Guid.NewGuid() }, "pane", default);

        options.WorkspaceKey.ShouldBe("none");
        options.WorkspaceLabel.ShouldBe("Antiphon");
        options.WorkspaceCwd.ShouldBeNull();
        store.Reads.ShouldBe([("card", cardId)]);
    }

    [Test]
    public async Task An_agent_board_without_a_project_falls_back_to_the_pool_project()
    {
        var store = new FakeStore();
        store.Projects[Pool.Id] = Pool;
        var boardId = Guid.NewGuid();
        var agent = new Agent { Id = Guid.NewGuid(), BoardId = boardId, PoolProjectId = Pool.Id, IsPoolDelegate = true };

        var options = await new HerdrLaunchContextResolver(store).ResolveAsync(new AgentSession(), agent, "pane", default);

        options.WorkspaceKey.ShouldBe($"project:{Pool.Id:D}");
        options.WorkspaceLabel.ShouldBe("Antiphon");
        options.WorkspaceCwd.ShouldBeNull();
        store.Reads.ShouldBe([("board", boardId), ("project", Pool.Id)]);
    }

    [Test]
    public async Task A_resolved_board_skips_the_pool_read_and_applies_the_standing_labels()
    {
        var store = new FakeStore();
        var boardId = Guid.NewGuid();
        store.BoardProjects[boardId] = Alpha;
        var agent = new Agent
        {
            Id = Guid.NewGuid(), BoardId = boardId, PoolProjectId = Pool.Id, HerdrWorkspaceLabel = " Desk ",
            HerdrTabLabel = " Orch ",
        };

        var options = await new HerdrLaunchContextResolver(store).ResolveAsync(new AgentSession(), agent, "pane", default);

        options.WorkspaceKey.ShouldBe($"project:{Alpha.Id:D}");
        options.WorkspaceLabel.ShouldBe("Desk");
        options.TabLabel.ShouldBe("Orch");
        store.Reads.ShouldBe([("board", boardId)]);
    }

    [Test]
    public async Task No_agent_and_no_card_reads_nothing_and_is_the_catch_all()
    {
        var store = new FakeStore();

        var options = await new HerdrLaunchContextResolver(store).ResolveAsync(new AgentSession(), null, "pane", default);

        options.WorkspaceKey.ShouldBe("none");
        options.PaneTitle.ShouldBe("pane");
        options.TabLabel.ShouldBeNull();
        store.Reads.ShouldBeEmpty();
    }

    [Test]
    public async Task A_standing_herdr_seat_carries_its_follow_intent_on_the_catch_all()
    {
        var store = new FakeStore();
        var agent = new Agent
        {
            Id = Guid.NewGuid(), SessionBackend = SessionBackend.Herdr, HerdrTabLabel = "Tab",
            HerdrPlacementEditToken = Guid.NewGuid(),
        };
        var session = new AgentSession { StandingAgentId = agent.Id, SessionBackend = SessionBackend.Herdr };

        var options = await new HerdrLaunchContextResolver(store).ResolveAsync(session, agent, "pane", default);

        options.WorkspaceKey.ShouldBe("none");
        var intent = options.LabelFollowIntent.ShouldNotBeNull();
        intent.StandingAgentId.ShouldBe(agent.Id);
        intent.PlacementEditToken.ShouldBe(agent.HerdrPlacementEditToken);
        intent.WorkspaceLabel.ShouldBeNull();
        intent.TabLabel.ShouldBe("Tab");
        store.Reads.ShouldBeEmpty();
    }

    private sealed class FakeStore : IHerdrLaunchContextStore
    {
        public Dictionary<Guid, Project> CardProjects { get; } = [];
        public Dictionary<Guid, Project> BoardProjects { get; } = [];
        public Dictionary<Guid, Project> Projects { get; } = [];
        public List<(string Kind, Guid Id)> Reads { get; } = [];

        public Task<Project?> FindCardProjectAsync(Guid cardId, CancellationToken ct)
        {
            Reads.Add(("card", cardId));
            return Task.FromResult(CardProjects.GetValueOrDefault(cardId));
        }

        public Task<Project?> FindBoardProjectAsync(Guid boardId, CancellationToken ct)
        {
            Reads.Add(("board", boardId));
            return Task.FromResult(BoardProjects.GetValueOrDefault(boardId));
        }

        public Task<Project?> FindProjectAsync(Guid projectId, CancellationToken ct)
        {
            Reads.Add(("project", projectId));
            return Task.FromResult(Projects.GetValueOrDefault(projectId));
        }
    }
}
