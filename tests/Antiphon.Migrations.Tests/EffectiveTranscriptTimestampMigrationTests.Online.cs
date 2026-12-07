using System.Data.Common;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Postgres;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

public sealed partial class EffectiveTranscriptTimestampMigrationTests
{
    private const string Target = "20261207030000_AddTranscriptEffectiveTimeIndex";
    private const string CleanupName = IndexName + "_invalid";
    private const string AlternateName = "operator_transcript_effective_time";
    private const string Procedure = "docs/database-migrations.md#transcript-effective-time-index";
    private const string PrebuildSql = $"""
        CREATE INDEX CONCURRENTLY "{IndexName}"
        ON "TranscriptEntries" ("AgentSessionId", (COALESCE("Timestamp", "CreatedAt")));
        """;

    [Test]
    public async Task Small_table_migrates_and_downgrades_transactionally_without_changing_rows(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        var capture = new MigrationCommands();
        await using var db = MigrationDatabase.Open(schema.ConnectionString, capture);
        var data = await SeedAsync(db, 0, ct);
        var before = await ObservePredecessorAsync(db, ct);
        var queries = new QueryCapture();
        await using var reader = MigrationDatabase.Open(schema.ConnectionString, queries);
        await using var services = BuildLoaderServices(schema.ConnectionString, queries);
        await AssertExactReadsAsync(reader, services, queries, data, ct);

        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Target, ct);
        var installed = await AssertInstalledAsync(db, before, ct);
        await AssertExactReadsAsync(reader, services, queries, data, ct);
        capture.Commands.Where(c => c.Sql.Contains("CREATE INDEX ", StringComparison.Ordinal))
            .ShouldHaveSingleItem().Transactional.ShouldBeTrue();

        capture.Commands.Clear();
        await migrator.MigrateAsync(Target, ct);
        (await AssertInstalledAsync(db, before, ct)).Oid.ShouldBe(installed.Oid);
        capture.Commands.ShouldNotContain(c => c.Sql.Contains(IndexName, StringComparison.Ordinal));

        await migrator.MigrateAsync(before.Ledger[^1], ct);
        (await ReadIndexAsync(db, IndexName, ct)).ShouldBe(installed);
        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(before.Ledger);
        (await WholeMigrationHistoryTests.CatalogAsync(db, ct)).Where(row => !row.Contains(IndexName, StringComparison.Ordinal))
            .ShouldBe(before.Catalog);
        (await ReadRowsDigestAsync(db, ct)).ShouldBe(before.RowDigest);
        await AssertExactReadsAsync(reader, services, queries, data, ct);

