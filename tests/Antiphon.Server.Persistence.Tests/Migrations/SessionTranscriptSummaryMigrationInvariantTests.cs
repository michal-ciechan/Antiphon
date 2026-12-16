using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

// CARD-2082 follow-up: a migration and model check, not a repository invariant. Its outcome depends only on
// server/Migrations, server/Infrastructure/Data and server/Domain, so the persistence-model-checks row of
// tests/impacted-classes.json selects it when those paths change instead of the Merge running it on every diff.
[Category("Integration")]
[NotInParallel]
public sealed class SessionTranscriptSummaryMigrationInvariantTests
{
    [Test]
    public void Summary_model_is_metadata_only_and_invalid_by_default()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=model_only").Options);
        var entity = db.Model.FindEntityType("Antiphon.Server.Domain.Entities.SessionTranscriptSummary");
        entity.ShouldNotBeNull("S2 adds durable metadata without transcript payloads");
        entity.GetProperties().Select(p => p.Name).Order().ShouldBe(new[] {
            "AgentSessionId", "SchemaVersion", "Valid", "NextBackfillAttemptAt", "Count", "NewestEffectiveTimestamp",
            "LastSequence", "LastEntryId", "LastKind", "LastTimestamp", "LastCreatedAt", "EndSequence", "EndTimestamp",
            "HasActivity", "HasNullTimestampActivity", "ActivityTimestamp", "LastTurnEndSequence", "LastTurnTitleSequence", "LastUserPromptSequence"
        }.Order());
        entity.FindPrimaryKey()!.Properties.Select(p => p.Name).ShouldBe(["AgentSessionId"]);
        entity.GetForeignKeys().Single().DeleteBehavior.ShouldBe(DeleteBehavior.Cascade);
        entity.FindProperty("Valid")!.GetDefaultValue().ShouldBe(false);
        entity.GetIndexes().ShouldContain(i => i.GetFilter() == "NOT \"Valid\" OR \"SchemaVersion\" <> 1");
    }

    [Test]
    public void Baseline_preserves_the_transcript_maintenance_SQL_and_refuses_downgrade()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=model_only", o => o.MigrationsAssembly(AppDbContext.MigrationsAssembly)).Options);
        var assembly = db.GetService<IMigrationsAssembly>();
        var baseline = assembly.Migrations.First();
        baseline.Key.ShouldEndWith("_Baseline");
        var migration = assembly.CreateMigration(baseline.Value, db.Database.ProviderName!);
        var sql = migration.UpOperations.OfType<SqlOperation>()
            .Single(op => op.Sql.Contains("CREATE FUNCTION c1915_insert()", StringComparison.Ordinal)).Sql;
        sql.ShouldContain("""CREATE TABLE "SessionTranscriptSummaryMaintenance" """.TrimEnd());
        sql.ShouldNotContain("UPDATE \"TranscriptEntries\"");
        sql.ShouldNotContain("DELETE FROM \"TranscriptEntries\"");
        sql.ShouldNotContain("INSERT INTO \"TranscriptEntries\"");
        sql.ShouldNotContain("\r");
        Should.Throw<NotSupportedException>(() => _ = migration.DownOperations);
    }
}
