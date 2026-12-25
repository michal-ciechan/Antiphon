using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>CARD-1729 Phase 9: <see cref="AgentReviewCheckpointStore"/>, the files-review checkpoint reads and add, against PostgreSQL.</summary>
[Category("Integration")]
public sealed class Phase9AgentReviewCheckpointStoreTests
{
    [Test]
    public async Task The_agent_and_its_newest_checkpoint_are_read_untracked_and_an_add_is_saved_by_the_context()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = DateTime.UtcNow;
        var agent = new Agent { Id = Guid.NewGuid(), Name = "checkpoints", Slug = "checkpoints", WorkingDirectory = "/w", CreatedAt = now, UpdatedAt = now };
        var other = new Agent { Id = Guid.NewGuid(), Name = "other", Slug = "other", CreatedAt = now, UpdatedAt = now };
        db.Agents.AddRange(agent, other);
        db.AgentReviewCheckpoints.AddRange(
            Checkpoint(agent.Id, "old", now.AddMinutes(-2)),
            Checkpoint(agent.Id, "new", now.AddMinutes(-1)),
            Checkpoint(other.Id, "other", now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AgentReviewCheckpointStore(db);

        (await store.FindAgentAsync(agent.Id, default))!.WorkingDirectory.ShouldBe("/w");
        (await store.FindAgentAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.LatestAsync(agent.Id, default))!.Reason.ShouldBe("new");
        (await store.LatestAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        store.AddCheckpoint(Checkpoint(agent.Id, "newest", now));
        await new EfUnitOfWork(db).SaveAsync(default);
        db.ChangeTracker.Clear();
        (await store.LatestAsync(agent.Id, default))!.Reason.ShouldBe("newest");
    }

    private static AgentReviewCheckpoint Checkpoint(Guid agentId, string reason, DateTime at) =>
        new() { Id = Guid.NewGuid(), AgentId = agentId, CommitSha = "abc", Reason = reason, CreatedAt = at };
}