        await migrator.MigrateAsync(Target, ct);
        (await AssertInstalledAsync(db, before, ct)).ShouldBe(installed);
    }

    [Test]
    public async Task Valid_prebuild_completes_without_index_ddl_while_maintenance_lock_is_held(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        var capture = new MigrationCommands();
        await using var db = MigrationDatabase.Open(schema.ConnectionString, capture);
        await SeedAsync(db, 0, ct);
        var before = await ObservePredecessorAsync(db, ct);
        await using var operatorConnection = await ConnectAsync(schema.ConnectionString, ct);
        await ExecuteAsync(operatorConnection, PrebuildSql, ct);
        var prebuilt = (await ReadIndexAsync(db, IndexName, ct)).ShouldNotBeNull();

        await ExecuteAsync(operatorConnection, """
            CREATE FUNCTION observe_index_ddl() RETURNS event_trigger LANGUAGE plpgsql AS $ddl$
            BEGIN
                RAISE EXCEPTION 'Unexpected index DDL during prebuilt activation: %', tg_tag;
            END;
            $ddl$;
            CREATE EVENT TRIGGER observe_index_ddl ON ddl_command_end
                WHEN TAG IN ('CREATE INDEX', 'ALTER INDEX', 'DROP INDEX')
                EXECUTE FUNCTION observe_index_ddl();
            """, ct);

        await db.Database.OpenConnectionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SET lock_timeout = '2s';", ct);
        capture.Commands.Clear();
        await using (var maintenance = await operatorConnection.BeginTransactionAsync(ct))
        {
            await ExecuteAsync(operatorConnection, """LOCK TABLE "TranscriptEntries" IN SHARE UPDATE EXCLUSIVE MODE;""", ct);
            await db.GetService<IMigrator>().MigrateAsync(Target, ct);
            // The lock is still held when EF returns.
            (await ReadIndexAsync(db, IndexName, ct)).ShouldBe(prebuilt);
            await maintenance.RollbackAsync(ct);
        }

        capture.Commands.Where(c => c.Sql.Contains(IndexName, StringComparison.Ordinal))
            .ShouldHaveSingleItem().Transactional.ShouldBeTrue();
        await ExecuteAsync(operatorConnection, "DROP EVENT TRIGGER observe_index_ddl; DROP FUNCTION observe_index_ddl();", ct);
        (await AssertInstalledAsync(db, before, ct)).Oid.ShouldBe(prebuilt.Oid);
    }

    [Test]
    public async Task Above_inline_limit_requires_operator_prebuild_and_keeps_it_on_downgrade(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        var capture = new MigrationCommands();
        await using var db = MigrationDatabase.Open(schema.ConnectionString, capture);
        await SeedAsync(db, 0, ct);
        var before = await ObservePredecessorAsync(db, ct);
        await db.Database.OpenConnectionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SET antiphon.transcript_index_inline_rows = '0';", ct);
        var migrator = db.GetService<IMigrator>();

        var error = await Should.ThrowAsync<PostgresException>(() => migrator.MigrateAsync(Target, ct));
        error.MessageText.ShouldContain("above the inline limit");
        error.MessageText.ShouldContain(Procedure);
        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(before.Ledger);
        (await ReadIndexAsync(db, IndexName, ct)).ShouldBeNull();
        capture.Commands.ShouldNotContain(c => !c.Transactional && c.Sql.Contains(IndexName, StringComparison.Ordinal));

        await using var operatorConnection = await ConnectAsync(schema.ConnectionString, ct);
        await ExecuteAsync(operatorConnection, PrebuildSql, ct);
        await migrator.MigrateAsync(Target, ct);
        var installed = await AssertInstalledAsync(db, before, ct);
        await migrator.MigrateAsync(before.Ledger[^1], ct);
        (await ReadIndexAsync(db, IndexName, ct)).ShouldBe(installed);
        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(before.Ledger);
    }

    [Test]
    public async Task Equivalent_index_with_another_name_is_adopted(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        await SeedAsync(db, 0, ct);
        await using var connection = await ConnectAsync(schema.ConnectionString, ct);
        await ExecuteAsync(connection, PrebuildSql.Replace(IndexName, AlternateName, StringComparison.Ordinal), ct);
        var prebuilt = (await ReadIndexAsync(db, AlternateName, ct)).ShouldNotBeNull();
        prebuilt.ShapeMatches.ShouldBeTrue();
        prebuilt.Valid.ShouldBeTrue();
        prebuilt.Ready.ShouldBeTrue();
        prebuilt.Live.ShouldBeTrue();
        var before = await ObservePredecessorAsync(db, ct);

        await db.GetService<IMigrator>().MigrateAsync(Target, ct);

        (await ReadIndexAsync(db, AlternateName, ct)).ShouldBe(prebuilt);
        (await ReadIndexAsync(db, IndexName, ct)).ShouldBeNull();
        (await WholeMigrationHistoryTests.CatalogAsync(db, ct)).ShouldBe(before.Catalog);
        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(before.Ledger.Append(Target));
        (await ReadRowsDigestAsync(db, ct)).ShouldBe(before.RowDigest);
    }

    [Test]
    public async Task Physically_large_heap_is_refused_after_rows_are_deleted(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "TranscriptEntries" SET (autovacuum_enabled = false);""", ct);
        await SeedAsync(db, 40_000, ct);
        await db.Database.ExecuteSqlRawAsync("""
            DELETE FROM "TranscriptEntries" WHERE "Timestamp" < {0};
            """, [At], ct);
        (await db.TranscriptEntries.CountAsync(ct)).ShouldBe(10);
        (await db.Database.SqlQuery<long>(
                $"""SELECT pg_relation_size('"TranscriptEntries"') AS "Value" """).SingleAsync(ct))
            .ShouldBeGreaterThan(8 * 1024 * 1024);
        var before = await ObservePredecessorAsync(db, ct);

        var error = await Should.ThrowAsync<PostgresException>(() => db.GetService<IMigrator>().MigrateAsync(Target, ct));
        error.MessageText.ShouldContain("above the inline size limit");
        error.MessageText.ShouldContain(Procedure);
        (await ReadIndexAsync(db, IndexName, ct)).ShouldBeNull();
        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(before.Ledger);
        (await WholeMigrationHistoryTests.CatalogAsync(db, ct)).ShouldBe(before.Catalog);
        (await ReadRowsDigestAsync(db, ct)).ShouldBe(before.RowDigest);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Exclusive_transcript_lock_bounds_upgrade_and_allows_downgrade(bool downgrade, CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        var capture = new MigrationCommands();
        await using var db = MigrationDatabase.Open(schema.ConnectionString, capture);
        await PostgresConnection.ConfigureMigrationsAsync(db.Database, "Transcript index lock witness",
            new(), NullLogger.Instance, cancellationToken: ct);
        db.Database.GetCommandTimeout().ShouldBe(PostgresConnection.MigrationCommandTimeoutSeconds);
        await db.Database.OpenConnectionAsync(ct);
        await using (var showLockTimeout = new NpgsqlCommand("SHOW lock_timeout", (NpgsqlConnection)db.Database.GetDbConnection()))
            (await showLockTimeout.ExecuteScalarAsync(ct)).ShouldBe("0");
        await using var locker = await ConnectAsync(schema.ConnectionString, ct);
        await ExecuteAsync(locker, PrebuildSql, ct);
        var ledger = await AssertPredecessorLedgerAsync(db, ct);
        var catalog = await WholeMigrationHistoryTests.CatalogAsync(db, ct);
        var migrator = db.GetService<IMigrator>();
        if (downgrade)
            await migrator.MigrateAsync(Target, ct);
        capture.Commands.Clear();

        await using (var held = await locker.BeginTransactionAsync(ct))
        {
            await ExecuteAsync(locker, """LOCK TABLE "TranscriptEntries" IN ACCESS EXCLUSIVE MODE;""", ct);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            if (downgrade)
                await migrator.MigrateAsync(ledger[^1], deadline.Token);
            else
            {
                var error = await Should.ThrowAsync<Exception>(() => migrator.MigrateAsync(Target, deadline.Token));
                var postgresError = error.GetBaseException().ShouldBeOfType<PostgresException>();
                postgresError.SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);
                postgresError.MessageText.ShouldContain("lock timeout");
            }
            await held.RollbackAsync(ct);
        }

        var migrationSql = capture.Commands.Where(c => c.Transactional &&
            (c.Sql.Contains("SET LOCAL", StringComparison.Ordinal) || c.Sql.Contains("DO $index$", StringComparison.Ordinal)))
            .Select(c => c.Sql.TrimStart()).ToArray();
        migrationSql[0].ShouldStartWith("SET LOCAL lock_timeout");
        migrationSql[1].ShouldStartWith("SET LOCAL statement_timeout");
        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(ledger);
        (await WholeMigrationHistoryTests.CatalogAsync(db, ct)).ShouldBe(catalog);
    }

    [Test]
    public async Task Downgrade_preserves_equivalent_replacement_at_the_reserved_name(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var before = await ObservePredecessorAsync(db, ct);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Target, ct);
        var installed = (await ReadIndexAsync(db, IndexName, ct)).ShouldNotBeNull();
        await using var connection = await ConnectAsync(schema.ConnectionString, ct);
        await ExecuteAsync(connection, $"""ALTER INDEX "{IndexName}" RENAME TO "{AlternateName}";""", ct);
        await ExecuteAsync(connection, PrebuildSql, ct);
        var replacement = (await ReadIndexAsync(db, IndexName, ct)).ShouldNotBeNull();
        replacement.Oid.ShouldNotBe(installed.Oid);
        var catalog = await WholeMigrationHistoryTests.CatalogAsync(db, ct);

        await migrator.MigrateAsync(before.Ledger[^1], ct);

        (await ReadIndexAsync(db, IndexName, ct)).ShouldBe(replacement);
        (await ReadIndexAsync(db, AlternateName, ct)).ShouldBe(installed);
        (await WholeMigrationHistoryTests.CatalogAsync(db, ct)).ShouldBe(catalog);
        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(before.Ledger);
        (await ReadRowsDigestAsync(db, ct)).ShouldBe(before.RowDigest);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Wrong_index_identity_survives_upgrade_and_downgrade(bool unique, CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var session = MakeSession(SessionStatus.Stopped);
        db.AgentSessions.Add(session);
        db.TranscriptEntries.Add(Entry(session.Id, 2, TranscriptKinds.AssistantText, null, At));
        await db.SaveChangesAsync(ct);
        await using var connection = await ConnectAsync(schema.ConnectionString, ct);
        await ExecuteAsync(connection, unique
            ? $"""CREATE UNIQUE INDEX "{IndexName}" ON "TranscriptEntries" ("AgentSessionId", (COALESCE("Timestamp", "CreatedAt")));"""
            : $"""CREATE INDEX "{IndexName}" ON "TranscriptEntries" ("AgentSessionId", "CreatedAt");""", ct);
        await AssertUnsafeIndexPreservedAsync(db, IndexName, unique ? "indisunique=t" : "does not match", ct);
    }

    [Test]
    [Arguments(IndexName)]
    [Arguments(AlternateName)]
    public async Task Interrupted_prebuild_survives_upgrade_and_downgrade(string name, CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        await SeedAsync(db, 0, ct);
        await using var builder = await ConnectAsync(schema.ConnectionString, ct);
        await ExecuteAsync(builder, "SET lock_timeout = '1s';", ct);
        await using var writer = await ConnectAsync(schema.ConnectionString, ct);
        await using (var transaction = await writer.BeginTransactionAsync(ct))
        {
            await ExecuteAsync(writer, """LOCK TABLE "TranscriptEntries" IN ROW EXCLUSIVE MODE;""", ct);
            var interrupted = await Should.ThrowAsync<PostgresException>(
                () => ExecuteAsync(builder, PrebuildSql.Replace(IndexName, name, StringComparison.Ordinal), ct));
            interrupted.SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);
            await transaction.RollbackAsync(ct);
        }

        var invalid = (await ReadIndexAsync(db, name, ct)).ShouldNotBeNull();
        invalid.Valid.ShouldBeFalse();
        invalid.ShapeMatches.ShouldBeTrue();
        await AssertUnsafeIndexPreservedAsync(db, name, "indisvalid=f", ct);
    }

    [Test]
    public async Task Legacy_cleanup_name_is_preserved_and_blocks_automatic_creation(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        await using var connection = await ConnectAsync(schema.ConnectionString, ct);
        await ExecuteAsync(connection, $"""CREATE INDEX "{CleanupName}" ON "AgentSessions" ("Id");""", ct);
        var conflict = (await ReadIndexAsync(db, CleanupName, ct)).ShouldNotBeNull();
        var before = await ObservePredecessorAsync(db, ct);

        var error = await Should.ThrowAsync<PostgresException>(() => db.GetService<IMigrator>().MigrateAsync(Target, ct));
        error.MessageText.ShouldContain(CleanupName);
        error.MessageText.ShouldContain(Procedure);
        (await ReadIndexAsync(db, CleanupName, ct)).ShouldBe(conflict);
        (await ReadIndexAsync(db, IndexName, ct)).ShouldBeNull();
        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(before.Ledger);
    }

    [Test]
    public async Task Overlapping_migrators_serialize_index_creation_and_history(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        var firstCommands = new MigrationCommands(pauseBeforeCreate: true);
        var secondCommands = new MigrationCommands();
        await using var first = MigrationDatabase.Open(schema.ConnectionString, firstCommands);
        await using var second = MigrationDatabase.Open(schema.ConnectionString, secondCommands);
        var before = await ObservePredecessorAsync(first, ct);
        await first.Database.OpenConnectionAsync(ct);
        await second.Database.OpenConnectionAsync(ct);
        var firstPid = ((NpgsqlConnection)first.Database.GetDbConnection()).ProcessID;
        var secondPid = ((NpgsqlConnection)second.Database.GetDbConnection()).ProcessID;

        var firstRun = first.GetService<IMigrator>().MigrateAsync(Target, ct);
        Task secondRun = Task.CompletedTask;
        try
        {
            await firstCommands.BeforeCreate.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            secondRun = second.GetService<IMigrator>().MigrateAsync(Target, ct);
            await using var observer = await ConnectAsync(schema.ConnectionString, ct);
            await using var blocking = new NpgsqlCommand("""
                SELECT $1 = ANY(pg_blocking_pids($2)) AND EXISTS (
                    SELECT 1 FROM pg_locks WHERE pid = $2 AND NOT granted
                        AND relation = '"__EFMigrationsHistory"'::regclass
                );
                """, observer);
            blocking.Parameters.Add(new NpgsqlParameter<int> { TypedValue = firstPid });
            blocking.Parameters.Add(new NpgsqlParameter<int> { TypedValue = secondPid });
            var wait = Stopwatch.StartNew();
            while (!secondRun.IsCompleted && wait.Elapsed < TimeSpan.FromSeconds(5))
            {
                if ((bool)(await blocking.ExecuteScalarAsync(ct))!)
                    break;
                await Task.Delay(TimeSpan.FromMilliseconds(25), ct);
            }
            (await blocking.ExecuteScalarAsync(ct)).ShouldBe(true, "The second migrator must wait on the first migrator's history lock.");
        }
        finally
        {
            firstCommands.ContinueCreate.TrySetResult();
            await Task.WhenAll(firstRun, secondRun);
        }

        secondCommands.Commands.ShouldNotContain(c => c.Sql.Contains(IndexName, StringComparison.Ordinal));
        await AssertInstalledAsync(first, before, ct);
    }

    private static async Task AssertUnsafeIndexPreservedAsync(AppDbContext db, string name, string finding, CancellationToken ct)
    {
        var before = await ObservePredecessorAsync(db, ct);
        var collision = (await ReadIndexAsync(db, name, ct)).ShouldNotBeNull();
        var migrator = db.GetService<IMigrator>();
        var error = await Should.ThrowAsync<PostgresException>(() => migrator.MigrateAsync(Target, ct));
        error.MessageText.ShouldContain(finding);
        error.MessageText.ShouldContain(name);
        error.MessageText.ShouldContain(Procedure);
        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(before.Ledger);
        (await ReadIndexAsync(db, name, ct)).ShouldBe(collision);

        // Simulate a catalog change after deployment so EF invokes the real Down on the collision.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion") VALUES ({Target}, '9.0.20');
            """, ct);
        await migrator.MigrateAsync(before.Ledger[^1], ct);
        (await ReadIndexAsync(db, name, ct)).ShouldBe(collision);
        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(before.Ledger);
        (await WholeMigrationHistoryTests.CatalogAsync(db, ct)).ShouldBe(before.Catalog);
        (await ReadRowsDigestAsync(db, ct)).ShouldBe(before.RowDigest);
    }

    private static async Task AssertBootRangeAsync(string connectionString, AppDbContext db, QueryCapture capture,
        SeedData data, CancellationToken ct)
    {
        capture.Commands.Clear();
        (await new BootReplyStore(db).FindAnsweredAsync([(data.HeavyId, At.AddMinutes(3))], ct)).ShouldBe([data.HeavyId]);
        var command = capture.Commands.ShouldHaveSingleItem();
        command.Sql.ShouldContain(BootReplyStore.ReplyExistsTag);
        var plan = await ExplainAsync(connectionString, command, generic: false, ct);
        await RecordPlanAsync("boot selective range", command, plan, ct);
        Nodes(plan).ShouldContain(node => Property(node, "Index Name") == IndexName &&
            Property(node, "Index Cond").Contains("\"AgentSessionId\" =", StringComparison.Ordinal) &&
            Property(node, "Index Cond").Contains("COALESCE", StringComparison.Ordinal) &&
            Property(node, "Index Cond").Contains(">=", StringComparison.Ordinal),
            "The actual boot SELECT needs a session-constrained effective-time index range.");
    }

    private static async Task<PredecessorEvidence> ObservePredecessorAsync(AppDbContext db, CancellationToken ct) =>
        new(await AssertPredecessorLedgerAsync(db, ct),
            await WholeMigrationHistoryTests.CatalogAsync(db, ct),
            await ReadRowsDigestAsync(db, ct));

    private static async Task<string[]> AssertPredecessorLedgerAsync(AppDbContext db, CancellationToken ct)
    {
        var migrations = db.Database.GetMigrations().ToArray();
        var targetIndex = Array.IndexOf(migrations, Target);
        targetIndex.ShouldBeGreaterThan(0, $"{Target} must have an immediate predecessor.");
        var ledger = migrations[..targetIndex];
        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(ledger);
        return ledger;
    }

    private static async Task<IndexState> AssertInstalledAsync(AppDbContext db, PredecessorEvidence before,
        CancellationToken ct)
    {
        var index = (await ReadIndexAsync(db, IndexName, ct)).ShouldNotBeNull();
        index.TableName.ShouldBe("TranscriptEntries");
        index.OwnerMatches.ShouldBeTrue();
        index.Valid.ShouldBeTrue();
        index.Ready.ShouldBeTrue();
        index.Live.ShouldBeTrue();
        index.ShapeMatches.ShouldBeTrue("The index must use the exact non-partial two-key time expression and key types.");
        (await ReadIndexAsync(db, CleanupName, ct)).ShouldBeNull();
        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(before.Ledger.Append(Target));
        (await WholeMigrationHistoryTests.CatalogAsync(db, ct)).Where(row => !row.Contains(IndexName, StringComparison.Ordinal))
            .ShouldBe(before.Catalog);
        (await ReadRowsDigestAsync(db, ct)).ShouldBe(before.RowDigest);
        return index;
    }

    private static async Task<IndexState?> ReadIndexAsync(AppDbContext db, string name, CancellationToken ct) =>
        (await db.Database.SqlQuery<IndexState>($"""
            SELECT c.oid::bigint AS "Oid", t.relname::text AS "TableName", c.relowner = t.relowner AS "OwnerMatches",
                i.indisvalid AS "Valid", i.indisready AS "Ready", i.indislive AS "Live",
                (a.amname = 'btree' AND c.relnamespace = t.relnamespace AND NOT i.indisunique
                    AND NOT i.indisexclusion AND i.indnatts = 2 AND i.indnkeyatts = 2 AND i.indpred IS NULL
                    AND i.indoption::text = '0 0' AND i.indcollation::text = '0 0'
                    AND p.opcnamespace = 'pg_catalog'::regnamespace AND q.opcnamespace = 'pg_catalog'::regnamespace
                    AND p.opcname = 'uuid_ops' AND q.opcname = 'timestamptz_ops'
                    AND k.atttypid = 'uuid'::regtype AND e.atttypid = 'timestamptz'::regtype
                    AND pg_get_indexdef(c.oid, 1, false) = '"AgentSessionId"'
                    AND pg_get_indexdef(c.oid, 2, false) = 'COALESCE("Timestamp", "CreatedAt")') IS TRUE AS "ShapeMatches"
            FROM pg_index i
            JOIN pg_class c ON c.oid = i.indexrelid
            JOIN pg_class t ON t.oid = i.indrelid
            JOIN pg_am a ON a.oid = c.relam
            JOIN pg_attribute k ON k.attrelid = c.oid AND k.attnum = 1
            LEFT JOIN pg_attribute e ON e.attrelid = c.oid AND e.attnum = 2
            JOIN pg_opclass p ON p.oid = i.indclass[0]
            LEFT JOIN pg_opclass q ON q.oid = i.indclass[1]
            WHERE c.oid = to_regclass(format('%I', {name}))
            """).ToListAsync(ct)).SingleOrDefault();

    private static async Task<string> ReadRowsDigestAsync(AppDbContext db, CancellationToken ct)
    {
        await using var connection = await ConnectAsync(db.Database.GetConnectionString()!, ct);
        await using var command = new NpgsqlCommand("""
            SELECT to_jsonb(t)::text FROM "TranscriptEntries" t
            ORDER BY t."AgentSessionId", t."Sequence"
            """, connection);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var rows = await command.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(rows.GetString(0)));
            hash.AppendData("\n"u8);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static async Task<NpgsqlConnection> ConnectAsync(string connectionString, CancellationToken ct)
    {
        var connection = new NpgsqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    private sealed record IndexState(long Oid, string TableName, bool OwnerMatches, bool Valid, bool Ready,
        bool Live, bool ShapeMatches);
    private sealed record PredecessorEvidence(string[] Ledger, List<string> Catalog, string RowDigest);

    private sealed class MigrationCommands(bool pauseBeforeCreate = false) : DbCommandInterceptor
    {
        internal List<(string Sql, bool Transactional)> Commands { get; } = [];
        internal TaskCompletionSource BeforeCreate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ContinueCreate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Commands.Add((command.CommandText, command.Transaction is not null));
            if (pauseBeforeCreate && command.CommandText.Contains("CREATE INDEX ", StringComparison.Ordinal))
            {
                BeforeCreate.TrySetResult();
                await ContinueCreate.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }
}
