using System.Data.Common;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

[Category("Integration")]
public sealed class WholeMigrationHistoryTests
{
    [Test]
    public async Task Empty_database_migrates_to_the_current_model_and_catalog(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.CloneTipAsync();
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(db.Database.GetMigrations());
        db.Database.HasPendingModelChanges().ShouldBeFalse();

        var catalog = (await CatalogAsync(db, ct)).ToHashSet(StringComparer.Ordinal);
        var expected = new List<string>();
        foreach (var table in db.GetService<IDesignTimeModel>().Model.GetRelationalModel().Tables)
        {
            expected.Add($"table:{table.Name}");
            foreach (var column in table.Columns)
                expected.Add($"column:{table.Name}:{column.Name}");
            foreach (var key in table.UniqueConstraints)
                expected.Add($"constraint:{table.Name}:{key.Name}:true");
            foreach (var key in table.ForeignKeyConstraints)
                expected.Add($"constraint:{table.Name}:{key.Name}:true");
            foreach (var check in table.CheckConstraints)
                expected.Add($"constraint:{table.Name}:{check.Name}:true");
            foreach (var index in table.Indexes)
                expected.Add($"index:{table.Name}:{index.Name}:true");
        }

        expected.Add("table:SessionTranscriptSummaryMaintenance");
        expected.Add("column:SessionTranscriptSummaryMaintenance:Enabled");
        foreach (var index in new[]
        {
            "IX_TranscriptEntries_AgentSessionId_Uuid",
            "IX_TranscriptEntries_End_AgentSessionId_Sequence",
            "IX_TranscriptEntries_End_AgentSessionId_Timestamp",
            "IX_TranscriptEntries_AgentSessionId_Kind_Sequence",
        })
            expected.Add($"index:TranscriptEntries:{index}:true");

        var missing = expected.Where(row => !catalog.Contains(row)).ToArray();
        missing.ShouldBeEmpty();
        catalog.Where(row => (row.StartsWith("index:") || row.StartsWith("constraint:"))
            && row.EndsWith(":false")).ShouldBeEmpty();
        catalog.Where(row => row.StartsWith("trigger:")).Order(StringComparer.Ordinal).ShouldBe(new[]
        {
            "trigger:SessionTranscriptSummaryMaintenance:c1915_maintenance_row_only:O",
            "trigger:SessionTranscriptSummaryMaintenance:c1915_maintenance_transition:O",
            "trigger:TranscriptEntries:c1915_delete:O",
            "trigger:TranscriptEntries:c1915_truncate:O",
            "trigger:TranscriptEntries:c1915_update:O",
        });
    }

