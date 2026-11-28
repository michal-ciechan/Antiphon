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
using Antiphon.Tests.Application;

namespace Antiphon.Tests.Invariants;

[Category("Integration")]
[Category("Slow")]
[Category("RepositoryInvariant")]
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
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=model_only").Options);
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
