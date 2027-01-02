using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AgentTaskPipelineStatusStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Task_card_and_host_reads_filter_as_the_service_did_and_stay_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0001");
        var queued = Phase9Rows.Task(Now, cardId: cardId, role: AgentTaskRole.Code, status: AgentTaskStatus.Queued);
        queued.RunnerId = "server2";
        queued.RemoteWorktreePath = "/w/queued";
        var check = Phase9Rows.Task(Now, role: AgentTaskRole.Check, status: AgentTaskStatus.Working);
        var docs = Phase9Rows.Task(Now, role: AgentTaskRole.Docs, status: AgentTaskStatus.Blocked);
        var doneStage = Phase9Rows.Task(Now, cardId: cardId, role: AgentTaskRole.Plan, status: AgentTaskStatus.Succeeded);
        doneStage.Workspace = WorkspaceMode.Worktree;
        doneStage.WorktreeBranch = "plan";
        doneStage.LandRequestedAt = Now.AddMinutes(-2);
        var unlandedSibling = Phase9Rows.Task(Now, cardId: cardId, role: AgentTaskRole.Review, status: AgentTaskStatus.Blocked);
        unlandedSibling.Workspace = WorkspaceMode.Worktree;
        unlandedSibling.WorktreeBranch = "review";
        var running = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now);
        Bind(running);
        var stopped = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, Now);
        Bind(stopped);
        db.AgentTasks.AddRange(queued, check, docs, doneStage, unlandedSibling);
        db.AgentSessions.AddRange(running, stopped);
        db.AgentTaskEvents.AddRange(
            Event(queued.Id, AgentTaskEventType.Held, "held"),
            Event(queued.Id, AgentTaskEventType.Dispatched, "dispatched"),
            Event(queued.Id, AgentTaskEventType.Warning, "warning"),
            Event(docs.Id, AgentTaskEventType.Held, "other task"));
        db.AgentTaskLandRequests.AddRange(
            LandRequest(doneStage.Id, LandRequestState.Running, pending: true),
            LandRequest(unlandedSibling.Id, LandRequestState.Queued, pending: true));
        db.TranscriptEntries.AddRange(
            Entry(running.Id, 1, Now.AddMinutes(-1)),
            Entry(running.Id, 2, null),
            Entry(stopped.Id, 1, Now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AgentTaskPipelineStatusStore(db);

        (await store.ListOpenTasksAsync(default)).Select(t => t.Id).Order()
            .ShouldBe(new[] { queued.Id, docs.Id, unlandedSibling.Id }.Order());
        (await store.ListStagesOfOpenCardsAsync(default)).Select(t => t.Id).Order()
            .ShouldBe(new[] { queued.Id, doneStage.Id, unlandedSibling.Id }.Order());
        var open = (await store.ListOpenTasksAsync(default)).Single(t => t.Id == queued.Id);
        (open.RunnerId, open.RemoteWorktreePath, open.CardId).ShouldBe(("server2", "/w/queued", cardId));
        var cards = await store.LoadCardsAsync([cardId, Guid.NewGuid()], default);
        cards.Keys.ShouldBe([cardId]);
        cards[cardId].BoardId.ShouldBe(boardId);
        (await store.LoadBoardProjectsAsync([boardId], default)).Keys.ShouldBe([boardId]);
        (await store.ListActivePinsAsync(Now, default)).ShouldBeEmpty();

        (await store.CountLiveSessionsAsync("server2", default)).ShouldBe(1);
        (await store.CountLiveSessionsAsync("other", default)).ShouldBe(0);
        (await store.CountPendingLaunchesAsync("server2", default)).ShouldBe(1);

        (await store.ListHoldEventsAsync([queued.Id], default)).Select(e => (e.Type, e.Detail)).Order()
            .ShouldBe(new[] { (AgentTaskEventType.Held, (string?)"held"), (AgentTaskEventType.Dispatched, "dispatched") }.Order());
        (await store.ListRunningLandsAsync(default)).ShouldBe(
            [new AgentTaskPipelineRunningLandRow(doneStage.Id, doneStage.RepoPath, doneStage.WorkingDirectory, Now)]);
        (await store.LoadTitlesAsync([docs.Id], default)).ShouldBe(new Dictionary<Guid, string> { [docs.Id] = docs.Title });
        (await store.ListSiblingLandsAsync([cardId], default)).ShouldBe(
            [new AgentTaskPipelineSiblingLandRow(doneStage.Id, doneStage.Title, cardId, Now.AddMinutes(-2))]);
        (await store.ListActivityAsync([running.Id, queued.Id], default)).ShouldBe(
            [new AgentTaskPipelineActivityRow(running.Id, Now)], "an entry without a stamp counts with the time it was stored");
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    /// <summary>
    /// CARD-2940. mutation: drop the card filter, or any part of it. red: the first list. mutation: the filter also in the
    /// project list. red: the second.
    /// </summary>
    [Test]
    public async Task Stages_of_finished_cards_are_not_listed_but_their_projects_are()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var listed = new List<Guid>();
        var projects = new List<Guid>();
        foreach (var status in Enum.GetValues<CardStatus>())
        {
            var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, $"CARD-{(int)status:0000}");
            var card = await db.Cards.SingleAsync(c => c.Id == cardId);
            card.Status = status;
            projects.Add((await db.Boards.SingleAsync(b => b.Id == boardId)).ProjectId);
            var stage = Phase9Rows.Task(Now, cardId: cardId, role: AgentTaskRole.Plan, status: AgentTaskStatus.Succeeded);
            db.AgentTasks.AddRange(stage, Phase9Rows.Task(Now, cardId: cardId, role: AgentTaskRole.Docs));
            if (status is CardStatus.Backlog or CardStatus.InProgress or CardStatus.Review)
                listed.Add(stage.Id);
        }
        var (_, archivedId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0100");
        (await db.Cards.SingleAsync(c => c.Id == archivedId)).ArchivedAt = Now;
        var archivedStage = Phase9Rows.Task(Now, cardId: archivedId, role: AgentTaskRole.Code);
        db.AgentTasks.Add(archivedStage);
        var (emptyBoard, _) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0101");
        var emptyProject = (await db.Boards.SingleAsync(b => b.Id == emptyBoard)).ProjectId;
        db.AgentTasks.Local.Single(t => t.Id == listed[0]).ProjectId = emptyProject;
        await db.SaveChangesAsync();
        var store = new AgentTaskPipelineStatusStore(db);

        (await store.ListStagesOfOpenCardsAsync(default)).Select(t => t.Id).Order().ShouldBe(listed.Order());
        var all = await store.ListStageProjectIdsAsync(default);
        all.ShouldBeUnique();
        projects.ShouldBeSubsetOf(all);
        all.ShouldContain(emptyProject, "the project of the task itself counts too");
    }

    private static void Bind(AgentSession session)
    {
        session.RunnerId = "server2";
        session.RunnerStoreId = Guid.NewGuid();
        session.RunnerCwd = "/w";
    }

    private static AgentTaskEvent Event(Guid taskId, AgentTaskEventType type, string? detail) => new()
    {
        Id = Guid.NewGuid(), AgentTaskId = taskId, Type = type, Detail = detail, At = Now,
    };

    private static AgentTaskLandRequest LandRequest(Guid taskId, LandRequestState state, bool pending) => new()
    {
        Id = Guid.NewGuid(), TaskId = taskId, State = state, IsPending = pending, StartedAt = Now,
        RequestedAt = Now, LastEvaluatedAt = Now, LastProgressAt = Now,
    };

    private static TranscriptEntry Entry(Guid sessionId, long sequence, DateTime? stamp) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence, Kind = "Text", Text = "t",
        Timestamp = stamp, CreatedAt = Now,
    };
}
