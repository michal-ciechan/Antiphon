using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Antiphon.Server.Infrastructure.Data;

public sealed partial class DataRetentionStore
{
    // Project just the fields needed from the locked, verified tree. PostgreSQL emits jsonb columns
    // as nested objects, so deserializing the whole EF entity (which maps them to strings) is unsafe.
    private sealed record ArchivedTask(Guid Id, Guid RootTaskId, Guid? AgentId, Guid? AgentSessionId,
        AgentTaskStatus Status, DateTimeOffset? CompletedAt, int Attempt, WorkspaceMode Workspace,
        string? RemoteWorktreePath, string? RemoteWorktreeResidue, string? RemoteWorkspaceSlotId,
        DateTimeOffset? RemoteWorkspaceSlotReleasedAt, DateTimeOffset? LandRequestedAt, DateTimeOffset? LandStartedAt);
    private sealed record ArchivedRetirement(Guid TaskId, int TaskAttempt, WorktreeRetirementState State);

    private static IEnumerable<WorkerTaskEnd> WorkerEnds(Guid root, IReadOnlyDictionary<string, List<string>> rows)
    {
        // Landings, mirror bindings and unresolved sync debt hold the tree in task retention.
        // Without an attempt-bound retirement we cannot infer clearance from a historical event.
        var retired = (rows.GetValueOrDefault("TaskWorktreeRetirements.TaskId") ?? [])
            .Select(row => JsonSerializer.Deserialize<ArchivedRetirement>(row) ?? throw new JsonException())
            .Where(r => r.State == WorktreeRetirementState.Complete)
            .Select(r => (r.TaskId, r.TaskAttempt)).ToHashSet();
        foreach (var row in rows[TasksTable])
        {
            var task = JsonSerializer.Deserialize<ArchivedTask>(row);
            if (task == null || task.Id == Guid.Empty || task.RootTaskId != root)
                throw new JsonException("Task archive member has no matching tree.");
            var terminal = task.Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled;
            yield return new WorkerTaskEnd
            {
                TaskId = task.Id, AgentId = task.AgentId, SessionId = task.AgentSessionId,
                CompletedAt = terminal ? task.CompletedAt?.UtcDateTime : null,
                WorkCleared = terminal && task.CompletedAt != null && task.LandRequestedAt == null && task.LandStartedAt == null
                    && task.RemoteWorktreePath == null && task.RemoteWorktreeResidue == null
                    && (task.RemoteWorkspaceSlotId == null || task.RemoteWorkspaceSlotReleasedAt != null)
                    && (task.Workspace == WorkspaceMode.ReadOnly || retired.Contains((task.Id, task.Attempt))),
            };
        }
    }

    private Task WriteWorkerTaskEndsAsync(IEnumerable<WorkerTaskEnd> ends, bool backfill, CancellationToken ct)
    {
        // Only a fresh deletion may supersede a receipt. A legacy archive cannot override live or newer evidence.
        var filter = backfill ? """WHERE NOT EXISTS (SELECT FROM "AgentTasks" t WHERE t."Id" = e."TaskId")""" : "";
        var conflict = backfill ? "NOTHING" : """
            UPDATE SET "AgentId" = EXCLUDED."AgentId", "SessionId" = EXCLUDED."SessionId",
                "CompletedAt" = EXCLUDED."CompletedAt", "WorkCleared" = EXCLUDED."WorkCleared",
                "PrunedSessionLastActivityAt" = NULL
            """;
        return db.Database.ExecuteSqlRawAsync($"""
            INSERT INTO "WorkerTaskEnds" ("TaskId", "AgentId", "SessionId", "CompletedAt", "WorkCleared")
            SELECT e."TaskId", e."AgentId", e."SessionId", e."CompletedAt", e."WorkCleared"
            FROM jsonb_populate_recordset(NULL::"WorkerTaskEnds", @ends::jsonb) e
            {filter}
            ON CONFLICT ("TaskId") DO {conflict}
            """, [new NpgsqlParameter("ends", JsonSerializer.Serialize(ends))], ct);
    }

    public async Task<int> BackfillWorkerTaskEndsAsync(CancellationToken ct)
    {
        await using var tx = await work.BeginAsync(ct);
        var count = await BackfillWorkerTaskEndsAsync(null, ct);
        await tx.CommitAsync(ct);
        return count;
    }

    private async Task<int> BackfillWorkerTaskEndsAsync(Guid[]? chosen, CancellationToken ct)
    {
        // Lock IDs first, then inflate just one payload at a time. A rejected archive cannot starve later batches.
        var ids = await db.Database.SqlQueryRaw<Guid>("""
            SELECT "Id" AS "Value" FROM "TaskRetentionArchives"
            WHERE "WorkerEndsRecorded" IS NULL AND (@ids IS NULL OR "Id" = ANY(@ids))
            ORDER BY "ArchivedAt", "Id" LIMIT 16 FOR UPDATE SKIP LOCKED
            """, new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = (object?)chosen ?? DBNull.Value })
            .ToListAsync(ct);
        foreach (var id in ids)
        {
            var archive = await db.TaskRetentionArchives.AsNoTracking().SingleAsync(a => a.Id == id, ct);
            var rows = VerifiedRows(id, archive.Payload, archive.Manifest, out _);
            var valid = false;
            if (rows != null && rows.TryGetValue(TasksTable, out var tasks) && tasks.Count == archive.Members)
            {
                try
                {
                    var ends = WorkerEnds(archive.RootTaskId, rows).ToList();
                    valid = ends.Any(e => e.TaskId == archive.RootTaskId) && ends.Select(e => e.TaskId).Distinct().Count() == ends.Count;
                    if (valid && archive.RestoredAt == null)
                        await WriteWorkerTaskEndsAsync(ends, backfill: true, ct);
                }
                catch (Exception e) when (e is JsonException or ArgumentNullException)
                {
                    // A matching manifest alone does not prove a usable task identity.
                    valid = false;
                }
            }
            if (!valid)
                logger?.LogWarning("Worker task evidence skipped unreadable archive {ArchiveId} for tree {RootTaskId}", id, archive.RootTaskId);
            await db.TaskRetentionArchives.Where(a => a.Id == id)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.WorkerEndsRecorded, valid), ct);
        }
        return ids.Count;
    }
}
