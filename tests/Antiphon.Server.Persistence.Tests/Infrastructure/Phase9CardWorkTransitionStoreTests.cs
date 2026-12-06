using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CardWorkTransitionStoreTests
{
    [Test]
    public async Task Candidates_bound_tasks_and_move_revisions_filter_as_the_sweep_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, candidate) = await Phase9Rows.BoardWithCardAsync(db, "CARD-9131");
        var unbound = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9132");
        var specialistOnly = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9133");
        var done = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9134");
        var archived = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9135");
        var owned = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9136");
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        db.AgentSessions.Add(session);
        (await db.Cards.FindAsync(done))!.Status = CardStatus.Done;
        (await db.Cards.FindAsync(archived))!.ArchivedAt = now;
        (await db.Cards.FindAsync(owned))!.OwnerSessionId = session.Id;
        var bound = Phase9Rows.Task(now, cardId: candidate, role: AgentTaskRole.Code, status: AgentTaskStatus.Working);
        db.AgentTasks.AddRange(bound,
            Phase9Rows.Task(now, cardId: candidate, role: AgentTaskRole.Check, status: AgentTaskStatus.Working),
            Phase9Rows.Task(now, cardId: specialistOnly, role: AgentTaskRole.Distill),
            Phase9Rows.Task(now, cardId: done), Phase9Rows.Task(now, cardId: archived), Phase9Rows.Task(now, cardId: owned));
        CardRevision Revision(Guid cardId, int number, CardRevisionKind kind, DateTime at) => new()
        {
            Id = Guid.NewGuid(), CardId = cardId, RevisionNumber = number, Kind = kind, EditedBy = "operator", CreatedAt = at,
        };
        var move = Revision(candidate, 1, CardRevisionKind.Move, now);
        var reopen = Revision(candidate, 2, CardRevisionKind.Reopen, now.AddMinutes(1));
        db.CardRevisions.AddRange(move, reopen, Revision(candidate, 3, CardRevisionKind.ContentEdit, now.AddMinutes(2)),
            Revision(unbound, 1, CardRevisionKind.Move, now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new CardWorkTransitionStore(db);

        var candidates = await store.ListCandidatesAsync(default);
        candidates.Select(c => (c.Id, c.Identifier, c.Status)).ShouldBe([(candidate, "CARD-9131", CardStatus.Backlog)]);
        var tasks = await store.ListBoundTasksAsync([candidate, specialistOnly], default);
        tasks.ShouldHaveSingleItem().ShouldBe(new(bound.Id, candidate, AgentTaskRole.Code, AgentModelLevel.Medium,
            AgentTaskStatus.Working, bound.DispatchedAt, bound.CompletedAt));
        (await store.ListMoveRevisionsAsync([candidate], default)).Select(r => r.CreatedAt).Order()
            .ShouldBe([move.CreatedAt, reopen.CreatedAt]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
