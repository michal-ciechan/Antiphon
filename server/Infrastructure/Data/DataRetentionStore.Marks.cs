using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

// CARD-2896 S2. What the task retention mark pass reads and writes.
public sealed partial class DataRetentionStore
{
    private sealed record TaskRetentionTreeRow(Guid RootTaskId, int Members, bool Live, DateTime NewestAt, long EstimatedBytes);
    private sealed record TaskRetentionFactsRow(Guid RootTaskId, int Members, DateTime NewestAt, string Statuses, int Events,
        DateTime? NewestEventAt, int Notes, string NoteStates, Guid? NewestEventId);

    public string TaskReferenceInventoryVersion => TaskReferenceInventory.Version;

    public async Task<List<TaskRetentionTree>> ReadTaskRetentionTreesAsync(DateTime cutoff, CancellationToken ct)
    {
        var live = new TaskReferenceSqlScope(db.Model, "AgentTasks", "t")
            .NotIn("Status", AgentTaskStatus.Succeeded, AgentTaskStatus.Failed, AgentTaskStatus.Canceled);
        var sql = $"""
            WITH candidates AS (
                SELECT DISTINCT "RootTaskId" FROM "AgentTasks" WHERE COALESCE("CompletedAt", "CreatedAt") < @cutoff
            ), trees AS (
                SELECT t."RootTaskId" AS root, count(*)::int AS members, bool_or({live}) AS live,
                    max(COALESCE(t."CompletedAt", t."CreatedAt")) AS newest, sum(pg_column_size(t.*))::bigint AS task_bytes
                FROM "AgentTasks" t JOIN candidates c ON c."RootTaskId" = t."RootTaskId"
                GROUP BY t."RootTaskId"
            )
            SELECT trees.root AS "RootTaskId", trees.members AS "Members", trees.live AS "Live", trees.newest AS "NewestAt",
                CASE WHEN trees.newest < @cutoff
                    THEN trees.task_bytes + COALESCE((SELECT sum(pg_column_size(e.*)) FROM "AgentTaskEvents" e
                        JOIN "AgentTasks" m ON m."Id" = e."AgentTaskId" WHERE m."RootTaskId" = trees.root), 0)::bigint
                    ELSE 0 END AS "EstimatedBytes"
            FROM trees
            """;
        var rows = await db.Database.SqlQueryRaw<TaskRetentionTreeRow>(sql, new NpgsqlParameter("cutoff", cutoff)).ToListAsync(ct);
        return rows.Select(r => new TaskRetentionTree(r.RootTaskId, r.Members, r.Live, r.NewestAt, r.EstimatedBytes)).ToList();
    }

    public async Task<Dictionary<Guid, Guid>> ReadTaskRootsAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken ct)
    {
        if (taskIds.Count == 0)
            return [];
        var ids = taskIds.Distinct().ToArray();
        return await db.AgentTasks.AsNoTracking().Where(t => ids.Contains(t.Id))
            .Select(t => new { t.Id, t.RootTaskId })
            .ToDictionaryAsync(t => t.Id, t => t.RootTaskId, ct);
    }

    public async Task<List<Guid>> ReadEligibleTaskRootsAsync(List<Guid> roots, DateTime cutoff, HashSet<Guid> outboundTaskIds,
        CancellationToken ct) =>
        roots.Count == 0 ? [] : (await EligibleTaskTreesAsync(roots, cutoff, outboundTaskIds, ct)).Roots;

    public async Task<List<TaskRetentionTreeFacts>> ReadTaskRetentionTreeFactsAsync(IReadOnlyCollection<Guid> roots, CancellationToken ct)
    {
        if (roots.Count == 0)
            return [];
        const string sql = """
            SELECT t."RootTaskId" AS "RootTaskId", count(*)::int AS "Members",
                max(COALESCE(t."CompletedAt", t."CreatedAt")) AS "NewestAt",
                string_agg(t."Id"::text || ':' || t."Status"::text || ':' || COALESCE(t."ParentTaskId"::text, '') || ':' || t."Attempt"::text, ',' ORDER BY t."Id") AS "Statuses",
                COALESCE(sum(ev.n), 0)::int AS "Events", max(ev.newest) AS "NewestEventAt",
                (SELECT e."Id" FROM "AgentTaskEvents" e JOIN "AgentTasks" m ON m."Id" = e."AgentTaskId"
                    WHERE m."RootTaskId" = t."RootTaskId" ORDER BY e."At" DESC, e."Id" DESC LIMIT 1) AS "NewestEventId",
                COALESCE(sum(nt.n), 0)::int AS "Notes", COALESCE(string_agg(nt.states, ',' ORDER BY t."Id"), '') AS "NoteStates"
            FROM "AgentTasks" t
            LEFT JOIN LATERAL (SELECT count(*) AS n, max(e."At") AS newest FROM "AgentTaskEvents" e WHERE e."AgentTaskId" = t."Id") ev ON TRUE
            LEFT JOIN LATERAL (SELECT count(*) AS n, string_agg(n."Id"::text || ':' || n."State"::text, ',' ORDER BY n."Id") AS states
                FROM "AgentTaskLandNotifications" n WHERE n."TaskId" = t."Id") nt ON TRUE
            WHERE t."RootTaskId" = ANY(@roots)
            GROUP BY t."RootTaskId"
            """;
        var rows = await db.Database.SqlQueryRaw<TaskRetentionFactsRow>(sql, new NpgsqlParameter("roots", roots.Distinct().ToArray()))
            .ToListAsync(ct);
        return rows.Select(r => new TaskRetentionTreeFacts(r.RootTaskId, r.Members, r.NewestAt, r.Statuses, r.Events, r.NewestEventAt,
            r.Notes, r.NoteStates, r.NewestEventId)).ToList();
    }

    public Task<List<TaskRetentionMark>> ReadTaskRetentionMarksAsync(CancellationToken ct) =>
        db.TaskRetentionMarks.AsNoTracking().ToListAsync(ct);

    public async Task WriteTaskRetentionMarksAsync(IReadOnlyCollection<TaskRetentionMark> marks, IReadOnlyCollection<Guid> removals,
        CancellationToken ct)
    {
        var gone = removals.Concat(marks.Select(m => m.RootTaskId)).Distinct().ToArray();
        if (gone.Length == 0)
            return;
        await using var tx = await work.BeginAsync(ct, joinExisting: false);
        await db.TaskRetentionMarks.Where(m => gone.Contains(m.RootTaskId)).ExecuteDeleteAsync(ct);
        var added = marks.Select(m => new TaskRetentionMark
        {
            RootTaskId = m.RootTaskId, MarkedAt = m.MarkedAt, DeleteAfter = m.DeleteAfter, Fingerprint = m.Fingerprint,
            InventoryVersion = m.InventoryVersion, Members = m.Members, EstimatedBytes = m.EstimatedBytes, DeleteRefusal = m.DeleteRefusal,
        }).ToList();
        db.TaskRetentionMarks.AddRange(added);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        foreach (var mark in added)
            db.Entry(mark).State = EntityState.Detached;
    }
}