    [Test]
    public async Task Migrating_tip_again_preserves_history_catalog_and_data(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.CloneTipAsync();
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var id = Guid.NewGuid();
        db.AgentSessions.Add(new AgentSession
        {
            Id = id, DefinitionName = "migration-no-op", Cwd = "/synthetic",
            Status = SessionStatus.Stopped, CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(ct);

        var history = await LedgerAsync(db, ct);
        var catalog = await CatalogAsync(db, ct);
        var data = await SeededDataAsync(db, id, ct);
        (await db.Database.GetPendingMigrationsAsync(ct)).ShouldBeEmpty();
        var commands = new MigrationCommands();
        await using (var migrator = MigrationDatabase.Open(schema.ConnectionString, commands))
            await migrator.Database.MigrateAsync(ct);
        // The provider ensures and locks the existing ledger even when there are no pending migrations.
        const string ensureLedger = """
            CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
                "MigrationId" character varying(150) NOT NULL,
                "ProductVersion" character varying(32) NOT NULL,
                CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY ("MigrationId")
            );
            """;
        const string lockLedger = "LOCK TABLE \"__EFMigrationsHistory\" IN ACCESS EXCLUSIVE MODE";
        commands.NonQueries.Select(sql => sql.Trim().ReplaceLineEndings("\n"))
            .Where(sql => sql != ensureLedger.ReplaceLineEndings("\n") && sql != lockLedger).ShouldBeEmpty();
        (await LedgerAsync(db, ct)).ShouldBe(history);
        (await CatalogAsync(db, ct)).ShouldBe(catalog);
        (await SeededDataAsync(db, id, ct)).ShouldBe(data);
    }

    private sealed class MigrationCommands : DbCommandInterceptor
    {
        internal List<string> NonQueries { get; } = [];

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            NonQueries.Add(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static Task<List<string>> LedgerAsync(AppDbContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<string>("""
            SELECT to_jsonb(h)::text AS "Value" FROM "__EFMigrationsHistory" h ORDER BY "MigrationId"
            """).ToListAsync(ct);

    private static Task<List<string>> SeededDataAsync(AppDbContext db, Guid id, CancellationToken ct) =>
        db.Database.SqlQuery<string>($"""
            SELECT 'session:' || to_jsonb(s)::text AS "Value" FROM "AgentSessions" s WHERE "Id" = {id}
            UNION ALL
            SELECT 'maintenance:' || to_jsonb(m)::text FROM "SessionTranscriptSummaryMaintenance" m
            ORDER BY "Value"
            """).ToListAsync(ct);

    private static Task<List<string>> CatalogAsync(AppDbContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<string>("""
            WITH tables AS (
                SELECT c.oid, c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = current_schema() AND c.relkind IN ('r', 'p')
            ), entries AS (
                SELECT 'table:' || relname AS entry FROM tables
                UNION ALL
                SELECT 'column:' || relname || ':' || attname FROM tables
                JOIN pg_attribute a ON a.attrelid = oid WHERE (a.attnum > 0 OR a.attname = 'xmin') AND NOT a.attisdropped
                UNION ALL
                SELECT 'column-definition:' || relname || ':' || attname || ':' ||
                    format_type(a.atttypid, a.atttypmod) || ':' || a.attnotnull::text || ':' ||
                    coalesce(pg_get_expr(d.adbin, d.adrelid), '')
                FROM tables t JOIN pg_attribute a ON a.attrelid = t.oid
                LEFT JOIN pg_attrdef d ON d.adrelid = t.oid AND d.adnum = a.attnum
                WHERE (a.attnum > 0 OR a.attname = 'xmin') AND NOT a.attisdropped
                UNION ALL
                SELECT 'constraint:' || relname || ':' || conname || ':' || convalidated::text
                FROM tables t JOIN pg_constraint c ON c.conrelid = t.oid
                UNION ALL
                SELECT 'constraint-definition:' || relname || ':' || conname || ':' || pg_get_constraintdef(c.oid)
                FROM tables t JOIN pg_constraint c ON c.conrelid = t.oid
                UNION ALL
                SELECT 'index:' || t.relname || ':' || c.relname || ':' || i.indisvalid::text
                FROM tables t JOIN pg_index i ON i.indrelid = t.oid JOIN pg_class c ON c.oid = i.indexrelid
                UNION ALL
                SELECT 'index-definition:' || pg_get_indexdef(i.indexrelid)
                FROM tables t JOIN pg_index i ON i.indrelid = t.oid JOIN pg_class c ON c.oid = i.indexrelid
                UNION ALL
                SELECT 'trigger:' || relname || ':' || tgname || ':' || tgenabled::text
                FROM tables t JOIN pg_trigger g ON g.tgrelid = t.oid WHERE NOT g.tgisinternal
                UNION ALL
                SELECT 'trigger-definition:' || pg_get_triggerdef(g.oid)
                FROM tables t JOIN pg_trigger g ON g.tgrelid = t.oid WHERE NOT g.tgisinternal
            )
            SELECT entry AS "Value" FROM entries ORDER BY entry COLLATE "C"
            """).ToListAsync(ct);
}
