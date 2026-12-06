using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

public sealed partial class EffectiveTranscriptTimestampMigrationTests
{
    private const string Target = "20261207030000_AddTranscriptEffectiveTimeIndex";
    private const string Predecessor = "20261207020000_AddReviewRunConfigBundles";
    private const string CleanupName = IndexName + "_invalid";

    [Test]
    public async Task Online_migration_preserves_rows_and_recovers_interrupted_builds(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var data = await SeedAsync(db, HeavyRows, ct);
        var predecessor = await ObservePredecessorAsync(db, ct);
        var capture = new QueryCapture();
        await using var readDb = MigrationDatabase.Open(schema.ConnectionString, capture);
        await using var services = BuildLoaderServices(schema.ConnectionString, capture);
        await AssertExactReadsAsync(readDb, services, capture, data, ct);

        var ddl = new MigrationCommands();
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        await using var monitor = await ConnectAsync(schema.ConnectionString, ct);
        await using (var writer = await ConnectAsync(schema.ConnectionString, ct))
        await using (var transaction = await writer.BeginTransactionAsync(ct))
        await using (var applyingDb = MigrationDatabase.Open(schema.ConnectionString, ddl))
        {
            await InsertHistoryAsync(writer, transaction, data.HeavyId, -4, firstId, ct);
            await applyingDb.Database.OpenConnectionAsync(ct);
            var pid = ((NpgsqlConnection)applyingDb.Database.GetDbConnection()).ProcessID;
            var apply = applyingDb.GetService<IMigrator>().MigrateAsync(Target, ct);
            try
            {
                await AwaitBuildPhaseAsync(monitor, pid, "waiting for writers before build", apply, ct);
                await using var secondWriter = await ConnectAsync(schema.ConnectionString, ct);
                await InsertHistoryAsync(secondWriter, null, data.HeavyId, -2, secondId, ct);
                (await ReadConcurrentAppendsAsync(db, ct)).ShouldBe([secondId]);
            }
            finally
            {
                try { await transaction.CommitAsync(CancellationToken.None); }
                finally { await apply; }
            }
        }
        ddl.Created.ShouldBe(1);
        (await ReadConcurrentAppendsAsync(db, ct)).ShouldBe([firstId, secondId]);
        data = data with { Expected = data.Expected with { Count = data.Expected.Count + 2 } };
        var installed = await AssertInstalledAsync(db, predecessor, ct);
        await AssertExactReadsAsync(readDb, services, capture, data, ct);
        await ExecuteAsync(monitor, """ANALYZE "TranscriptEntries";""", ct);
        await AssertBootRangeAsync(schema.ConnectionString, readDb, capture, data, ct);
        var rowsWithAppends = await ReadRowsDigestAsync(db, includeAppends: true, ct);

        await MigrateAsync(schema.ConnectionString, Target, ddl, ct);
        ddl.Created.ShouldBe(1, "A recorded migration must not issue a new CREATE.");
        (await AssertInstalledAsync(db, predecessor, ct)).Oid.ShouldBe(installed.Oid);

        await DownAndVerifyAsync();
        var create = db.GetService<IMigrationsAssembly>().CreateMigration(
                db.GetService<IMigrationsAssembly>().Migrations[Target], db.Database.ProviderName!)
            .UpOperations.OfType<SqlOperation>().Single(op => op.Sql.StartsWith("CREATE INDEX ", StringComparison.Ordinal)).Sql;
        await ExecuteAsync(monitor, create, ct);
        var prebuilt = (await ReadIndexAsync(db, IndexName, ct)).ShouldNotBeNull();
        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(predecessor.Ledger);
        await MigrateAsync(schema.ConnectionString, Target, ddl, ct);
        (await AssertInstalledAsync(db, predecessor, ct)).Oid.ShouldBe(prebuilt.Oid, "Activation must reuse the prebuilt index.");
        (await ReadRowsDigestAsync(db, includeAppends: true, ct)).ShouldBe(rowsWithAppends);
        await AssertExactReadsAsync(readDb, services, capture, data, ct);
        await DownAndVerifyAsync();

        await VerifyInterruptedBuildAsync(create, ready: false, quarantineInterrupted: false, ct);
        await VerifyInterruptedBuildAsync(create, ready: true, quarantineInterrupted: false, ct);
        await VerifyInterruptedBuildAsync(create, ready: false, quarantineInterrupted: true, ct);
        await VerifyCollisionAsync(cleanup: false, ct);
        await VerifyCollisionAsync(cleanup: true, ct);
        return;

        async Task DownAndVerifyAsync()
        {
            var drops = ddl.DroppedCanonical;
            await MigrateAsync(schema.ConnectionString, Predecessor, ddl, ct);
            ddl.DroppedCanonical.ShouldBe(drops + 1, "Down must issue one standalone concurrent DROP.");
            (await ReadIndexAsync(db, IndexName, ct)).ShouldBeNull();
            (await ReadIndexAsync(db, CleanupName, ct)).ShouldBeNull();
            (await WholeMigrationHistoryTests.CatalogAsync(db, ct)).ShouldBe(predecessor.Catalog);
            (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(predecessor.Ledger);
            (await ReadRowsDigestAsync(db, includeAppends: true, ct)).ShouldBe(rowsWithAppends);
            await MigrateAsync(schema.ConnectionString, Predecessor, ddl, ct);
            ddl.DroppedCanonical.ShouldBe(drops + 1, "A repeated downgrade must leave the predecessor untouched.");
            await AssertExactReadsAsync(readDb, services, capture, data, ct);
        }
    }

    private static async Task VerifyInterruptedBuildAsync(string create, bool ready, bool quarantineInterrupted,
        CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var data = await SeedAsync(db, 0, ct);
        var predecessor = await ObservePredecessorAsync(db, ct);
        await using var monitor = await ConnectAsync(schema.ConnectionString, ct);
        await using var blocker = await ConnectAsync(schema.ConnectionString, ct);
        await using var builder = await ConnectAsync(schema.ConnectionString, ct);
        await using (var transaction = await blocker.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct))
        {
            if (ready)
                await ExecuteAsync(blocker, """SELECT "Id" FROM "TranscriptEntries" LIMIT 1""", ct);
            else
                await InsertHistoryAsync(blocker, transaction, data.HeavyId, -4, Guid.NewGuid(), ct);

            using var stopBuild = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await using var command = new NpgsqlCommand(create, builder);
            var build = command.ExecuteNonQueryAsync(stopBuild.Token);
            try
            {
                await AwaitBuildPhaseAsync(monitor, builder.ProcessID,
                    ready ? "waiting for old snapshots" : "waiting for writers before build", build, ct);
                await using var cancel = new NpgsqlCommand("SELECT pg_cancel_backend($1)", monitor);
                cancel.Parameters.Add(new NpgsqlParameter<int> { TypedValue = builder.ProcessID });
                (await cancel.ExecuteScalarAsync(ct)).ShouldBe(true);
                var cancelled = await Should.ThrowAsync<PostgresException>(async () => await build);
                cancelled.SqlState.ShouldBe(PostgresErrorCodes.QueryCanceled);
            }
            finally
            {
                if (!build.IsCompleted)
                {
                    await stopBuild.CancelAsync();
                    try { await build; }
                    catch (OperationCanceledException) when (stopBuild.IsCancellationRequested) { }
                }
                await transaction.RollbackAsync(CancellationToken.None);
            }
        }

        var invalid = (await ReadIndexAsync(db, IndexName, ct)).ShouldNotBeNull();
        invalid.Valid.ShouldBeFalse();
        invalid.Ready.ShouldBe(ready);
        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(predecessor.Ledger);

        if (quarantineInterrupted)
        {
            await Should.ThrowAsync<InterruptedQuarantineException>(() =>
                MigrateAsync(schema.ConnectionString, Target, new MigrationCommands(interruptDrop: true), ct));
            (await ReadIndexAsync(db, IndexName, ct)).ShouldBeNull();
            (await ReadIndexAsync(db, CleanupName, ct)).ShouldBe(invalid);
            (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(predecessor.Ledger);
        }

        var ddl = new MigrationCommands();
        await MigrateAsync(schema.ConnectionString, Target, ddl, ct);
        var rebuilt = await AssertInstalledAsync(db, predecessor, ct);
        rebuilt.Oid.ShouldNotBe(invalid.Oid, $"Retry must replace the invalid OID (ready={ready}, quarantined={quarantineInterrupted}).");
        await MigrateAsync(schema.ConnectionString, Target, ddl, ct);
        ddl.Created.ShouldBe(1);
        (await AssertInstalledAsync(db, predecessor, ct)).Oid.ShouldBe(rebuilt.Oid);
        var capture = new QueryCapture();
        await using var reader = MigrationDatabase.Open(schema.ConnectionString, capture);
        await using var services = BuildLoaderServices(schema.ConnectionString, capture);
        await AssertExactReadsAsync(reader, services, capture, data, ct);
    }

    private static async Task VerifyCollisionAsync(bool cleanup, CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        await SeedAsync(db, 0, ct);
        await using var connection = await ConnectAsync(schema.ConnectionString, ct);
        var name = cleanup ? CleanupName : IndexName;
        await ExecuteAsync(connection, cleanup
            ? $"""CREATE INDEX "{CleanupName}" ON "AgentSessions" ("Id");"""
            : $"""CREATE INDEX "{IndexName}" ON "TranscriptEntries" ("AgentSessionId", "CreatedAt");""", ct);
        var conflict = (await ReadIndexAsync(db, name, ct)).ShouldNotBeNull();
        conflict.Valid.ShouldBeTrue();
        conflict.TableName.ShouldBe(cleanup ? "AgentSessions" : "TranscriptEntries");
        var before = await ObservePredecessorAsync(db, ct);

        var error = await Should.ThrowAsync<PostgresException>(() =>
            MigrateAsync(schema.ConnectionString, Target, new MigrationCommands(), ct));
        error.MessageText.ShouldContain("Unexpected relation at transcript effective-time index name");
        error.MessageText.ShouldContain(name);
        (await ReadIndexAsync(db, name, ct)).ShouldBe(conflict);
        (await db.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(before.Ledger);
        (await WholeMigrationHistoryTests.CatalogAsync(db, ct)).ShouldBe(before.Catalog);
        (await ReadRowsDigestAsync(db, includeAppends: false, ct)).ShouldBe(before.RowDigest);
    }

    private static async Task AwaitBuildPhaseAsync(NpgsqlConnection monitor, int pid, string phase, Task build,
        CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        await using var command = new NpgsqlCommand("""
            SELECT COALESCE((SELECT phase FROM pg_stat_progress_create_index WHERE pid = $1), ''),
                   EXISTS (SELECT 1 FROM pg_locks WHERE pid = $1 AND relation = '"TranscriptEntries"'::regclass
                           AND mode = 'ShareUpdateExclusiveLock' AND granted),
                   EXISTS (SELECT 1 FROM pg_locks WHERE pid = $1 AND relation = '"TranscriptEntries"'::regclass
                           AND mode IN ('ShareLock', 'AccessExclusiveLock'))
            """, monitor) { CommandTimeout = 5 };
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = pid });
        string observed;
        do
        {
            if (build.IsCompleted)
            {
                await build;
                throw new InvalidOperationException($"CREATE completed before PostgreSQL reported {phase}.");
            }

            await using (var rows = await command.ExecuteReaderAsync(ct))
            {
                (await rows.ReadAsync(ct)).ShouldBeTrue();
                observed = rows.GetString(0);
                rows.GetBoolean(2).ShouldBeFalse("Index migration requested a lock that blocks transcript writers.");
                if (observed == phase)
                {
                    rows.GetBoolean(1).ShouldBeTrue("The standalone CREATE must hold ShareUpdateExclusiveLock.");
                    return;
                }
            }
            await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
        } while (deadline.Elapsed < TimeSpan.FromSeconds(10));
        observed.ShouldBe(phase, $"PostgreSQL did not reach {phase} while the blocker was held.");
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
        new((await db.Database.GetAppliedMigrationsAsync(ct)).ToArray(),
            await WholeMigrationHistoryTests.CatalogAsync(db, ct),
            await ReadRowsDigestAsync(db, includeAppends: false, ct));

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
        (await ReadRowsDigestAsync(db, includeAppends: false, ct)).ShouldBe(before.RowDigest);
        return index;
    }

