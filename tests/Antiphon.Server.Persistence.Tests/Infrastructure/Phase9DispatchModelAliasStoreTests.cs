using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9DispatchModelAliasStoreTests
{
    [Test]
    public async Task Agent_model_read_is_untracked_and_null_for_a_missing_agent_or_model()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = DateTime.UtcNow;
        Agent Agent(string name, string? model) => new()
        {
            Id = Guid.NewGuid(), Name = name, Slug = name, WorkingDirectory = "/w", Details = "phase9", ModelId = model,
            CreatedAt = now, UpdatedAt = now,
        };
        var pinned = Agent("alias-pinned", "gpt-5.5");
        var bare = Agent("alias-bare", null);
        db.Agents.AddRange(pinned, bare);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new DispatchModelAliasStore(db);

        (await store.FindAgentModelIdAsync(pinned.Id, default)).ShouldBe("gpt-5.5");
        (await store.FindAgentModelIdAsync(bare.Id, default)).ShouldBeNull();
        (await store.FindAgentModelIdAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
