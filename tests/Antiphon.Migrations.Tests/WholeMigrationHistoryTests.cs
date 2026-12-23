using System.Data.Common;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Migrations;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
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
            "IX_TranscriptEntries_AgentSessionId_EffectiveTimestamp",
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

    /// <summary>The proof behind <see cref="SharedMigrationModels"/>: reused migration objects give the SQL that EF's own give, twice.</summary>
    [Test]
    public void Shared_migration_models_generate_the_scripts_of_an_unchanged_context()
    {
        const string offline = "Host=localhost;Database=metadata_only";
        using var unshared = MigrationDatabase.OpenUnshared(offline);
        using var shared = MigrationDatabase.Open(offline);
        using var again = MigrationDatabase.Open(offline);
        var ids = unshared.Database.GetMigrations().ToArray();
        shared.Database.GetMigrations().ShouldBe(ids);
        var from = ids[^Math.Min(11, ids.Length)];

        foreach (var (start, end) in new[] { (from, ids[^1]), (ids[^1], from) })
        {
            var expected = unshared.GetService<IMigrator>().GenerateScript(start, end);
            expected.ShouldContain("__EFMigrationsHistory");
            shared.GetService<IMigrator>().GenerateScript(start, end).ShouldBe(expected);
            again.GetService<IMigrator>().GenerateScript(start, end).ShouldBe(expected);
        }
        again.GetService<IMigrationsAssembly>().CreateMigration(again.GetService<IMigrationsAssembly>().Migrations[from], again.Database.ProviderName!)
            .ShouldBeSameAs(shared.GetService<IMigrationsAssembly>().CreateMigration(shared.GetService<IMigrationsAssembly>().Migrations[from], shared.Database.ProviderName!));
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
        commands.AssertLedgerOnly();
        (await LedgerAsync(db, ct)).ShouldBe(history);
        (await CatalogAsync(db, ct)).ShouldBe(catalog);
        (await SeededDataAsync(db, id, ct)).ShouldBe(data);
    }

    [Test]
    public async Task Baseline_refuses_downgrade_before_changing_schema_or_history(CancellationToken ct)
    {
        var builder = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        Should.Throw<NotSupportedException>(() => new BaselineDownProbe().BuildDown(builder));
        builder.Operations.ShouldBeEmpty();

        await using var schema = await MigrationDatabase.CreateEmptyAsync(ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        await db.Database.MigrateAsync(db.Database.GetMigrations().First(), ct);
        var ledger = await LedgerAsync(db, ct);
        var catalog = await CatalogAsync(db, ct);

        await Should.ThrowAsync<NotSupportedException>(() => db.GetService<IMigrator>().MigrateAsync("0", ct));

        (await LedgerAsync(db, ct)).ShouldBe(ledger);
        (await CatalogAsync(db, ct)).ShouldBe(catalog);
    }

    [Test]
    public void Standing_quota_migration_adds_only_its_ledger_and_refuses_downgrade()
    {
        var migration = new AddSubscriptionQuotaObservations();
        migration.TargetModel.FindEntityType("Antiphon.Server.Domain.Entities.ReviewModelCacheEntry")
            .ShouldNotBeNull().GetTableName().ShouldBe("ReviewModelCacheEntries");
        migration.TargetModel.FindEntityType(typeof(SubscriptionQuotaObservation).FullName!)
            .ShouldNotBeNull().GetTableName().ShouldBe("SubscriptionQuotaObservations");
        var table = migration.UpOperations.OfType<CreateTableOperation>().ShouldHaveSingleItem();
        table.Name.ShouldBe("SubscriptionQuotaObservations");
        table.PrimaryKey.ShouldNotBeNull();
        table.PrimaryKey.Columns.ShouldBe(["BindingId", "Generation", "SlotAt"]);
        var retentionIndex = migration.UpOperations.OfType<CreateIndexOperation>().ShouldHaveSingleItem();
        retentionIndex.Table.ShouldBe(table.Name);
        retentionIndex.Columns.ShouldBe(["SlotAt"]);
        migration.UpOperations.Count.ShouldBe(2);

        var failure = Should.Throw<NotSupportedException>(() => { _ = migration.DownOperations; });
        failure.Message.ShouldContain("expanded schema");
    }

    private sealed class BaselineDownProbe : Baseline
    {
        public void BuildDown(MigrationBuilder builder) => base.Down(builder);
    }

    internal sealed class MigrationCommands : DbCommandInterceptor
    {
        private List<string> NonQueries { get; } = [];

        internal void AssertLedgerOnly()
        {
            // The provider ensures and locks the existing ledger even when there are no pending migrations.
            const string ensureLedger = """
                CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
                    "MigrationId" character varying(150) NOT NULL,
                    "ProductVersion" character varying(32) NOT NULL,
                    CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY ("MigrationId")
                );
                """;
            const string lockLedger = "LOCK TABLE \"__EFMigrationsHistory\" IN ACCESS EXCLUSIVE MODE";
            NonQueries.Select(sql => sql.Trim().ReplaceLineEndings("\n"))
                .Where(sql => sql != ensureLedger.ReplaceLineEndings("\n") && sql != lockLedger).ShouldBeEmpty();
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            NonQueries.Add(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    internal static Task<List<string>> LedgerAsync(AppDbContext db, CancellationToken ct) =>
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

    internal static Task<List<string>> CatalogAsync(AppDbContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<string>("""
            WITH namespaces AS (
                SELECT oid, nspname FROM pg_namespace
                WHERE nspname NOT IN ('pg_catalog', 'information_schema')
                    AND nspname NOT LIKE 'pg_toast%' AND nspname NOT LIKE 'pg_temp%'
            ), relations AS (
                SELECT c.oid, c.relkind,
                    CASE WHEN n.nspname = current_schema() THEN c.relname::text
                        ELSE format('%I.%I', n.nspname, c.relname) END AS relname
                FROM pg_class c JOIN namespaces n ON n.oid = c.relnamespace
                WHERE c.relkind IN ('r', 'p', 'f', 'v', 'm')
            ), tables AS (
                SELECT oid, relname FROM relations WHERE relkind IN ('r', 'p', 'f')
            ), entries AS (
                SELECT 'table:' || relname AS entry FROM tables
                UNION ALL
                SELECT 'column:' || relname || ':' || attname FROM tables
                JOIN pg_attribute a ON a.attrelid = oid WHERE (a.attnum > 0 OR a.attname = 'xmin') AND NOT a.attisdropped
                UNION ALL
                SELECT 'column-definition:' || relname || ':' || attname || ':' ||
                    format_type(a.atttypid, a.atttypmod) || ':' || a.attnotnull::text || ':' ||
                    coalesce(pg_get_expr(d.adbin, d.adrelid), '') || ':' ||
                    coalesce(quote_ident(cn.nspname) || '.' || quote_ident(co.collname), '') || ':' ||
                    a.attidentity::text || ':' || a.attgenerated::text
                FROM tables t JOIN pg_attribute a ON a.attrelid = t.oid
                LEFT JOIN pg_attrdef d ON d.adrelid = t.oid AND d.adnum = a.attnum
                LEFT JOIN pg_collation co ON co.oid = a.attcollation
                LEFT JOIN pg_namespace cn ON cn.oid = co.collnamespace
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
                SELECT 'sequence:' || format('%I.%I', n.nspname, c.relname) || ':' ||
                    concat_ws(':', format_type(s.seqtypid, NULL), s.seqstart, s.seqincrement,
                        s.seqmin, s.seqmax, s.seqcache, s.seqcycle)
                FROM pg_sequence s JOIN pg_class c ON c.oid = s.seqrelid
                JOIN namespaces n ON n.oid = c.relnamespace
                UNION ALL
                SELECT 'view:' || format('%I.%I', n.nspname, c.relname) || ':' ||
                    c.relkind::text || ':' || pg_get_viewdef(c.oid)
                FROM pg_class c JOIN namespaces n ON n.oid = c.relnamespace
                WHERE c.relkind IN ('v', 'm')
                UNION ALL
                SELECT 'function:' || format('%I.%I', n.nspname, p.proname) ||
                    '(' || pg_get_function_identity_arguments(p.oid) || '):' || pg_get_functiondef(p.oid)
                FROM pg_proc p JOIN namespaces n ON n.oid = p.pronamespace
                WHERE p.prokind IN ('f', 'p', 'w')
                UNION ALL
                SELECT 'extension:' || e.extname || ':' || n.nspname || ':' || e.extversion
                FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace
                UNION ALL
                SELECT 'trigger:' || relname || ':' || tgname || ':' || tgenabled::text
                FROM relations t JOIN pg_trigger g ON g.tgrelid = t.oid WHERE NOT g.tgisinternal
                UNION ALL
                SELECT 'trigger-definition:' || pg_get_triggerdef(g.oid)
                FROM relations t JOIN pg_trigger g ON g.tgrelid = t.oid WHERE NOT g.tgisinternal
            )
            SELECT entry AS "Value" FROM entries ORDER BY entry COLLATE "C"
            """).ToListAsync(ct);
}
