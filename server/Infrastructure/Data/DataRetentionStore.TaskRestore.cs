using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

// CARD-2896 S4. Putting a deleted task tree back from its archive, listing the archives, and their own retention.
public sealed partial class DataRetentionStore
{
    private sealed record StoredRestoreArchive(Guid Id, Guid RootTaskId, string MigrationId, string Manifest, byte[] Payload,
        DateTime? RestoredAt, string? RestoredBy);

    private sealed record TableColumn(string Name, bool Generated, bool IdentityAlways);

    public async Task<List<TaskRetentionArchiveSummary>> ListTaskRetentionArchivesAsync(Guid? root, int limit, CancellationToken ct)
    {
        var archives = db.TaskRetentionArchives.AsNoTracking();
        if (root is Guid id)
            archives = archives.Where(a => a.RootTaskId == id);
        return await archives.OrderByDescending(a => a.ArchivedAt).ThenBy(a => a.Id).Take(Math.Clamp(limit, 1, 1000))
            .Select(a => new TaskRetentionArchiveSummary(a.Id, a.RootTaskId, a.ArchivedAt, a.MigrationId, a.ProductVersion, a.Members,
                a.Rows, a.Payload.Length, a.RestoredAt, a.RestoredBy))
            .ToListAsync(ct);
    }

    public async Task<List<Guid>> ReadTaskRetentionRestoredRootsAsync(DateTime since, CancellationToken ct) =>
        await db.TaskRetentionArchives.AsNoTracking().Where(a => a.RestoredAt != null && a.RestoredAt > since)
            .Select(a => a.RootTaskId).Distinct().ToListAsync(ct);

    public async Task<List<TaskRetentionArchiveSummary>> ReadExpiredTaskRetentionArchivesAsync(DateTime before, DateTime restoredBefore,
        int limit, CancellationToken ct) =>
        await db.TaskRetentionArchives.AsNoTracking()
            .Where(a => (a.RestoredAt ?? a.ArchivedAt) < before && a.ArchivedAt < before
                && (a.RestoredAt == null || a.RestoredAt < restoredBefore))
            .OrderBy(a => a.ArchivedAt).ThenBy(a => a.Id).Take(Math.Max(1, limit))
            .Select(a => new TaskRetentionArchiveSummary(a.Id, a.RootTaskId, a.ArchivedAt, a.MigrationId, a.ProductVersion, a.Members,
                a.Rows, a.Payload.Length, a.RestoredAt, a.RestoredBy))
            .ToListAsync(ct);

    public async Task<int> DeleteTaskRetentionArchivesAsync(IReadOnlyCollection<Guid> ids, DateTime before, DateTime restoredBefore,
        CancellationToken ct)
    {
        var chosen = ids.Distinct().ToArray();
        if (chosen.Length == 0)
            return 0;
        // Expiry may reach a legacy archive before the scheduled backfill.
        await using var tx = await work.BeginAsync(ct);
        await BackfillWorkerTaskEndsAsync(chosen, ct);
        // The age is checked again in the statement: a restore since the read moves the archive's clock.
        var deleted = await db.TaskRetentionArchives
            .Where(a => chosen.Contains(a.Id) && (a.RestoredAt ?? a.ArchivedAt) < before && a.ArchivedAt < before
                && a.WorkerEndsRecorded != null
                && (a.RestoredAt == null || a.RestoredAt < restoredBefore))
            .ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
        return deleted;
    }

