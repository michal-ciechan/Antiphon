using System.Data;
using System.Data.Common;
using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2906. The five probes that dominated the 2026-12-31 database profile.
/// Partial indexes for the three empty probes, a primary-key range for the short id,
/// and an id list before any full row for the slot releaser.
/// </summary>
[Category("Integration")]
public sealed class Card2906HotProbeTests
{
    private const int FillerRows = 400;
    private static readonly DateTime At = new(2026, 12, 31, 8, 0, 0, DateTimeKind.Utc);

    private static void Note(string line) => Console.WriteLine(line);

    [Test]
    [Timeout(180_000)]
    public async Task Delivered_spill_probe_uses_its_partial_index_and_does_not_read_bodies_first()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var capture = new SqlCapture();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, capture));
        var sessionId = await SeedSessionAsync(db);
        await SeedQueueAsync(db, sessionId, matchingSpill: false);
        await db.Database.ExecuteSqlRawAsync("""ANALYZE "SessionQueuedMessages";""");
        db.ChangeTracker.Clear();
        var mark = capture.Commands.Count;

        var rows = await new SessionMessageQueueStore(db).ListTrackedForSessionAsync(
            sessionId, QueueAttention.DeliveredSpillAwaitingReceipt, orderBySequence: false, default);
        rows.ShouldBeEmpty();

        var probe = OnlyProbe(capture, mark);
        AssertSpillPredicate(probe.Sql);
        probe.Sql.ShouldNotContain("\"Body\"");
        var after = await ExplainAsync(schema.ConnectionString, probe);
        after.IndexNames.ShouldContain("IX_SessionQueuedMessages_DeliveredSpillReceipt");
        after.NodeTypes.ShouldNotContain("Seq Scan");

        var before = await ExplainAsync(schema.ConnectionString, new CapturedCommand("""
            SELECT "Id", "Body", "RemoteSpillBody" FROM "SessionQueuedMessages"
            WHERE "AgentSessionId" = @s AND "Status" = 1 AND "DeliveryVerdict" = 0
              AND "RemoteSpillBody" IS NOT NULL AND "DeliveryAttempts" > 0
            """, [("s", sessionId)]));
        Note($"CARD-2906 spill shared_blocks before={before.SharedBlocks} after={after.SharedBlocks}");
        after.SharedBlocks.ShouldBeLessThan(before.SharedBlocks);

        capture.Commands.Clear();
        var hit = QueueRow(sessionId, 900_000);
        hit.Status = QueuedMessageStatus.Sent;
        hit.DeliveryVerdict = DeliveryVerdict.Delivered;
        hit.RemoteSpillBody = "spill-bytes";
        hit.DeliveryAttempts = 1;
        hit.Body = "message-body";
        db.SessionQueuedMessages.Add(hit);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var hitMark = capture.Commands.Count;
        var loaded = await new SessionMessageQueueStore(db).ListTrackedForSessionAsync(
            sessionId, QueueAttention.DeliveredSpillAwaitingReceipt, orderBySequence: false, default);
        loaded.ShouldHaveSingleItem().Body.ShouldBe("message-body");
        var hitProbes = ProbesSince(capture, hitMark);
        hitProbes[0].Sql.ShouldNotContain("\"Body\"");
        hitProbes.Count.ShouldBeGreaterThan(1);
    }

    [Test]
    [Timeout(180_000)]
    public async Task Interrupted_sent_probe_uses_its_partial_index_and_does_not_read_bodies_first()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var capture = new SqlCapture();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, capture));
        var sessionId = await SeedSessionAsync(db);
        await SeedQueueAsync(db, sessionId, matchingSpill: false);
        await db.Database.ExecuteSqlRawAsync("""ANALYZE "SessionQueuedMessages";""");
        db.ChangeTracker.Clear();
        var mark = capture.Commands.Count;

        var ageFloor = At.AddMinutes(30);
        var windowFloor = At.AddHours(-2);
        var rows = await new SessionMessageQueueStore(db).ListTrackedForSessionAsync(
            sessionId, QueueAttention.InterruptedSent(ageFloor, windowFloor), orderBySequence: true, default);
        rows.ShouldBeEmpty();

        var probe = OnlyProbe(capture, mark);
        probe.Sql.ShouldContain("\"Status\" = 1");
        probe.Sql.ShouldContain("\"DeliveryVerdict\" IS NULL");
        probe.Sql.ShouldContain("\"LastDeliveryStartedAt\" IS NOT NULL");
        probe.Sql.ShouldNotContain("\"Body\"");
        var after = await ExplainAsync(schema.ConnectionString, probe);
        after.IndexNames.ShouldContain("IX_SessionQueuedMessages_InterruptedSent");
        after.NodeTypes.ShouldNotContain("Seq Scan");

        var before = await ExplainAsync(schema.ConnectionString, new CapturedCommand("""
            SELECT "Id", "Body", "RemoteSpillBody" FROM "SessionQueuedMessages"
            WHERE "AgentSessionId" = @s AND "Status" = 1 AND "DeliveryVerdict" IS NULL
              AND "LastDeliveryStartedAt" IS NOT NULL
              AND "LastDeliveryStartedAt" <= @age AND "LastDeliveryStartedAt" >= @window
            ORDER BY "Sequence"
            """, [("s", sessionId), ("age", ageFloor), ("window", windowFloor)]));
        Note($"CARD-2906 interrupted shared_blocks before={before.SharedBlocks} after={after.SharedBlocks}");
        after.SharedBlocks.ShouldBeLessThan(before.SharedBlocks);
    }

    [Test]
    [Timeout(180_000)]
    public async Task Released_seat_scan_uses_its_partial_index()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        for (var i = 0; i < FillerRows; i++)
        {
            var task = TaskRow();
            task.Goal = new string('g', 2048);
            db.AgentTasks.Add(task);
        }
        var hit = TaskRow();
        hit.ReleasedSeatAnswerId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        hit.ReleasedSeatAnswer = "yes";
        hit.ReleasedSeatAnswerAcceptedAt = At;
        db.AgentTasks.Add(hit);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("""ANALYZE "AgentTasks";""");
        db.ChangeTracker.Clear();

        var query = ReleasedSeatAnswers.Ids(db.AgentTasks.AsNoTracking());
        (await query.ToListAsync()).ShouldBe([hit.Id]);
        await using var command = query.CreateDbCommand();
        var captured = CapturedCommand.From(command);
        captured.Sql.ShouldContain("\"ReleasedSeatAnswerId\" IS NOT NULL");
        captured.Sql.ShouldContain("\"ReleasedSeatAnswer\" IS NOT NULL");
        var after = await ExplainAsync(schema.ConnectionString, captured);
        after.IndexNames.ShouldContain("IX_AgentTasks_ReleasedSeatAnswer");
        after.NodeTypes.ShouldNotContain("Seq Scan");

        var before = await ExplainAsync(schema.ConnectionString, new CapturedCommand("""
            SELECT "Id" FROM "AgentTasks"
            WHERE "ReleasedSeatAnswerId" IS NOT NULL AND "ReleasedSeatAnswer" IS NOT NULL
            ORDER BY "ReleasedSeatAnswerAcceptedAt", "Id"
            """, []));
        // The legacy shape is the same predicate. Force a sequential scan so the filled heap is the "before" number.
        await using var legacy = new NpgsqlConnection(schema.ConnectionString);
        await legacy.OpenAsync();
        await using (var settings = new NpgsqlCommand(
            "SET enable_indexscan = off; SET enable_bitmapscan = off; SET enable_indexonlyscan = off", legacy))
            await settings.ExecuteNonQueryAsync();
        var seq = await ExplainOnAsync(legacy, before.Sql, before.Parameters);
        Note($"CARD-2906 released-seat shared_blocks before={seq.SharedBlocks} after={after.SharedBlocks}");
        after.SharedBlocks.ShouldBeLessThan(seq.SharedBlocks);
        seq.NodeTypes.ShouldContain("Seq Scan");
    }

    [Test]
    [Timeout(180_000)]
    public async Task Short_id_is_a_primary_key_range_and_keeps_ambiguous_and_not_found()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var capture = new SqlCapture();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, capture));
        var store = new AgentTaskStore(db);
        AgentTask Add(string id)
        {
            var task = TaskRow();
            task.Id = task.RootTaskId = Guid.Parse(id);
            task.Goal = new string('g', 1024);
            db.AgentTasks.Add(task);
            return task;
        }
        var first = Add("9abcdef0-0000-0000-0000-000000000000");
        var last = Add("9abcdef0-ffff-ffff-ffff-ffffffffffff");
        Add("9abcdeef-ffff-ffff-ffff-ffffffffffff");
        var alone = Add("9abcdef1-0000-0000-0000-000000000000");
        for (var i = 0; i < FillerRows; i++)
        {
            var filler = TaskRow();
            filler.Goal = new string('g', 1024);
            db.AgentTasks.Add(filler);
        }
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("""ANALYZE "AgentTasks";""");
        db.ChangeTracker.Clear();

        (await store.ResolveTaskIdAsync(alone.Id.ToString(), TaskLookupScope.All, default)).ShouldBe(alone.Id);
        (await store.ResolveTaskIdAsync("9abcdef1", TaskLookupScope.All, default)).ShouldBe(alone.Id);
        var ambiguous = await Should.ThrowAsync<ConflictException>(
            () => store.ResolveTaskIdAsync("9abcdef0", TaskLookupScope.All, default));
        ambiguous.Message.ShouldContain("more than one");
        await Should.ThrowAsync<NotFoundException>(
            () => store.ResolveTaskIdAsync("9abcdef2", TaskLookupScope.All, default));
        await Should.ThrowAsync<ValidationException>(
            () => store.ResolveTaskIdAsync("not-an-id", TaskLookupScope.All, default));

        var probe = capture.Commands.Last(c => c.Sql.Contains("9abcdef2", StringComparison.Ordinal)
            || c.Parameters.Any(p => p.Value is string s && s.Contains("9abcdef2", StringComparison.Ordinal))
            || c.Parameters.Any(p => p.Value is Guid));
        // The not-found call is the last lookup. Its SQL is a range on the key, not a text cast.
        var notFound = capture.Commands[^1];
        notFound.Sql.ShouldNotContain("LIKE");
        notFound.Sql.ShouldNotContain("::text");
        var after = await ExplainAsync(schema.ConnectionString, notFound);
        after.IndexNames.ShouldContain("PK_AgentTasks");
        after.NodeTypes.ShouldNotContain("Seq Scan");

        var before = await ExplainAsync(schema.ConnectionString, new CapturedCommand("""
            SELECT "Id" FROM "AgentTasks" WHERE "Id"::text LIKE @p LIMIT 2
            """, [("p", "9abcdef2%")]));
        Note($"CARD-2906 short-id shared_blocks before={before.SharedBlocks} after={after.SharedBlocks}");
        after.SharedBlocks.ShouldBeLessThan(before.SharedBlocks);
        _ = (first, last, probe);
    }

    [Test]
    [Timeout(180_000)]
    public async Task Owed_slots_read_ids_before_full_rows()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var capture = new SqlCapture();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, capture));
        for (var i = 0; i < FillerRows; i++)
        {
            var filler = TaskRow();
            filler.Goal = new string('g', 4096);
            filler.CompletedAt = At.AddMinutes(i);
            db.AgentTasks.Add(filler);
        }
        var hit = TaskRow();
        hit.RemoteWorkspaceSlotId = "slot-owed";
        hit.RemoteWorkspaceSlotReleasedAt = null;
        hit.RemoteWorkspaceSlotGeneration = 1;
        hit.CompletedAt = At.AddDays(1);
        hit.Goal = "owed-goal";
        db.AgentTasks.Add(hit);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("""ANALYZE "AgentTasks";""");
        db.ChangeTracker.Clear();
        var mark = capture.Commands.Count;

        var owed = await new WorkspaceSlotReleaseStore(db).ListOwedAsync(default);
        owed.ShouldHaveSingleItem().Id.ShouldBe(hit.Id);
        owed[0].Goal.ShouldBe("owed-goal");
        var probes = ProbesSince(capture, mark);
        var probe = probes[0];
        probe.Sql.ShouldNotContain("\"Goal\"");
        probe.Sql.ShouldContain("\"RemoteWorkspaceSlotId\" IS NOT NULL");
        probe.Sql.ShouldContain("\"RemoteWorkspaceSlotReleasedAt\" IS NULL");
        var after = await ExplainAsync(schema.ConnectionString, probe);
        after.IndexNames.ShouldContain("IX_AgentTasks_UnreleasedWorkspaceSlot");
        // The id probe joins lease and binding rows. Those small tables may be scanned.
        // AgentTasks itself has to come from the partial index.
        after.SequentialRelations.ShouldNotContain("AgentTasks");
        Note($"CARD-2906 owed id-probe shared_blocks={after.SharedBlocks} commands={capture.Commands.Count}");
        probes.Count.ShouldBeGreaterThan(1);
    }

    [Test]
    public void Probe_filters_are_the_documented_index_predicates()
    {
        HotProbeIndexes.DeliveredSpillFilter.ShouldContain("\"Status\" = 1");
        HotProbeIndexes.DeliveredSpillFilter.ShouldContain("\"DeliveryVerdict\" = 0");
        HotProbeIndexes.DeliveredSpillFilter.ShouldContain("\"RemoteSpillBody\" IS NOT NULL");
        HotProbeIndexes.DeliveredSpillFilter.ShouldContain("\"DeliveryAttempts\" > 0");
        HotProbeIndexes.InterruptedSentFilter.ShouldContain("\"Status\" = 1");
        HotProbeIndexes.InterruptedSentFilter.ShouldContain("\"DeliveryVerdict\" IS NULL");
        HotProbeIndexes.InterruptedSentFilter.ShouldContain("\"LastDeliveryStartedAt\" IS NOT NULL");
        HotProbeIndexes.ReleasedSeatFilter.ShouldContain("\"ReleasedSeatAnswerId\" IS NOT NULL");
        HotProbeIndexes.ReleasedSeatFilter.ShouldContain("\"ReleasedSeatAnswer\" IS NOT NULL");
        HotProbeIndexes.UnreleasedSlotFilter.ShouldContain("\"RemoteWorkspaceSlotId\" IS NOT NULL");
        HotProbeIndexes.UnreleasedSlotFilter.ShouldContain("\"RemoteWorkspaceSlotReleasedAt\" IS NULL");

        var doc = File.ReadAllText(Path.Combine(RepoRoot(), "docs/database-migrations.md"));
        doc.ShouldContain(HotProbeIndexes.DeliveredSpillFilter);
        doc.ShouldContain(HotProbeIndexes.InterruptedSentFilter);
        doc.ShouldContain(HotProbeIndexes.ReleasedSeatFilter);
        doc.ShouldContain(HotProbeIndexes.UnreleasedSlotFilter);
        var section = Section(doc, "## CARD-2906 queue probe indexes");
        section.ShouldContain("\\set app_schema public");
        section.ShouldContain("pg_relation_size");
        section.ShouldNotContain("pg_total_relation_size");
        section.ShouldNotContain("antiphon.hot_probe_index_inline_bytes");
        section.ShouldContain("60 seconds");
        section.ShouldContain("SHARE UPDATE EXCLUSIVE");
        var migration = File.ReadAllText(Path.Combine(
            RepoRoot(), "server/Migrations/20261231093835_AddHotProbeIndexes.cs"));
        migration.ShouldContain("SET LOCAL lock_timeout = '5s';");
        migration.ShouldContain("SET LOCAL statement_timeout = '60s';");
        migration.ShouldNotContain("SET LOCAL lock_timeout = '2s';");
        migration.ShouldNotContain("SET LOCAL statement_timeout = '5s';");
        HotProbeIndexes.EnsureSql.ShouldContain("pg_relation_size(target_table)");
        HotProbeIndexes.EnsureSql.ShouldContain("1073741824");
        HotProbeIndexes.EnsureSql.ShouldNotContain("pg_total_relation_size");
    }

    [Test]
    [Timeout(300_000)]
    public async Task Fifty_thousand_tasks_build_the_indexes_and_a_second_run_skips()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            var template = TaskRow();
            template.Goal = new string('g', 1024);
            db.AgentTasks.Add(template);
            await db.SaveChangesAsync();
        }

        foreach (var name in HotProbeNames)
            await ExecuteAsync(schema.ConnectionString, $"""DROP INDEX IF EXISTS "{name}" """);
        (await IndexPredicatesAsync(schema.ConnectionString)).Count.ShouldBe(0);
        await MultiplyTasksAsync(schema.ConnectionString, 49_999);

        var (heap, count) = await HeapAndCountAsync(schema.ConnectionString);
        count.ShouldBe(50_000);
        heap.ShouldBeGreaterThan(8 * 1024 * 1024, $"heap was {heap} bytes");
        heap.ShouldBeLessThan(1024L * 1024 * 1024, $"heap was {heap} bytes");

        await RunEnsureAsync(schema.ConnectionString);
        await AssertPredicatesAsync(schema.ConnectionString);
        var built = await IndexOidsAsync(schema.ConnectionString);
        built.Count.ShouldBe(HotProbeNames.Length);

        await RunEnsureAsync(schema.ConnectionString);
        var skipped = await IndexOidsAsync(schema.ConnectionString);
        foreach (var pair in built)
            skipped[pair.Key].ShouldBe(pair.Value);
        skipped.Count.ShouldBe(built.Count);
        await AssertPredicatesAsync(schema.ConnectionString);
    }

    [Test]
    [Timeout(180_000)]
    public async Task Startup_raises_when_a_hot_probe_index_is_invalid()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await ExecuteAsync(schema.ConnectionString, $"""
            UPDATE pg_index SET indisvalid = false
            WHERE indexrelid = to_regclass('"{HotProbeIndexes.ReleasedSeatName}"')
            """);
        var refused = await Should.ThrowAsync<PostgresException>(() => RunEnsureAsync(schema.ConnectionString));
        refused.MessageText.ShouldContain("unusable");
        (await IndexPredicatesAsync(schema.ConnectionString)).ContainsKey(HotProbeIndexes.ReleasedSeatName)
            .ShouldBeTrue();
    }

    private static async Task RunEnsureAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, tx, "SET LOCAL lock_timeout = '5s'");
        await ExecuteAsync(connection, tx, "SET LOCAL statement_timeout = '60s'");
        await ExecuteAsync(connection, tx, HotProbeIndexes.EnsureSql, timeoutSeconds: 70);
        await tx.CommitAsync();
    }

    private static readonly string[] HotProbeNames =
    [
        HotProbeIndexes.ReleasedSeatName,
        HotProbeIndexes.UnreleasedSlotName,
        HotProbeIndexes.DeliveredSpillName,
        HotProbeIndexes.InterruptedSentName,
    ];

    private static async Task AssertPredicatesAsync(string connectionString)
    {
        var predicates = await IndexPredicatesAsync(connectionString);
        predicates.Count.ShouldBe(HotProbeNames.Length);
        predicates[HotProbeIndexes.ReleasedSeatName].ShouldBe(HotProbeIndexes.ReleasedSeatFilter);
        predicates[HotProbeIndexes.UnreleasedSlotName].ShouldBe(HotProbeIndexes.UnreleasedSlotFilter);
        predicates[HotProbeIndexes.DeliveredSpillName].ShouldBe(HotProbeIndexes.DeliveredSpillFilter);
        predicates[HotProbeIndexes.InterruptedSentName].ShouldBe(HotProbeIndexes.InterruptedSentFilter);
    }

    private static async Task MultiplyTasksAsync(string connectionString, int extraRows)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"""
            DO $$
            DECLARE
                cols text;
                select_list text;
            BEGIN
                SELECT string_agg(quote_ident(column_name), ', ' ORDER BY ordinal_position),
                       string_agg(
                           CASE column_name
                               WHEN 'Id' THEN 'gen_random_uuid()'
                               WHEN 'RootTaskId' THEN 'gen_random_uuid()'
                               ELSE quote_ident(column_name)
                           END, ', ' ORDER BY ordinal_position)
                INTO cols, select_list
                FROM information_schema.columns
                WHERE table_schema = current_schema() AND table_name = 'AgentTasks';

                EXECUTE format(
                    'INSERT INTO "AgentTasks" (%s) SELECT %s FROM "AgentTasks" CROSS JOIN generate_series(1, {extraRows})',
                    cols, select_list);
            END $$;
            """, connection) { CommandTimeout = 180 };
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<(long Heap, long Count)> HeapAndCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT pg_relation_size(to_regclass('"AgentTasks"')), count(*) FROM "AgentTasks"
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).ShouldBeTrue();
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static async Task<Dictionary<string, long>> IndexOidsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT c.relname, c.oid
            FROM pg_class c
            WHERE c.relname = ANY (@names)
            """, connection);
        command.Parameters.AddWithValue("names", HotProbeNames);
        var found = new Dictionary<string, long>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            found[reader.GetString(0)] = Convert.ToInt64(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture);
        return found;
    }

    private static string Section(string doc, string heading)
    {
        var start = doc.IndexOf(heading, StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0);
        var next = doc.IndexOf("\n## ", start + heading.Length, StringComparison.Ordinal);
        return next < 0 ? doc[start..] : doc[start..next];
    }

    private static async Task<Dictionary<string, string>> IndexPredicatesAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT c.relname, pg_get_expr(i.indpred, i.indrelid)
            FROM pg_class c
            JOIN pg_index i ON i.indexrelid = c.oid
            WHERE c.relname = ANY (@names)
            """, connection);
        command.Parameters.AddWithValue("names", HotProbeNames);
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            found[reader.GetString(0)] = reader.GetString(1);
        return found;
    }

    private static async Task ExecuteAsync(
        NpgsqlConnection connection, System.Data.Common.DbTransaction tx, string sql, int timeoutSeconds = 30)
    {
        await using var command = new NpgsqlCommand(sql, connection, (NpgsqlTransaction)tx)
        {
            CommandTimeout = timeoutSeconds,
        };
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            dir = dir.Parent;
        dir.ShouldNotBeNull();
        return dir.FullName;
    }

    private static CapturedCommand OnlyProbe(SqlCapture capture, int mark)
    {
        var added = ProbesSince(capture, mark);
        added.Count.ShouldBe(1);
        return added[0];
    }

    private static List<CapturedCommand> ProbesSince(SqlCapture capture, int mark) =>
        capture.Commands.Skip(mark).ToList();

    private static void AssertSpillPredicate(string sql)
    {
        sql.ShouldContain("\"Status\" = 1");
        sql.ShouldContain("\"DeliveryVerdict\" = 0");
        sql.ShouldContain("\"RemoteSpillBody\" IS NOT NULL");
        sql.ShouldContain("\"DeliveryAttempts\" > 0");
    }

    private static async Task<Guid> SeedSessionAsync(AppDbContext db)
    {
        var session = new AgentSession
        {
            Id = Guid.NewGuid(),
            DefinitionName = "claude",
            AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Stopped,
            Cwd = Path.GetTempPath(),
            Cols = 80,
            Rows = 24,
            CreatedAt = At,
            StartedAt = At,
            LastSeenAt = At,
        };
        db.AgentSessions.Add(session);
        await db.SaveChangesAsync();
        return session.Id;
    }

    private static async Task SeedQueueAsync(AppDbContext db, Guid sessionId, bool matchingSpill)
    {
        var rows = new List<SessionQueuedMessage>(FillerRows);
        for (var i = 0; i < FillerRows; i++)
        {
            var row = QueueRow(sessionId, i + 1);
            row.Status = QueuedMessageStatus.Sent;
            row.Body = new string('b', 2048);
            rows.Add(row);
        }
        if (matchingSpill)
            rows.Add(QueueRow(sessionId, FillerRows + 1));
        db.SessionQueuedMessages.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private static SessionQueuedMessage QueueRow(Guid sessionId, long sequence) => new()
    {
        Id = Guid.NewGuid(),
        AgentSessionId = sessionId,
        Body = "body",
        Status = QueuedMessageStatus.Pending,
        Sequence = sequence,
        CreatedAt = At,
    };

    private static AgentTask TaskRow()
    {
        var id = Guid.NewGuid();
        return new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "probe",
            Goal = "probe",
            Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Docs,
            ModelLevel = AgentModelLevel.Medium,
            Workspace = WorkspaceMode.Shared,
            WorkingDirectory = Path.GetTempPath(),
            Status = AgentTaskStatus.Succeeded,
            ReplyTo = AgentTaskReplyTo.None,
            CreatedAt = At,
            DispatchedAt = At,
            CompletedAt = At,
        };
    }

    private static Task<ExplainPlan> ExplainAsync(string connectionString, CapturedCommand command) =>
        ExplainAsync(connectionString, command.Sql, command.Parameters);

    private static async Task<ExplainPlan> ExplainAsync(
        string connectionString, string sql, IReadOnlyList<(string Name, object? Value)> parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        return await ExplainOnAsync(connection, sql, parameters);
    }

    private static async Task<ExplainPlan> ExplainOnAsync(
        NpgsqlConnection connection, string sql, IReadOnlyList<(string Name, object? Value)> parameters)
    {
        await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + sql, connection);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var json = (string)(await command.ExecuteScalarAsync())!;
        using var document = JsonDocument.Parse(json);
        var plan = new ExplainPlan();
        Walk(document.RootElement, plan);
        plan.Sql = sql;
        plan.Parameters = parameters;
        return plan;
    }

    private static void Walk(JsonElement element, ExplainPlan plan)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (element.TryGetProperty("Node Type", out var node))
                {
                    var type = node.GetString()!;
                    plan.NodeTypes.Add(type);
                    if (type == "Seq Scan"
                        && element.TryGetProperty("Relation Name", out var relation)
                        && relation.ValueKind == JsonValueKind.String)
                        plan.SequentialRelations.Add(relation.GetString()!);
                }
                if (element.TryGetProperty("Index Name", out var index) && index.ValueKind == JsonValueKind.String)
                    plan.IndexNames.Add(index.GetString()!);
                if (element.TryGetProperty("Shared Hit Blocks", out var hits))
                    plan.SharedBlocks += hits.GetInt64();
                if (element.TryGetProperty("Shared Read Blocks", out var reads))
                    plan.SharedBlocks += reads.GetInt64();
                foreach (var property in element.EnumerateObject())
                    Walk(property.Value, plan);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    Walk(item, plan);
                break;
        }
    }

    private sealed class ExplainPlan
    {
        public string Sql { get; set; } = "";
        public IReadOnlyList<(string Name, object? Value)> Parameters { get; set; } = [];
        public List<string> NodeTypes { get; } = [];
        public List<string> SequentialRelations { get; } = [];
        public List<string> IndexNames { get; } = [];
        public long SharedBlocks { get; set; }
    }

    private sealed class SqlCapture : DbCommandInterceptor
    {
        public List<CapturedCommand> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken)
        {
            Commands.Add(CapturedCommand.From(command));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed record CapturedCommand(string Sql, IReadOnlyList<(string Name, object? Value)> Parameters)
    {
        public static CapturedCommand From(DbCommand command)
        {
            var parameters = new List<(string, object?)>(command.Parameters.Count);
            foreach (DbParameter parameter in command.Parameters)
                parameters.Add((parameter.ParameterName, parameter.Value is DBNull ? null : parameter.Value));
            return new CapturedCommand(command.CommandText, parameters);
        }
    }
}
