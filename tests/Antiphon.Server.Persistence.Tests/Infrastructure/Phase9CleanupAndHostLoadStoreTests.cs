using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CleanupAndHostLoadStoreTests
{
    [Test]
    public async Task Cleanup_locking_reads_hold_card_and_task_until_rollback()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (_, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-1729");
        var task = Phase9Rows.Task(DateTime.UtcNow, cardId: cardId);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        var store = new CardWorktreeExecutorStore(db, new CardWorktreeMirrorCleanupStore(db));
        await using var transaction = await new EfUnitOfWork(db).BeginAsync(default);
        (await store.LockCardAsync(cardId, default)).Id.ShouldBe(cardId);
        (await store.LockTaskAsync(task.Id, default)).CardId.ShouldBe(cardId);

        await using var connection = new NpgsqlConnection(schema.ConnectionString);
        await connection.OpenAsync();
        await using var competing = connection.CreateCommand();
        competing.CommandText = """SELECT 1 FROM "Cards" WHERE "Id" = @id FOR UPDATE NOWAIT""";
        competing.Parameters.AddWithValue("id", cardId);
        (await Should.ThrowAsync<PostgresException>(() => competing.ExecuteScalarAsync())).SqlState
            .ShouldBe(PostgresErrorCodes.LockNotAvailable);
        competing.CommandText = """SELECT 1 FROM "AgentTasks" WHERE "Id" = @id FOR UPDATE NOWAIT""";
        competing.Parameters[0].Value = task.Id;
        (await Should.ThrowAsync<PostgresException>(() => competing.ExecuteScalarAsync())).SqlState
            .ShouldBe(PostgresErrorCodes.LockNotAvailable);

        await transaction.RollbackAsync(default);
        (await competing.ExecuteScalarAsync()).ShouldBe(1);
    }

    [Test]
    public async Task Ingest_store_stages_cursor_and_matches_composite_identities()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var reader = new AppDbContext(options);
        var store = new HostLoadIngestStore(writer);
        var observer = new HostLoadIngestStore(reader);
        var unit = new EfUnitOfWork(writer);
        var source = Guid.NewGuid();
        var boot = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using var transaction = await unit.BeginAsync(default);
        store.AddIdentity(new HostLoadSampleIdentity
        {
            RunnerStoreId = source, BootId = boot, Sequence = 1, PayloadHash = "hash", IngestedAt = now,
        });
        store.AddCursor(new HostLoadIngestCursor { RunnerId = "desktop", RunnerStoreId = source, CommittedAt = now });
        await unit.SaveAsync(default);
        (await observer.FindCursorAsync("desktop", default)).ShouldBeNull();
        await transaction.CommitAsync(default);

        (await observer.FindCursorAsync("desktop", default))!.RunnerStoreId.ShouldBe(source);
        (await observer.FindIdentitiesAsync([(source, Guid.NewGuid(), 1), (source, boot, 1), (source, boot, 1)], default))
            .ShouldHaveSingleItem().PayloadHash.ShouldBe("hash");
    }
}
