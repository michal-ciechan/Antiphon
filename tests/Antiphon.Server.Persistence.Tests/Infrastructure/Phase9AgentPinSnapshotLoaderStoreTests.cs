using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AgentPinSnapshotLoaderStoreTests
{
    [Test]
    public async Task Named_agents_join_their_state_and_active_pins_and_pool_agents_are_left_out()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        Agent Agent(string name, bool pool = false) => new() { Id = Guid.NewGuid(), Name = name, Slug = name, IsPoolDelegate = pool };
        AgentPinnedInstruction Pin(Agent owner, string text, bool revoked = false) => new()
        {
            Id = Guid.NewGuid(), AgentId = owner.Id, Text = text, CreatedAt = now, RevokedAt = revoked ? now : null,
        };
        var pinned = Agent("phase9-pinned");
        var fresh = Agent("phase9-fresh");
        var pool = Agent("phase9-pool", pool: true);
        var unasked = Agent("phase9-unasked");
        db.Agents.AddRange(pinned, fresh, pool, unasked);
        db.AgentPinnedInstructionStates.Add(new AgentPinnedInstructionState
        {
            AgentId = pinned.Id, Revision = 3, ConcurrencyToken = Guid.NewGuid(), ContentHash = "hash", FirstUsedAt = now,
            UpdatedAt = now,
        });
        var first = Pin(pinned, "first");
        var second = Pin(pinned, "second");
        db.AgentPinnedInstructions.AddRange(first, second, Pin(pinned, "revoked", revoked: true), Pin(pool, "pool"),
            Pin(unasked, "unasked"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AgentPinSnapshotLoaderStore(db);

        var rows = await store.ListSnapshotRowsAsync([pinned.Id, fresh.Id, pool.Id, Guid.NewGuid()], default);

        rows.Where(r => r.Id == pinned.Id).Select(r => (r.Revision, r.Hash, r.Pin!.Text)).OrderBy(r => r.Text)
            .ShouldBe([(3, "hash", "first"), (3, "hash", "second")]);
        rows.Single(r => r.Id == fresh.Id).ShouldBe(new Antiphon.Server.Application.Interfaces.AgentPinSnapshotRow(fresh.Id, null, null, null));
        rows.Count.ShouldBe(3);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
