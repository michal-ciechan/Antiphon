using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CardLifecycleTransitionsStoreTests
{
    [Test]
    public async Task Other_queued_cards_read_tracked_in_queue_then_creation_order()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, finished) = await Phase9Rows.BoardWithCardAsync(db, "CARD-9201");
        var later = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9202");
        var earlier = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9203");
        var unpositioned = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9204");
        var otherAgents = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9205");
        var now = DateTime.UtcNow;
        Agent NewAgent(string name) => new()
        {
            Id = Guid.NewGuid(), Name = name, Slug = name, WorkingDirectory = Path.GetTempPath(), CreatedAt = now, UpdatedAt = now,
        };
        var agent = NewAgent("phase9-lifecycle");
        var other = NewAgent("phase9-lifecycle-other");
        db.Agents.AddRange(agent, other);
        await db.SaveChangesAsync();
        void Assign(Guid cardId, Guid agentId, int? position)
        {
            var card = db.Cards.Local.Single(c => c.Id == cardId);
            card.AssignedAgentId = agentId;
            card.AgentQueuePosition = position;
        }
        Assign(finished, agent.Id, 1);
        Assign(later, agent.Id, 3);
        Assign(earlier, agent.Id, 2);
        Assign(unpositioned, agent.Id, null);
        Assign(otherAgents, other.Id, 1);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new CardLifecycleTransitionsStore(db);
        var remaining = await store.ReadOtherQueuedCardsAsync(agent.Id, finished, default);

        // PostgreSQL sorts a null position last in ascending order.
        remaining.Select(c => c.Id).ShouldBe([earlier, later, unpositioned]);
        remaining.ShouldAllBe(c => db.Entry(c).State == EntityState.Unchanged);
        (await store.ReadOtherQueuedCardsAsync(Guid.NewGuid(), finished, default)).ShouldBeEmpty();
    }
}