    private static async Task<IndexState?> ReadIndexAsync(AppDbContext db, string name, CancellationToken ct) =>
        (await db.Database.SqlQuery<IndexState>($"""
            SELECT c.oid::bigint AS "Oid", t.relname::text AS "TableName", c.relowner = t.relowner AS "OwnerMatches",
                i.indisvalid AS "Valid", i.indisready AS "Ready", i.indislive AS "Live",
                (a.amname = 'btree' AND c.relnamespace = t.relnamespace AND NOT i.indisunique
                    AND i.indnatts = 2 AND i.indnkeyatts = 2 AND i.indpred IS NULL
                    AND i.indoption::text = '0 0' AND i.indcollation::text = '0 0'
                    AND p.opcdefault AND q.opcdefault AND p.opcname = 'uuid_ops' AND q.opcname = 'timestamptz_ops'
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

    private static async Task<string> ReadRowsDigestAsync(AppDbContext db, bool includeAppends, CancellationToken ct)
    {
        await using var connection = await ConnectAsync(db.Database.GetConnectionString()!, ct);
        await using var command = new NpgsqlCommand("""
            SELECT to_jsonb(t)::text FROM "TranscriptEntries" t
            WHERE $1 OR t."Sequence" >= 0 ORDER BY t."AgentSessionId", t."Sequence"
            """, connection);
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = includeAppends });
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var rows = await command.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(rows.GetString(0)));
            hash.AppendData("\n"u8);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static Task<List<Guid>> ReadConcurrentAppendsAsync(AppDbContext db, CancellationToken ct) =>
        db.TranscriptEntries.Where(t => t.Sequence < 0).OrderBy(t => t.Sequence).Select(t => t.Id).ToListAsync(ct);

    private static async Task InsertHistoryAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid sessionId, long sequence, Guid id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO "TranscriptEntries" ("Id", "AgentSessionId", "Sequence", "Kind", "CreatedAt")
            VALUES ($1, $2, $3, 'AssistantText', $4)
            """, connection, transaction) { CommandTimeout = 5 };
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = sessionId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = sequence });
        command.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = At.AddDays(-2) });
        (await command.ExecuteNonQueryAsync(ct)).ShouldBe(1);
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

    private static async Task MigrateAsync(string connectionString, string target, MigrationCommands capture,
        CancellationToken ct)
    {
        await using var db = MigrationDatabase.Open(connectionString, capture);
        await db.GetService<IMigrator>().MigrateAsync(target, ct);
    }

    private sealed record IndexState(long Oid, string TableName, bool OwnerMatches, bool Valid, bool Ready,
        bool Live, bool ShapeMatches);
    private sealed record PredecessorEvidence(string[] Ledger, List<string> Catalog, string RowDigest);
    private sealed class InterruptedQuarantineException : Exception;

    private sealed class MigrationCommands(bool interruptDrop = false) : DbCommandInterceptor
    {
        internal int Created { get; private set; }
        internal int DroppedCanonical { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var sql = command.CommandText.Trim();
            if (sql.StartsWith("CREATE INDEX ", StringComparison.Ordinal))
            {
                command.Transaction.ShouldBeNull("CREATE must run outside the EF transaction.");
                sql.Count(c => c == ';').ShouldBe(1, "CREATE must run as a standalone command.");
                Created++;
            }
            if (sql.StartsWith("DROP INDEX ", StringComparison.Ordinal))
            {
                command.Transaction.ShouldBeNull("DROP must run outside the EF transaction.");
                sql.ShouldStartWith("DROP INDEX CONCURRENTLY ", Case.Sensitive, "DROP must permit transcript writers.");
                sql.Count(c => c == ';').ShouldBe(1, "DROP must run as a standalone command.");
                if (sql.EndsWith($"\"{IndexName}\";", StringComparison.Ordinal))
                    DroppedCanonical++;
                if (interruptDrop && sql.EndsWith($"\"{CleanupName}\";", StringComparison.Ordinal))
                    throw new InterruptedQuarantineException();
            }
            return ValueTask.FromResult(result);
        }
    }
}
