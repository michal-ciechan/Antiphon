using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9EntityArchiveStoreTests
{
    [Test]
    public async Task Agent_board_session_and_task_reads_filter_as_the_archive_guards_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = DateTime.UtcNow;
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-3901");
        var (quietBoardId, quietCardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-3902");
        var projectId = db.Boards.Single(b => b.Id == boardId).ProjectId;
        var quietProjectId = db.Boards.Single(b => b.Id == quietBoardId).ProjectId;
        Agent Agent(string name, Guid? board = null, Guid? pool = null, string? persistent = null) => new()
        {
            Id = Guid.NewGuid(), Name = name, Slug = name, WorkingDirectory = "/w", Details = "phase9",
            BoardId = board, PoolProjectId = pool, PersistentSessionId = persistent, CreatedAt = now, UpdatedAt = now,
        };
        var liveOnCard = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        liveOnCard.CardId = cardId;
        var stoppedOnCard = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, now);
        stoppedOnCard.CardId = quietCardId;
        var persistentLive = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopping, now);
        var persistentDead = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Failed, now);
        db.AgentSessions.AddRange(liveOnCard, stoppedOnCard, persistentLive, persistentDead);
        db.Agents.AddRange(
            Agent("archive-board", board: boardId, persistent: persistentLive.Id.ToString()),
            Agent("archive-pool", pool: projectId),
            Agent("archive-quiet", board: quietBoardId, persistent: "not-a-guid"));
        var openOnCard = Phase9Rows.Task(now, cardId: cardId, status: AgentTaskStatus.Blocked);
        var doneOnQuiet = Phase9Rows.Task(now, cardId: quietCardId, status: AgentTaskStatus.Succeeded);
        var openOnProject = Phase9Rows.Task(now, status: AgentTaskStatus.Queued);
        openOnProject.ProjectId = projectId;
        var failedOnQuietProject = Phase9Rows.Task(now, status: AgentTaskStatus.Failed);
        failedOnQuietProject.ProjectId = quietProjectId;
        db.AgentTasks.AddRange(openOnCard, doneOnQuiet, openOnProject, failedOnQuietProject);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new EntityArchiveStore(db);

        (await store.ListBoardAgentNamesAsync(boardId, default)).ShouldBe(["archive-board"]);
        (await store.ListProjectAgentNamesAsync(projectId, default)).Order().ShouldBe(["archive-board", "archive-pool"]);
        (await store.ListProjectAgentNamesAsync(quietProjectId, default)).ShouldBe(["archive-quiet"]);
        (await store.ListProjectBoardIdsAsync(projectId, default)).ShouldBe([boardId]);
        (await store.AnyLiveCardSessionOnBoardAsync(boardId, default)).ShouldBeTrue();
        (await store.AnyLiveCardSessionOnBoardAsync(quietBoardId, default)).ShouldBeFalse();
        (await store.ListBoardPersistentSessionIdsAsync(boardId, default)).ShouldBe([persistentLive.Id.ToString()]);
        (await store.ListBoardPersistentSessionIdsAsync(quietBoardId, default)).ShouldBe(["not-a-guid"]);
        (await store.AnyLiveSessionAsync([persistentLive.Id, persistentDead.Id], default)).ShouldBeTrue();
        (await store.AnyLiveSessionAsync([persistentDead.Id], default)).ShouldBeFalse();
        (await store.AnyOpenCardTaskOnBoardAsync(boardId, default)).ShouldBeTrue();
        (await store.AnyOpenCardTaskOnBoardAsync(quietBoardId, default)).ShouldBeFalse();
        (await store.AnyOpenProjectTaskAsync(projectId, default)).ShouldBeTrue();
        (await store.AnyOpenProjectTaskAsync(quietProjectId, default)).ShouldBeFalse();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
