using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9HerdrLaneStoreTests
{
    [Test]
    public async Task Placement_edit_load_locks_and_reloads_the_tracked_agent_and_the_launch_reads_resolve_the_project()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "HLS-1");
        var projectId = db.Boards.Single(b => b.Id == boardId).ProjectId;
        var now = DateTime.UtcNow;
        var agent = new Agent { Id = Guid.NewGuid(), Name = "Lane store", Slug = "lane-store", HerdrTabLabel = "Old", CreatedAt = now, UpdatedAt = now };
        db.Agents.Add(agent);
        await db.SaveChangesAsync();
        // A stale tracked copy: the load must reload it under the lock.
        await using (var other = new AppDbContext(options))
        {
            await other.Agents.Where(a => a.Id == agent.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.HerdrTabLabel, "New"));
        }
        var store = new HerdrLaneStore(db);

        (await store.FindCardProjectAsync(cardId, default)).ShouldNotBeNull().Id.ShouldBe(projectId);
        (await store.FindBoardProjectAsync(boardId, default)).ShouldNotBeNull().Id.ShouldBe(projectId);
        (await store.FindProjectAsync(projectId, default)).ShouldNotBeNull().Id.ShouldBe(projectId);

        await using (var transaction = await new EfUnitOfWork(db).BeginAsync(default, joinExisting: false))
        {
            var locked = (await store.LoadForPlacementEditAsync(agent.Id, default)).ShouldNotBeNull();
            locked.ShouldBeSameAs(agent);
            locked.HerdrTabLabel.ShouldBe("New");
            db.Entry(locked).State.ShouldBe(EntityState.Unchanged);
            await using var probe = new AppDbContext(options);
            await using var probeTransaction = await probe.Database.BeginTransactionAsync();
            var refused = await Should.ThrowAsync<PostgresException>(() => probe.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM \"Agents\" WHERE \"Id\" = {agent.Id} FOR UPDATE NOWAIT"));
            refused.SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);
            (await store.LoadForPlacementEditAsync(Guid.NewGuid(), default)).ShouldBeNull();
            await transaction.CommitAsync(default);
        }
    }
}
