using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="EntityArchive"/>'s guards over an in-memory <see cref="IEntityArchiveStore"/> (CARD-1729 Phase 9): the
/// refusals come in order (agents, live session, open task) and each stops the reads after it; a board's persistent
/// session ids are parsed before the live-session read, which is skipped when none parses; a project walks its boards
/// and then its own open tasks. BoardProjectArchiveTests keeps the end-to-end cases on PostgreSQL;
/// Phase9EntityArchiveStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class EntityArchiveUnitTests
{
    [Test]
    public async Task A_board_with_agents_is_refused_with_their_names_before_any_other_read()
    {
        var store = new FakeStore { BoardAgents = ["alpha", "beta"] };
        var board = Guid.NewGuid();

        var refused = await Should.ThrowAsync<ConflictException>(() =>
            EntityArchive.EnsureBoardArchiveableAsync(store, board, "Main", default));

        refused.Message.ShouldBe("Board 'Main' has agent(s) attached (alpha, beta); detach them before archiving.");
        store.Calls.ShouldBe(["board-agents:" + board]);
    }

    [Test]
    public async Task Board_persistent_ids_that_do_not_parse_skip_the_live_read_and_a_clean_board_passes()
    {
        var board = Guid.NewGuid();
        var store = new FakeStore { Persistent = ["not-a-guid", ""] };

        await EntityArchive.EnsureBoardArchiveableAsync(store, board, "Main", default);

        store.Calls.ShouldBe(["board-agents:" + board, "live-card:" + board, "persistent:" + board, "open-card:" + board]);
    }

    [Test]
    public async Task A_live_persistent_session_refuses_the_board_and_only_parsed_ids_are_read()
    {
        var board = Guid.NewGuid();
        var live = Guid.NewGuid();
        var store = new FakeStore { Persistent = [live.ToString(), "junk"], LiveSessions = [live] };

        var refused = await Should.ThrowAsync<ConflictException>(() =>
            EntityArchive.EnsureBoardArchiveableAsync(store, board, "Main", default));

        refused.Message.ShouldBe("Board 'Main' has a live session; stop it before archiving.");
        store.SessionReads.ShouldHaveSingleItem().ShouldBe([live]);
        store.Calls.ShouldNotContain("open-card:" + board);
    }

    [Test]
    public async Task An_open_card_task_refuses_the_board()
    {
        var board = Guid.NewGuid();
        var store = new FakeStore { OpenCardBoards = [board] };

        var refused = await Should.ThrowAsync<ConflictException>(() =>
            EntityArchive.EnsureBoardArchiveableAsync(store, board, "Main", default));

        refused.Message.ShouldBe("Board 'Main' has a non-terminal task; settle or cancel it before archiving.");
    }

    [Test]
    public async Task A_project_walks_its_boards_then_its_own_open_tasks()
    {
        var project = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var store = new FakeStore { ProjectBoards = [first, second], LiveCardBoards = [second] };

        var refused = await Should.ThrowAsync<ConflictException>(() =>
            EntityArchive.EnsureProjectArchiveableAsync(store, project, "Proj", default));

        refused.Message.ShouldBe("Project 'Proj' has a live session; stop it before archiving.");
        store.Calls.ShouldBe(["project-agents:" + project, "project-boards:" + project,
            "live-card:" + first, "persistent:" + first, "open-card:" + first, "live-card:" + second]);

        var openOnly = new FakeStore { ProjectBoards = [first], OpenProjects = [project] };
        var open = await Should.ThrowAsync<ConflictException>(() =>
            EntityArchive.EnsureProjectArchiveableAsync(openOnly, project, "Proj", default));
        open.Message.ShouldBe("Project 'Proj' has a non-terminal task; settle or cancel it before archiving.");
        openOnly.Calls.Last().ShouldBe("open-project:" + project);

        var agents = new FakeStore { ProjectAgents = ["pool"] };
        (await Should.ThrowAsync<ConflictException>(() =>
                EntityArchive.EnsureProjectArchiveableAsync(agents, project, "Proj", default)))
            .Message.ShouldBe("Project 'Proj' has agent(s) attached (pool); detach them before archiving.");
        agents.Calls.ShouldBe(["project-agents:" + project]);
    }

    private sealed class FakeStore : IEntityArchiveStore
    {
        public List<string> BoardAgents { get; init; } = [];
        public List<string> ProjectAgents { get; init; } = [];
        public List<Guid> ProjectBoards { get; init; } = [];
        public List<Guid> LiveCardBoards { get; init; } = [];
        public List<string> Persistent { get; init; } = [];
        public List<Guid> LiveSessions { get; init; } = [];
        public List<Guid> OpenCardBoards { get; init; } = [];
        public List<Guid> OpenProjects { get; init; } = [];
        public List<string> Calls { get; } = [];
        public List<List<Guid>> SessionReads { get; } = [];

        public Task<List<string>> ListBoardAgentNamesAsync(Guid boardId, CancellationToken ct) =>
            Record("board-agents:" + boardId, BoardAgents.ToList());

        public Task<List<string>> ListProjectAgentNamesAsync(Guid projectId, CancellationToken ct) =>
            Record("project-agents:" + projectId, ProjectAgents.ToList());

        public Task<List<Guid>> ListProjectBoardIdsAsync(Guid projectId, CancellationToken ct) =>
            Record("project-boards:" + projectId, ProjectBoards.ToList());

        public Task<bool> AnyLiveCardSessionOnBoardAsync(Guid boardId, CancellationToken ct) =>
            Record("live-card:" + boardId, LiveCardBoards.Contains(boardId));

        public Task<List<string>> ListBoardPersistentSessionIdsAsync(Guid boardId, CancellationToken ct) =>
            Record("persistent:" + boardId, Persistent.ToList());

        public Task<bool> AnyLiveSessionAsync(List<Guid> sessionIds, CancellationToken ct)
        {
            SessionReads.Add(sessionIds.ToList());
            return Record("live-sessions", sessionIds.Any(LiveSessions.Contains));
        }

        public Task<bool> AnyOpenCardTaskOnBoardAsync(Guid boardId, CancellationToken ct) =>
            Record("open-card:" + boardId, OpenCardBoards.Contains(boardId));

        public Task<bool> AnyOpenProjectTaskAsync(Guid projectId, CancellationToken ct) =>
            Record("open-project:" + projectId, OpenProjects.Contains(projectId));

        private Task<T> Record<T>(string call, T result)
        {
            Calls.Add(call);
            return Task.FromResult(result);
        }
    }
}
