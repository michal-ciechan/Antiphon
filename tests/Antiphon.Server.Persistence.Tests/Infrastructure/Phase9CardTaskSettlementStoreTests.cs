using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CardTaskSettlementStoreTests
{
    [Test]
    public async Task Open_bound_tasks_closed_cards_and_brief_status_read_as_the_settlement_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-9121");
        var openCard = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9122");
        var archivedCard = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9123");
        var card = await db.Cards.FindAsync(cardId);
        card!.Status = CardStatus.Done;
        (await db.Cards.FindAsync(archivedCard))!.ArchivedAt = DateTime.UtcNow;
        var now = DateTime.UtcNow;
        var later = Phase9Rows.Task(now.AddMinutes(2), cardId: cardId, status: AgentTaskStatus.Queued);
        var earlier = Phase9Rows.Task(now, cardId: cardId, status: AgentTaskStatus.Working);
        var settled = Phase9Rows.Task(now, cardId: cardId, status: AgentTaskStatus.Succeeded);
        var check = Phase9Rows.Task(now, cardId: cardId, role: AgentTaskRole.Check, status: AgentTaskStatus.Working);
        var other = Phase9Rows.Task(now.AddMinutes(1), cardId: openCard, status: AgentTaskStatus.Blocked);
        var unbound = Phase9Rows.Task(now, status: AgentTaskStatus.Dispatched);
        db.AgentTasks.AddRange(later, earlier, settled, check, other, unbound);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        db.AgentSessions.Add(session);
        var marker = "[task abcd1234]";
        SessionQueuedMessage Message(long sequence, QueuedMessageOrigin origin, QueuedMessageStatus status, DateTime created,
            string body) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = sequence, Origin = origin, Status = status,
            CreatedAt = created, Body = body,
        };
        db.SessionQueuedMessages.AddRange(
            Message(1, QueuedMessageOrigin.Delegation, QueuedMessageStatus.Canceled, now.AddMinutes(-5), "old " + marker),
            Message(2, QueuedMessageOrigin.Channel, QueuedMessageStatus.Pending, now, "chat " + marker),
            Message(3, QueuedMessageOrigin.Delegation, QueuedMessageStatus.Sent, now, "brief " + marker),
            Message(4, QueuedMessageOrigin.Delegation, QueuedMessageStatus.Pending, now, "later " + marker));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new CardTaskSettlementStore(db);

        (await store.ListOpenBoundTasksAsync(cardId, default)).Select(t => t.Id).ShouldBe([earlier.Id, later.Id]);
        (await store.ListOpenCardBoundTasksAsync(default)).Select(t => t.Id).ShouldBe([earlier.Id, other.Id, later.Id]);
        (await store.MapClosedCardsAsync([cardId, openCard, archivedCard], default)).Keys.Order()
            .ShouldBe(new[] { cardId, archivedCard }.Order());
        (await store.FindBriefStatusAsync(session.Id, marker, null, default)).ShouldBe(QueuedMessageStatus.Canceled);
        (await store.FindBriefStatusAsync(session.Id, marker, now, default)).ShouldBe(QueuedMessageStatus.Sent);
        (await store.FindBriefStatusAsync(session.Id, "[task ffffffff]", null, default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        store.AddEvent(new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = earlier.Id, Type = AgentTaskEventType.Warning,
            Detail = "left running", At = now });
        await new EfUnitOfWork(db).SaveAsync(default);
        db.AgentTaskEvents.Count(e => e.AgentTaskId == earlier.Id).ShouldBe(1);
        store.PromptSpans.ShouldBeOfType<TranscriptPromptSpanStore>();
    }
}