    public async Task<TaskRetentionRestoreResult> RestoreTaskRetentionArchiveAsync(TaskRetentionRestoreRequest request, CancellationToken ct)
    {
        TaskRetentionRestoreResult Refuse(TaskRetentionRestoreStatus status, string detail, Guid? archive = null) =>
            new(status, detail, archive, request.RootTaskId, request.DryRun, [], [], null);

        var (steps, _) = Plan();
        await using var tx = await work.BeginAsync(ct, joinExisting: false);
        var archive = await ChooseArchiveAsync(request, ct);
        if (archive is null)
            return Refuse(TaskRetentionRestoreStatus.NotFound, request.ArchiveId is Guid id
                ? $"no archive {id} of tree {request.RootTaskId}"
                : $"no archive of tree {request.RootTaskId}");
        if (archive.RestoredAt is DateTime restoredAt && !request.Again)
            return Refuse(TaskRetentionRestoreStatus.AlreadyRestored,
                $"archive {archive.Id} was restored at {restoredAt:O} by {archive.RestoredBy}; pass --again to use it once more", archive.Id);

        var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToList();
        var newest = applied.LastOrDefault() ?? "";
        if (!applied.Contains(archive.MigrationId, StringComparer.Ordinal) && string.CompareOrdinal(archive.MigrationId, newest) > 0)
            return Refuse(TaskRetentionRestoreStatus.NewerMigration,
                $"archive {archive.Id} comes from migration {archive.MigrationId}, newer than this database's {newest}", archive.Id);

        var rows = VerifiedRows(archive.Id, archive.Payload, archive.Manifest, out var mismatch);
        if (rows is null)
            return Refuse(TaskRetentionRestoreStatus.Mismatch, mismatch!, archive.Id);

        // The mark went with the tree and does not come back: a restored tree waits a new window (ReadTaskRetentionRestoredRootsAsync).
        var byName = steps.ToDictionary(s => s.Name, StringComparer.Ordinal);
        var unknown = rows.Where(p => p.Value.Count > 0 && p.Key != MarkStep && !byName.ContainsKey(p.Key)).Select(p => p.Key)
            .Order(StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
            return Refuse(TaskRetentionRestoreStatus.UnknownStep,
                $"archive {archive.Id} holds rows of {string.Join(", ", unknown)}, which the current plan does not know; restore them by hand",
                archive.Id);

        // Parents first: the deletes ran dependents first, so they run backwards; the set-null columns go back last.
        var inserts = steps.Where(s => s.Kind == TaskTreeDeleteKind.Delete && s.Name != MarkStep).Reverse().ToList();
        var nulled = steps.Where(s => s.Kind == TaskTreeDeleteKind.SetNull).ToList();
        var currentTable = "";
        try
        {
            var existing = new List<string>();
            foreach (var step in inserts.Where(s => s.Key is not null && rows.GetValueOrDefault(s.Name) is { Count: > 0 }))
            {
                var count = await db.Database.SqlQueryRaw<int>($"""
                    SELECT count(*)::int AS "Value" FROM "{step.Table}" t
                    WHERE t."{step.Key}" IN (SELECT x."{step.Key}" FROM jsonb_populate_recordset(NULL::"{step.Table}", @rows::jsonb) x)
                    """, new NpgsqlParameter("rows", JsonArray(rows[step.Name]))).SingleAsync(ct);
                if (count > 0)
                    existing.Add($"{step.Table}: {count}");
            }
            if (existing.Count > 0)
                return Refuse(TaskRetentionRestoreStatus.IdsExist,
                    $"rows of archive {archive.Id} exist already ({string.Join(", ", existing)}); nothing was restored", archive.Id);

            var report = new List<TaskRetentionRestoreStep>();
            var adjustments = new List<TaskRetentionRestoreAdjustment>();
            var dropped = new SortedSet<string>(StringComparer.Ordinal);
            var added = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var step in inserts)
            {
                var stepRows = rows.GetValueOrDefault(step.Name) ?? [];
                if (stepRows.Count == 0)
                    continue;
                currentTable = step.Table;
                var columns = await ColumnsAsync(step.Table, ct);
                var keys = RowKeys(stepRows[0]);
                foreach (var gone in keys.Where(k => !columns.ContainsKey(k)))
                    dropped.Add($"{step.Table}.{gone}");
                foreach (var plus in columns.Values.Where(c => !c.Generated && !keys.Contains(c.Name)))
                    added.Add($"{step.Table}.{plus.Name}");
                var insertable = keys.Where(k => columns.TryGetValue(k, out var c) && !c.Generated).ToList();
                var overriding = insertable.Any(k => columns[k].IdentityAlways) ? " OVERRIDING SYSTEM VALUE" : "";
                var list = string.Join(", ", insertable.Select(k => $"\"{k}\""));

                // D-1: what the database would have done when a row this tree names went away after the delete (an ended
                // session removed by session retention, a deleted card or project). The archive itself keeps every row.
                await db.Database.ExecuteSqlRawAsync($"""
                    CREATE TEMP TABLE "{RestoreRows}" ON COMMIT DROP AS
                    SELECT * FROM jsonb_populate_recordset(NULL::"{step.Table}", @rows::jsonb)
                    """, [new NpgsqlParameter("rows", JsonArray(stepRows))], ct);
                var keysOut = await ForeignKeysAsync(step.Table, ct);
                var changes = new Dictionary<(string Constraint, string Action), TaskRetentionRestoreAdjustment>();
                // Until nothing changes: a row left out can leave out a row of the same table that names it.
                while (true)
                {
                    var changedThisRound = false;
                    foreach (var key in keysOut)
                    {
                        var clears = key.OnDelete == "n";
                        var changed = await db.Database.ExecuteSqlRawAsync(MissingTargetSql(key, step.Table, clears), ct);
                        if (changed == 0)
                            continue;
                        changedThisRound = true;
                        var action = clears ? "cleared" : "left-out";
                        var known = changes.GetValueOrDefault((key.Name, action));
                        changes[(key.Name, action)] = new TaskRetentionRestoreAdjustment(step.Table, key.Name, string.Join(",", key.Columns),
                            key.Target, action, (known?.Rows ?? 0) + changed);
                    }
                    if (!changedThisRound)
                        break;
                }
                // The tree's own tasks are what is restored: a task that would be left out refuses the whole restore instead.
                if (step.Table == TasksTable && changes.Keys.FirstOrDefault(k => k.Action == "left-out") is { Constraint: { } taskKey })
                    return Refuse(TaskRetentionRestoreStatus.MissingReference,
                        $"a task of archive {archive.Id} names a row that is gone ({taskKey}); a tree does not come back without its tasks; nothing was restored",
                        archive.Id);
                adjustments.AddRange(changes.Values);
                var expected = await db.Database.SqlQueryRaw<int>($"""SELECT count(*)::int AS "Value" FROM "{RestoreRows}" """).SingleAsync(ct);
                var inserted = expected == 0 ? 0 : await db.Database.ExecuteSqlRawAsync($"""
                    INSERT INTO "{step.Table}" ({list}){overriding}
                    SELECT {list} FROM "{RestoreRows}"
                    """, ct);
                await db.Database.ExecuteSqlRawAsync($"""DROP TABLE "{RestoreRows}" """, ct);
                if (inserted != expected)
                    throw new TaskTreeArchiveMismatchException(
                        $"Task retention restore of archive {archive.Id}: {step.Name} inserted {inserted} of {expected} rows.");
                report.Add(new(step.Name, step.Table, "insert", stepRows.Count, inserted, stepRows.Count - inserted));
            }
            foreach (var step in nulled)
            {
                var stepRows = rows.GetValueOrDefault(step.Name) ?? [];
                if (stepRows.Count == 0)
                    continue;
                if (step.Key is null || step.NulledColumn is null)
                    throw new InvalidOperationException($"Task retention restore: {step.Name} has no single key to put its column back.");
                currentTable = step.Table;
                // Only where the column is still null (a value written since the delete wins), and only where its target is back.
                var target = (await ForeignKeysAsync(step.Table, ct))
                    .FirstOrDefault(k => k.Columns.Length == 1 && k.Columns[0] == step.NulledColumn);
                var targetExists = target is null ? "" :
                    $"""AND EXISTS (SELECT 1 FROM "{target.Target}" r WHERE r."{target.TargetColumns[0]}" = x."{step.NulledColumn}")""";
                var put = await db.Database.ExecuteSqlRawAsync($"""
                    UPDATE "{step.Table}" t SET "{step.NulledColumn}" = x."{step.NulledColumn}"
                    FROM jsonb_populate_recordset(NULL::"{step.Table}", @rows::jsonb) x
                    WHERE t."{step.Key}" = x."{step.Key}" AND t."{step.NulledColumn}" IS NULL AND x."{step.NulledColumn}" IS NOT NULL
                    {targetExists}
                    """, [new NpgsqlParameter("rows", JsonArray(stepRows))], ct);
                report.Add(new(step.Name, step.Table, "set-back", stepRows.Count, put, stepRows.Count - put));
            }

            var restored = new TaskRetentionRestoreResult(TaskRetentionRestoreStatus.WouldRestore, null, archive.Id, archive.RootTaskId, true,
                report, [.. dropped], null)
            {
                AddedColumns = [.. added],
                Adjustments = adjustments,
            };
            if (request.DryRun)
            {
                await tx.RollbackAsync(ct);
                return restored;
            }
            var by = request.RestoredBy.Length <= 200 ? request.RestoredBy : request.RestoredBy[..200];
            await db.WorkerTaskEnds.Where(e => db.AgentTasks.Any(t => t.RootTaskId == archive.RootTaskId && t.Id == e.TaskId))
                .ExecuteDeleteAsync(ct);
            await db.TaskRetentionArchives.Where(a => a.Id == archive.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.RestoredAt, request.Now).SetProperty(a => a.RestoredBy, by)
                    .SetProperty(a => a.WorkerEndsRecorded, true), ct);
            await tx.CommitAsync(ct);
            return restored with { Status = TaskRetentionRestoreStatus.Restored, DryRun = false, RestoredAt = request.Now };
        }
        catch (Exception e) when (Postgres(e)?.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Refuse(TaskRetentionRestoreStatus.IdsExist,
                $"a row of archive {archive.Id} exists already ({Postgres(e)!.ConstraintName}); nothing was restored", archive.Id);
        }
        catch (Exception e) when (Postgres(e)?.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            return Refuse(TaskRetentionRestoreStatus.MissingReference,
                $"a row of archive {archive.Id} names a row that is gone ({Postgres(e)!.ConstraintName}); nothing was restored", archive.Id);
        }
        catch (Exception e) when (Postgres(e) is { } postgres && (postgres.SqlState.StartsWith("22", StringComparison.Ordinal)
            || postgres.SqlState is PostgresErrorCodes.DatatypeMismatch or PostgresErrorCodes.NotNullViolation))
        {
            // The message would quote the archived value: only the table and the state are said.
            return Refuse(TaskRetentionRestoreStatus.IncompatibleColumn,
                $"rows of archive {archive.Id} do not fit {currentTable} as it is now (SQLSTATE {Postgres(e)!.SqlState}); nothing was restored",
                archive.Id);
        }
        catch (TaskTreeArchiveMismatchException e)
        {
            return Refuse(TaskRetentionRestoreStatus.Mismatch, e.Message, archive.Id);
        }
    }

    private static Dictionary<string, List<string>>? VerifiedRows(Guid id, byte[] payload, string manifestJson, out string? mismatch)
    {
        try
        {
            var rows = TaskTreeArchive.Decompress(payload);
            var manifest = JsonSerializer.Deserialize<Dictionary<string, TaskTreeArchiveEntry>>(manifestJson)
                ?? throw new JsonException();
            var damaged = manifest.Keys.Union(rows.Keys, StringComparer.Ordinal)
                .Where(step => !manifest.TryGetValue(step, out var entry) || !rows.TryGetValue(step, out var stepRows)
                    || TaskTreeArchive.Entry(stepRows) != entry)
                .Order(StringComparer.Ordinal).ToList();
            mismatch = damaged.Count == 0 ? null : $"archive {id}: the payload differs from its manifest in {string.Join(", ", damaged)}";
            return mismatch is null ? rows : null;
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            mismatch = $"archive {id}: the payload or the manifest cannot be read ({e.GetType().FullName})";
            return null;
        }
    }

    private const string RestoreRows = "task_retention_restore_rows";
    private const string TasksTable = "AgentTasks";

    private sealed record ForeignKey(string Name, string[] Columns, string Target, string[] TargetColumns, string OnDelete);

    /// <summary>The foreign keys of a table as the database has them now: columns, target, and what a delete of the target does.</summary>
    private async Task<List<ForeignKey>> ForeignKeysAsync(string table, CancellationToken ct) =>
        await db.Database.SqlQueryRaw<ForeignKey>("""
            SELECT c.conname::text AS "Name",
                ARRAY(SELECT a.attname::text FROM unnest(c.conkey) WITH ORDINALITY k(n, i)
                      JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = k.n ORDER BY k.i) AS "Columns",
                t.relname::text AS "Target",
                ARRAY(SELECT a.attname::text FROM unnest(c.confkey) WITH ORDINALITY k(n, i)
                      JOIN pg_attribute a ON a.attrelid = c.confrelid AND a.attnum = k.n ORDER BY k.i) AS "TargetColumns",
                c.confdeltype::text AS "OnDelete"
            FROM pg_constraint c
            JOIN pg_class r ON r.oid = c.conrelid
            JOIN pg_namespace n ON n.oid = r.relnamespace
            JOIN pg_class t ON t.oid = c.confrelid
            WHERE c.contype = 'f' AND r.relname = @table AND n.nspname = current_schema()
            ORDER BY c.conname
            """, new NpgsqlParameter("table", table)).ToListAsync(ct);

    /// <summary>
    /// The staged rows whose target is gone: a set-null key clears the link, any other key leaves the row out (it could not exist
    /// without its target). A key into the table itself also finds its target among the staged rows.
    /// </summary>
    private static string MissingTargetSql(ForeignKey key, string table, bool clears)
    {
        var named = string.Join(" AND ", key.Columns.Select(c => $"x.\"{c}\" IS NOT NULL"));
        var match = string.Join(" AND ", key.Columns.Zip(key.TargetColumns, (c, target) => $"r.\"{target}\" = x.\"{c}\""));
        var found = $"EXISTS (SELECT 1 FROM \"{key.Target}\" r WHERE {match})";
        if (key.Target == table)
            found += $" OR EXISTS (SELECT 1 FROM \"{RestoreRows}\" r WHERE {match})";
        var where = $"{named} AND NOT ({found})";
        return clears
            ? $"UPDATE \"{RestoreRows}\" x SET {string.Join(", ", key.Columns.Select(c => $"\"{c}\" = NULL"))} WHERE {where}"
            : $"DELETE FROM \"{RestoreRows}\" x WHERE {where}";
    }

    private const string MarkStep = "TaskRetentionMarks.RootTaskId";

    /// <summary>The archive to restore, locked: the one named, or the newest of the tree not yet restored, else the newest.</summary>
    private async Task<StoredRestoreArchive?> ChooseArchiveAsync(TaskRetentionRestoreRequest request, CancellationToken ct)
    {
        var candidates = await db.Database.SqlQueryRaw<StoredRestoreArchive>("""
            SELECT "Id", "RootTaskId", "MigrationId", "Manifest"::text AS "Manifest", "Payload", "RestoredAt", "RestoredBy"
            FROM "TaskRetentionArchives"
            WHERE "RootTaskId" = @root AND (@archive::uuid IS NULL OR "Id" = @archive::uuid)
            ORDER BY ("RestoredAt" IS NULL) DESC, "ArchivedAt" DESC, "Id"
            LIMIT 1
            FOR UPDATE
            """,
            new NpgsqlParameter("root", request.RootTaskId),
            new NpgsqlParameter("archive", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)request.ArchiveId ?? DBNull.Value })
            .ToListAsync(ct);
        return candidates.SingleOrDefault();
    }

    private async Task<Dictionary<string, TableColumn>> ColumnsAsync(string table, CancellationToken ct) =>
        await db.Database.SqlQueryRaw<TableColumn>("""
            SELECT column_name::text AS "Name", COALESCE(is_generated = 'ALWAYS', false) AS "Generated",
                COALESCE(identity_generation = 'ALWAYS', false) AS "IdentityAlways"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = @table
            """, new NpgsqlParameter("table", table)).ToDictionaryAsync(c => c.Name, StringComparer.Ordinal, ct);

    private static List<string> RowKeys(string row)
    {
        using var document = JsonDocument.Parse(row);
        return document.RootElement.EnumerateObject().Select(p => p.Name).ToList();
    }

    private static string JsonArray(IEnumerable<string> rows) => "[" + string.Join(",", rows) + "]";
}
