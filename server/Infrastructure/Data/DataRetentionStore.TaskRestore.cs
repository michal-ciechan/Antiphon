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

    public async Task<List<TaskRetentionArchiveSummary>> ReadExpiredTaskRetentionArchivesAsync(DateTime before, int limit,
        CancellationToken ct) =>
        await db.TaskRetentionArchives.AsNoTracking()
            .Where(a => (a.RestoredAt ?? a.ArchivedAt) < before && a.ArchivedAt < before)
            .OrderBy(a => a.ArchivedAt).ThenBy(a => a.Id).Take(Math.Max(1, limit))
            .Select(a => new TaskRetentionArchiveSummary(a.Id, a.RootTaskId, a.ArchivedAt, a.MigrationId, a.ProductVersion, a.Members,
                a.Rows, a.Payload.Length, a.RestoredAt, a.RestoredBy))
            .ToListAsync(ct);

    public async Task<int> DeleteTaskRetentionArchivesAsync(IReadOnlyCollection<Guid> ids, DateTime before, CancellationToken ct)
    {
        var chosen = ids.Distinct().ToArray();
        if (chosen.Length == 0)
            return 0;
        // The age is checked again in the statement: a restore since the read moves the archive's clock.
        return await db.TaskRetentionArchives
            .Where(a => chosen.Contains(a.Id) && (a.RestoredAt ?? a.ArchivedAt) < before && a.ArchivedAt < before)
            .ExecuteDeleteAsync(ct);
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

        var rows = TaskTreeArchive.Decompress(archive.Payload);
        var manifest = JsonSerializer.Deserialize<Dictionary<string, TaskTreeArchiveEntry>>(archive.Manifest)!;
        var damaged = manifest.Keys.Union(rows.Keys, StringComparer.Ordinal)
            .Where(step => !manifest.TryGetValue(step, out var entry) || !rows.TryGetValue(step, out var stepRows)
                || TaskTreeArchive.Entry(stepRows) != entry)
            .Order(StringComparer.Ordinal).ToList();
        if (damaged.Count > 0)
            return Refuse(TaskRetentionRestoreStatus.Mismatch,
                $"archive {archive.Id}: the payload differs from its manifest in {string.Join(", ", damaged)}", archive.Id);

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
            var dropped = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var step in inserts)
            {
                var stepRows = rows.GetValueOrDefault(step.Name) ?? [];
                if (stepRows.Count == 0)
                    continue;
                var columns = await ColumnsAsync(step.Table, ct);
                var keys = RowKeys(stepRows[0]);
                foreach (var gone in keys.Where(k => !columns.ContainsKey(k)))
                    dropped.Add($"{step.Table}.{gone}");
                var insertable = keys.Where(k => columns.TryGetValue(k, out var c) && !c.Generated).ToList();
                var overriding = insertable.Any(k => columns[k].IdentityAlways) ? " OVERRIDING SYSTEM VALUE" : "";
                var list = string.Join(", ", insertable.Select(k => $"\"{k}\""));
                var inserted = await db.Database.ExecuteSqlRawAsync($"""
                    INSERT INTO "{step.Table}" ({list}){overriding}
                    SELECT {list} FROM jsonb_populate_recordset(NULL::"{step.Table}", @rows::jsonb)
                    """, [new NpgsqlParameter("rows", JsonArray(stepRows))], ct);
                if (inserted != stepRows.Count)
                    throw new TaskTreeArchiveMismatchException(
                        $"Task retention restore of archive {archive.Id}: {step.Name} inserted {inserted} of {stepRows.Count} rows.");
                report.Add(new(step.Name, step.Table, "insert", stepRows.Count, inserted, 0));
            }
            foreach (var step in nulled)
            {
                var stepRows = rows.GetValueOrDefault(step.Name) ?? [];
                if (stepRows.Count == 0)
                    continue;
                if (step.Key is null || step.NulledColumn is null)
                    throw new InvalidOperationException($"Task retention restore: {step.Name} has no single key to put its column back.");
                // Only where the column is still null: a value written since the delete wins.
                var put = await db.Database.ExecuteSqlRawAsync($"""
                    UPDATE "{step.Table}" t SET "{step.NulledColumn}" = x."{step.NulledColumn}"
                    FROM jsonb_populate_recordset(NULL::"{step.Table}", @rows::jsonb) x
                    WHERE t."{step.Key}" = x."{step.Key}" AND t."{step.NulledColumn}" IS NULL AND x."{step.NulledColumn}" IS NOT NULL
                    """, [new NpgsqlParameter("rows", JsonArray(stepRows))], ct);
                report.Add(new(step.Name, step.Table, "set-back", stepRows.Count, put, stepRows.Count - put));
            }

            if (request.DryRun)
            {
                await tx.RollbackAsync(ct);
                return new(TaskRetentionRestoreStatus.WouldRestore, null, archive.Id, archive.RootTaskId, true, report, [.. dropped], null);
            }
            var by = request.RestoredBy.Length <= 200 ? request.RestoredBy : request.RestoredBy[..200];
            await db.TaskRetentionArchives.Where(a => a.Id == archive.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.RestoredAt, request.Now).SetProperty(a => a.RestoredBy, by), ct);
            await tx.CommitAsync(ct);
            return new(TaskRetentionRestoreStatus.Restored, null, archive.Id, archive.RootTaskId, false, report, [.. dropped], request.Now);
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
        catch (TaskTreeArchiveMismatchException e)
        {
            return Refuse(TaskRetentionRestoreStatus.Mismatch, e.Message, archive.Id);
        }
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
