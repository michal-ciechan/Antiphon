using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9HomeTaskStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Card_bound_owner_and_unbound_reads_filter_and_project_as_the_service_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, open) = await Phase9Rows.BoardWithCardAsync(db, "HOME-1");
        var archived = await Phase9Rows.AddCardAsync(db, boardId, "HOME-2");
        var recentDone = await Phase9Rows.AddCardAsync(db, boardId, "HOME-3");
        var oldDone = await Phase9Rows.AddCardAsync(db, boardId, "HOME-4");
        var doneSince = At.AddDays(-7);
        var ownerSession = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        db.AgentSessions.Add(ownerSession);
        var session = ownerSession.Id;
        foreach (var card in db.Cards.ToList())
        {
            if (card.Id == archived) card.ArchivedAt = At;
            if (card.Id == recentDone) { card.Status = CardStatus.Done; card.CompletedAt = doneSince; }
            if (card.Id == oldDone) { card.Status = CardStatus.Canceled; card.CompletedAt = doneSince.AddSeconds(-1); }
            if (card.Id == open) card.OwnerSessionId = session;
        }
        var bound = Phase9Rows.Task(At, cardId: open, role: AgentTaskRole.Code, status: AgentTaskStatus.Working);
        var check = Phase9Rows.Task(At, cardId: open, role: AgentTaskRole.Check, status: AgentTaskStatus.Working);
        var unboundOpen = Phase9Rows.Task(At, status: AgentTaskStatus.Queued);
        unboundOpen.CompletedAt = null;
        var unboundRecent = Phase9Rows.Task(At, status: AgentTaskStatus.Failed);
        unboundRecent.CompletedAt = doneSince;
        var unboundOld = Phase9Rows.Task(At, status: AgentTaskStatus.Succeeded);
        unboundOld.CompletedAt = doneSince.AddSeconds(-1);
        var unboundCheck = Phase9Rows.Task(At, role: AgentTaskRole.Check, status: AgentTaskStatus.Queued);
        db.AgentTasks.AddRange(bound, check, unboundOpen, unboundRecent, unboundOld, unboundCheck);
        Agent Agent(string name, string? key) => new()
        {
            Id = Guid.NewGuid(), Name = name, Slug = name, WorkingDirectory = "/w", Details = "phase9",
            PersistentSessionId = key, CreatedAt = At, UpdatedAt = At,
        };
        var owner = Agent("home-owner", session.ToString("D"));
        db.Agents.AddRange(owner, Agent("home-other", Guid.NewGuid().ToString("D")), Agent("home-none", null));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new HomeTaskStore(db);

        var cards = await store.ListCardsAsync(doneSince, default);
        cards.Select(c => c.Id).Order().ShouldBe(new[] { open, recentDone }.Order());
        var row = cards.Single(c => c.Id == open);
        row.Identifier.ShouldBe("HOME-1");
        row.OwnerSessionId.ShouldBe(session);
        row.WorkflowRunStatus.ShouldBeNull();
        row.StageName.ShouldBeNull();
        row.AssignedAgentDirectory.ShouldBeNull();
        row.WorktreePath.ShouldBeNull();

        var boundRows = await store.ListBoundTasksAsync(default);
        boundRows.Select(t => t.TaskId).ShouldBe([bound.Id]);
        boundRows[0].CardId.ShouldBe(open);
        boundRows[0].Role.ShouldBe(AgentTaskRole.Code);

        var owners = await store.ListOwnerAgentsAsync([session.ToString("D")], default);
        owners.ShouldBe([new HomeTaskOwnerAgentRow(owner.Id, session.ToString("D"))]);

        (await store.ListUnboundTasksAsync(doneSince, default)).Select(t => t.Id).Order()
            .ShouldBe(new[] { unboundOpen.Id, unboundRecent.Id }.Order());
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
