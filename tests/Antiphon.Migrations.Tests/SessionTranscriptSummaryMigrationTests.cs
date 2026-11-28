using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

[Category("Integration")]
[Category("Slow")]
[NotInParallel]
[MigrationTarget("20261114063858_AddSessionTranscriptSummaries", needsPredecessor: true)]
public sealed class SessionTranscriptSummaryMigrationTests
{

    [Test]
    public async Task Validity_requires_every_invalidation_trigger()
    {
        using var metadata = Metadata();
        var current = Current(metadata);
        var names = metadata.Database.GetMigrations().ToArray();
        var predecessor = names[Array.IndexOf(names, current) - 1];
        // A fresh predecessor is the subject: never rewind a durable tip clone.
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(current, default);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        await using (var blocker = new NpgsqlConnection(schema.ConnectionString))
        {
            await blocker.OpenAsync();
            await using var transaction = await blocker.BeginTransactionAsync();
            await using var command = new NpgsqlCommand("LOCK TABLE \"TranscriptEntries\" IN ROW EXCLUSIVE MODE", blocker, transaction);
            await command.ExecuteNonQueryAsync();
            var error = await Should.ThrowAsync<InvalidOperationException>(() => db.GetService<IMigrator>().MigrateAsync(current));
            var postgres = error.InnerException.ShouldBeOfType<PostgresException>();
            postgres.SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);
            (await db.Database.GetAppliedMigrationsAsync()).ShouldNotContain(current);
            (await db.Database.SqlQueryRaw<bool>("SELECT to_regclass('\"SessionTranscriptSummaries\"') IS NULL AS \"Value\"").SingleAsync()).ShouldBeTrue();
            await transaction.RollbackAsync();
        }
        await db.GetService<IMigrator>().MigrateAsync(current);
        await db.GetService<IMigrator>().MigrateAsync(current); // complete install is idempotent
        (await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM pg_trigger WHERE tgrelid='\"TranscriptEntries\"'::regclass AND tgname LIKE 'c1915_%' AND NOT tgisinternal").SingleAsync()).ShouldBe(3, "all UPDATE/DELETE/TRUNCATE guards are installed while append maintenance is off");
        (await db.Database.SqlQueryRaw<string>("SELECT string_agg(tgname,',' ORDER BY tgname) AS \"Value\" FROM pg_trigger WHERE tgrelid='\"TranscriptEntries\"'::regclass AND tgname LIKE 'c1915_%' AND NOT tgisinternal").SingleAsync()).ShouldBe("c1915_delete,c1915_truncate,c1915_update");
        (await db.Database.SqlQueryRaw<bool>("SELECT \"Enabled\" AS \"Value\" FROM \"SessionTranscriptSummaryMaintenance\" WHERE \"Id\"").SingleAsync()).ShouldBeFalse();
        (await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM pg_trigger WHERE tgrelid='\"TranscriptEntries\"'::regclass AND tgname='c1915_insert'").SingleAsync()).ShouldBe(0);
        await SessionTranscriptSummaryMigrationFixture.SetMaintenanceAsync(db, true);
        (await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM pg_trigger WHERE tgrelid='\"TranscriptEntries\"'::regclass AND tgname LIKE 'c1915_%' AND NOT tgisinternal").SingleAsync()).ShouldBe(4, "activation installs the append guard before any summary can be published valid");
        (await db.Database.SqlQueryRaw<string>("SELECT string_agg(tgname,',' ORDER BY tgname) AS \"Value\" FROM pg_trigger WHERE tgrelid='\"TranscriptEntries\"'::regclass AND tgname LIKE 'c1915_%' AND NOT tgisinternal").SingleAsync()).ShouldBe("c1915_delete,c1915_insert,c1915_truncate,c1915_update");
        (await db.Database.SqlQueryRaw<string>("SELECT tgenabled::text AS \"Value\" FROM pg_trigger WHERE tgrelid='\"TranscriptEntries\"'::regclass AND tgname='c1915_insert'").SingleAsync()).ShouldBe("O");
        var id = Guid.NewGuid();
        db.AgentSessions.Add(new AgentSession { Id = id, DefinitionName = "c1915-migration", Cwd = "/synthetic", Status = SessionStatus.Stopped, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO \"TranscriptEntries\" (\"Id\",\"AgentSessionId\",\"Sequence\",\"Kind\",\"CreatedAt\") VALUES ({Guid.NewGuid()},{id},1,'AssistantText',now())");
        (await ValidAsync(db, id)).ShouldBeFalse("missing summaries are invalid placeholders, never invented exact counts");
        foreach (var mutation in new[] {
            "UPDATE \"TranscriptEntries\" SET \"Text\"='changed without count/sequence change' WHERE \"AgentSessionId\"=@id",
            "DELETE FROM \"TranscriptEntries\" WHERE \"AgentSessionId\"=@id",
            "TRUNCATE TABLE \"TranscriptEntries\" CASCADE"
        })
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"SessionTranscriptSummaries\" SET \"Valid\"=true WHERE \"AgentSessionId\"={id}");
            await db.Database.ExecuteSqlRawAsync(mutation, new NpgsqlParameter("id", id));
            (await ValidAsync(db, id)).ShouldBeFalse(mutation);
        }
        await Should.ThrowAsync<NotSupportedException>(() => db.GetService<IMigrator>().MigrateAsync(predecessor));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain(current);
        await db.AgentSessions.Where(s => s.Id == id).ExecuteDeleteAsync();
        (await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM \"SessionTranscriptSummaries\"").SingleAsync()).ShouldBe(0, "session cascade must not recreate a summary");
    }

    private static Task<bool> ValidAsync(AppDbContext db, Guid id) => db.Database.SqlQueryRaw<bool>(
        "SELECT \"Valid\" AS \"Value\" FROM \"SessionTranscriptSummaries\" WHERE \"AgentSessionId\"=@id", new NpgsqlParameter("id", id)).SingleAsync();
    internal static AppDbContext Metadata() => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=metadata_only").Options);
    internal static string Current(AppDbContext db)
    {
        var current = db.Database.GetMigrations().SingleOrDefault(n => n.EndsWith("_AddSessionTranscriptSummaries", StringComparison.Ordinal));
        current.ShouldNotBeNull("the additive summary migration must be discoverable");
        return current;
    }
}
