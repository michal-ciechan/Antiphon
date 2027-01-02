using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

[Category("Integration")]
public sealed class TranscriptEffectiveTimeIndexMigrationTests
{
    private const string Target = "20261207030000_AddTranscriptEffectiveTimeIndex";

    [Test]
    public async Task Preset_adoption_flag_cannot_record_a_missing_index(CancellationToken ct)
    {
        await using var clone = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = clone.CreateDbContext();
        await db.Database.OpenConnectionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("""
            DROP INDEX "IX_TranscriptEntries_AgentSessionId_EffectiveTimestamp";
            SET antiphon.transcript_index_adopted = '1';
            """, ct);
        await db.Database.ExecuteSqlAsync($"DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = {Target}", ct);

        await db.Database.MigrateAsync(ct);

        await AssertIndexAndHistoryAsync(db, ct);
    }

    [Test]
    public async Task Adopting_in_one_schema_does_not_skip_the_build_in_another(CancellationToken ct)
    {
        await using var clone = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = clone.CreateDbContext();
        var predecessor = db.Database.GetMigrations().TakeWhile(id => id != Target).Last();
        var script = db.GetService<IMigrator>().GenerateScript(predecessor, Target, MigrationsSqlGenerationOptions.NoTransactions);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE SCHEMA second;
            CREATE TABLE second."TranscriptEntries" (LIKE public."TranscriptEntries");
            CREATE TABLE second."__EFMigrationsHistory" (LIKE public."__EFMigrationsHistory");
            """, ct);
        await db.Database.ExecuteSqlAsync($"DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = {Target}", ct);

        await db.Database.ExecuteSqlRawAsync(script, ct);
        await AssertIndexAndHistoryAsync(db, ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL search_path = second", ct);
        await db.Database.ExecuteSqlRawAsync(script, ct);
        await AssertIndexAndHistoryAsync(db, ct);
    }

    private static async Task AssertIndexAndHistoryAsync(AppDbContext db, CancellationToken ct)
    {
        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldContain(Target);
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT indexname::text AS "Value" FROM pg_indexes
            WHERE schemaname = current_schema() AND tablename = 'TranscriptEntries'
            """).ToListAsync(ct);
        indexes.ShouldContain("IX_TranscriptEntries_AgentSessionId_EffectiveTimestamp");
    }
}
