using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

public sealed partial class DataRetentionStore
{
    public Task<List<WorkerArchiveRow>> SweepWorkersAsync(DateTime now, bool execute, int batchSize, CancellationToken ct)
    {
        // One snapshot for preview and execution. Only enum constants enter the SQL text.
        // Reuse the task's *current* landing, created after completion. LandAttempt counts
        // publication retries, so it cannot establish the executing task's Attempt.
        var sql = $"""
            WITH RECURSIVE workers AS MATERIALIZED (
                SELECT a."Id" AS id, a."Name" AS name, a.xmin::text AS version, a."WorkerArchiveMarkedAt" AS marked,
                       CASE WHEN pg_input_is_valid(a."PersistentSessionId", 'uuid') THEN a."PersistentSessionId"::uuid END AS pointer,
                       CASE
                         -- PoolDelegateRelease.CanRelease plus the stopped, unreserved requirement.
                         WHEN NOT a."IsPoolDelegate" OR a."Status" <> {(int)AgentStatus.Stopped} OR a."AlwaysOn"
                           OR a."BoardId" IS NOT NULL OR a."StandingSpecialistRole" IS NOT NULL
                           OR a."StandingSpecialistOwnerId" IS NOT NULL THEN 'not_releasable'
                         WHEN a."PoolIdleSince" IS NOT NULL OR a."PoolReservedForRootTaskId" IS NOT NULL THEN 'reserved'
                         WHEN a."PoolKillRetries" > 0 THEN 'kill_unresolved'
                         WHEN a."UpdatedAt" > @cutoff THEN 'recent'
                         WHEN a."CurrentCardId" IS NOT NULL OR EXISTS (SELECT FROM "Cards" c WHERE c."AssignedAgentId" = a."Id")
                           OR EXISTS (SELECT FROM "ChatChannels" c WHERE c."AgentId" = a."Id")
                           OR EXISTS (SELECT FROM "Schedules" s WHERE s."AgentId" = a."Id" OR s."CreatorAgentId" = a."Id")
                           THEN 'assigned'
                         WHEN EXISTS (SELECT FROM "Agents" owner WHERE owner."StandingSpecialistOwnerId" = a."Id")
                           OR EXISTS (SELECT FROM "KeepSixOrchestrators" k WHERE k."AgentId" = a."Id")
                           OR EXISTS (SELECT FROM "StandingSpecialistRoutings" r WHERE r."AgentId" = a."Id")
                           OR EXISTS (SELECT FROM "StandingSpecialistCandidateStates" c WHERE c."AgentId" = a."Id" OR c."PhysicalAgentId" = a."Id")
                           OR EXISTS (SELECT FROM "AgentSessions" s WHERE s."StandingAgentId" = a."Id")
                           THEN 'standing'
                         WHEN EXISTS (SELECT FROM "RoutingPins" p WHERE p."AgentId" = a."Id" AND p."ClearedAt" IS NULL
                                      AND (p."NotAfter" IS NULL OR p."NotAfter" > @now))
                           OR EXISTS (SELECT FROM "AgentPinnedInstructions" p WHERE p."AgentId" = a."Id" AND p."RevokedAt" IS NULL)
                           THEN 'pinned'
                         WHEN EXISTS (SELECT FROM "AgentSupervisionStates" s WHERE s."AgentId" = a."Id"
                              AND (s."ContinuityHeldAt" IS NOT NULL OR s."HerdrFailureHeldAt" IS NOT NULL
                                OR s."ActiveCompactionRecoveryId" IS NOT NULL OR s."NextRestartAt" IS NOT NULL
                                OR s."CapacityWaitId" IS NOT NULL))
                           THEN 'recovery'
                       END AS reason
                FROM "Agents" a WHERE a."WorkerArchivedAt" IS NULL
                    AND ((a."IsPoolDelegate" AND a."Status" = {(int)AgentStatus.Stopped}) OR a."WorkerArchiveMarkedAt" IS NOT NULL)
            ), ends AS (
                SELECT e.* FROM "WorkerTaskEnds" e
                WHERE NOT EXISTS (SELECT FROM "AgentTasks" t WHERE t."Id" = e."TaskId")
            ), tasks AS MATERIALIZED (
                SELECT t."Id" AS id, t."AgentId" AS owner, t."AgentSessionId" AS sid,
                       t."ParentTaskId" AS parent, t."ParentSessionId" AS caller,
                       NULL::timestamptz AS pruned,
                       CASE
                         WHEN t."Status" NOT IN ({(int)AgentTaskStatus.Succeeded}, {(int)AgentTaskStatus.Failed}, {(int)AgentTaskStatus.Canceled})
                           OR t."CompletedAt" IS NULL THEN 'task_open'
                         WHEN t."CompletedAt" > @cutoff THEN 'recent'
                         WHEN t."CapacityWaitId" IS NOT NULL OR t."CapacityWaitRetained" THEN 'recovery'
                         WHEN t."ReleasedSeatAnswer" IS NOT NULL AND t."ReleasedSeatAnswerAcceptedAt" IS NULL THEN 'pending_input'
                         WHEN t."LandRequestedAt" IS NOT NULL OR t."LandStartedAt" IS NOT NULL
                           OR EXISTS (SELECT FROM "AgentTaskLandRequests" r WHERE r."TaskId" = t."Id"
                               AND r."State" NOT IN ({(int)LandRequestState.Completed}, {(int)LandRequestState.Superseded}, {(int)LandRequestState.Canceled}))
                           THEN 'pending_land'
                         WHEN t."RemoteWorktreePath" IS NOT NULL OR t."RemoteWorktreeResidue" IS NOT NULL
                           OR t."VerificationCleanupResidue" IS NOT NULL
                           OR (t."RemoteWorkspaceSlotId" IS NOT NULL AND t."RemoteWorkspaceSlotReleasedAt" IS NULL)
                           OR EXISTS (SELECT FROM "TaskWorktreeMirrorBindings" b WHERE b."TaskId" = t."Id")
                           THEN 'workspace_residue'
                         WHEN t."ActiveLandingId" IS NOT NULL AND NOT EXISTS (
                                SELECT FROM "AgentTaskLandings" l WHERE l."Id" = t."ActiveLandingId" AND l."TaskId" = t."Id"
                                  AND l."Active" AND l."CreatedAt" >= t."CompletedAt"
                                  AND l."Publication" IN ({(int)LandPublicationOutcome.Landed}, {(int)LandPublicationOutcome.AlreadyPresent})
                                  AND l."Cleanup" = {(int)LandCleanupStatus.Complete}) THEN 'landing_unproved'
                         WHEN t."Workspace" <> {(int)WorkspaceMode.ReadOnly} AND t."ActiveLandingId" IS NULL
                           AND NOT EXISTS (SELECT FROM "TaskWorktreeRetirements" r WHERE r."TaskId" = t."Id"
                              AND r."TaskAttempt" = t."Attempt" AND r."State" = {(int)WorktreeRetirementState.Complete})
                           THEN 'work_unproved'
                       END AS reason
                FROM "AgentTasks" t
                UNION ALL
                SELECT "TaskId", "AgentId", "SessionId", NULL, NULL, "PrunedSessionLastActivityAt",
                       CASE WHEN "CompletedAt" IS NULL OR NOT "WorkCleared" THEN 'work_unproved'
                            WHEN "CompletedAt" > @cutoff THEN 'recent' END
                FROM ends
            ), owners AS (
                -- Anchor in both directions. A seat can outlive a task and several tasks can share a session.
                SELECT owner, sid FROM tasks
                UNION SELECT "AgentId", "SessionId" FROM "AgentTaskParks"
                UNION SELECT w.id, t.sid FROM workers w JOIN tasks t ON t.sid = w.pointer
            ), roots AS (
                SELECT t.owner, t.id FROM tasks t
                UNION SELECT o.owner, t.id FROM owners o JOIN tasks t ON t.sid = o.sid
                UNION SELECT o.owner, t.id FROM owners o JOIN tasks t ON t.caller = o.sid
                UNION SELECT "AgentId", "TaskId" FROM "AgentTaskParks"
            ), related(worker, task) AS (
                -- UNION deduplicates shared paths and terminates even on cyclic legacy links.
                SELECT w.id, r.id FROM workers w JOIN roots r ON r.owner = w.id
                UNION
                SELECT p.worker, t.id FROM related p JOIN tasks t ON t.parent = p.task
            ), history AS (
                SELECT r.worker, t.id, t.sid, t.owner, t.pruned, t.reason
                FROM related r JOIN tasks t ON t.id = r.task
            ), checks AS (
                SELECT h.worker, h.sid, h.owner, coalesce(h.reason, CASE
                    WHEN h.sid IN (SELECT sid FROM owners WHERE sid IS NOT NULL GROUP BY sid HAVING count(DISTINCT owner) > 1)
                      THEN 'session_ambiguous'
                    WHEN h.sid IS NULL OR (s."Id" IS NULL AND h.pruned IS NULL) THEN 'session_missing'
                    WHEN s."StandingAgentId" IS NOT NULL OR s."Status" NOT IN ({(int)SessionStatus.Stopped}, {(int)SessionStatus.Failed})
                      THEN 'session_active'
                    WHEN s."Id" IS NOT NULL AND (s."EndedAt" IS NULL OR (s."ExitCode" IS NULL AND coalesce(s."ExitSignal", 0) <= 0
                      AND NOT EXISTS (SELECT FROM "RunnerSeatReleases" r WHERE r."SessionId" = h.sid
                        AND r."AcceptedStartedAt" = s."StartedAt" AND r."RunnerId" = s."RunnerId" AND r."RunnerStoreId" = s."RunnerStoreId"
                        AND r."State" = {(int)RunnerSeatReleaseState.Confirmed} AND r."ConfirmedAt" IS NOT NULL)))
                      THEN 'exit_unknown'
                    WHEN greatest(s."LastSeenAt", s."EndedAt", s."CodexTokenCountAt", s."LaunchResumedAt", s."StartedAt",
                                  s."InteractiveLaunchCompletedAt", CASE WHEN s."Id" IS NULL THEN h.pruned END) > @cutoff
                      OR EXISTS (SELECT FROM "TranscriptEntries" e WHERE e."AgentSessionId" = h.sid
                         AND greatest(e."CreatedAt", e."Timestamp") > @cutoff) THEN 'recent'
                    WHEN EXISTS (SELECT FROM "AgentTaskParks" p WHERE (p."TaskId" = h.id OR p."SessionId" = h.sid OR p."AgentId" = h.worker)
                         AND (p."State" <> {(int)AgentTaskParkState.Resumed}
                              OR p."SyncState" IN ({(int)AgentTaskParkSyncState.Pending}, {(int)AgentTaskParkSyncState.Held}))) THEN 'parked'
                    WHEN EXISTS (SELECT FROM "RunnerSeatReleases" r
                         WHERE (r."SessionId" = h.sid OR r."TaskId" = h.id OR r."AgentId" = h.worker)
                           AND (r."State" <> {(int)RunnerSeatReleaseState.Confirmed} OR r."ConfirmedAt" IS NULL))
                      OR EXISTS (SELECT FROM "AgentIncidents" i WHERE (i."SessionId" = h.sid OR i."AgentId" = h.worker)
                         AND i."Kind" = {(int)AgentIncidentKind.DelegateReleaseUnresolved}) THEN 'release_unresolved'
                    WHEN EXISTS (SELECT FROM "AgentTaskSyncDebts" d WHERE d."TaskId" = h.id
                         AND d."State" IN ({(int)AgentTaskSyncDebtState.Pending}, {(int)AgentTaskSyncDebtState.Ready}, {(int)AgentTaskSyncDebtState.Held}))
                      OR EXISTS (SELECT FROM "WorkspaceUseReservations" u WHERE u."Active" AND (u."TaskId" = h.id OR u."SessionId" = h.sid))
                      THEN 'workspace_debt'
                    WHEN EXISTS (SELECT FROM "SessionQueuedMessages" m WHERE m."AgentSessionId" = h.sid
                         AND (m."Status" = {(int)QueuedMessageStatus.Pending}
                           OR (m."Status" = {(int)QueuedMessageStatus.Sent} AND m."DeliveryAttempts" > 0 AND m."DeliveryVerdict" IS NULL)))
                      OR EXISTS (SELECT FROM "TranscriptEntries" q WHERE q."AgentSessionId" = h.sid AND q."Kind" = @call
                         AND q."ToolName" IN (@question, 'AskUserQuestion')
                         AND NOT EXISTS (SELECT FROM "TranscriptEntries" e WHERE e."AgentSessionId" = h.sid AND e."Sequence" > q."Sequence"
                            AND (e."Kind" IN (@turn, @restart) OR (e."Kind" = @result AND e."ToolUseId" = q."ToolUseId"))))
                      THEN 'pending_input'
                    WHEN s."CapacityWaitId" IS NOT NULL
                      OR EXISTS (SELECT FROM "RemoteControlModalEpisodes" e WHERE e."SessionId" = h.sid AND e."ResolvedAt" IS NULL)
                      OR EXISTS (SELECT FROM "SessionRuntimeActions" a WHERE a."AgentSessionId" = h.sid)
                      OR EXISTS (SELECT FROM "ApiErrorRecoveries" a WHERE a."AgentSessionId" = h.sid AND a."ResolvedAt" IS NULL)
                      OR EXISTS (SELECT FROM "CheckCompactionRecoveries" c WHERE c."State" = ANY(@unresolved)
                          AND (c."PhysicalAgentId" = h.worker OR c."SessionId" = h.sid OR c."ResumeSessionId" = h.sid OR c."OwningCheckTaskId" = h.id))
                      OR EXISTS (SELECT FROM "CapacityRecoveryWaits" c WHERE (c."AgentId" = h.worker OR c."SessionId" = h.sid OR c."TaskId" = h.id)
                          AND c."State" NOT IN ({(int)CapacityRecoveryWaitState.Progressed}, {(int)CapacityRecoveryWaitState.Canceled}, {(int)CapacityRecoveryWaitState.Superseded}))
                      THEN 'recovery'
                    END) AS reason
                FROM history h LEFT JOIN "AgentSessions" s ON s."Id" = h.sid
            ), assessed AS (
                SELECT w.id, w.name, w.version, w.marked,
                    coalesce(w.reason, CASE
                        WHEN NOT coalesce(bool_or(c.owner = w.id AND c.sid = w.pointer), false) THEN 'task_missing'
                        ELSE min(c.reason) END) AS hold
                FROM workers w LEFT JOIN checks c ON w.id = c.worker
                GROUP BY w.id, w.name, w.version, w.marked, w.reason, w.pointer
            ), decisions AS MATERIALIZED (
                SELECT *, coalesce(hold, CASE WHEN marked IS NULL THEN 'mark'
                          WHEN marked <= @due THEN 'archive' ELSE 'review' END) AS decision
                FROM assessed
            )
            """;

        // Lock only rows with a change due. A concurrent restore/start invalidates the snapshot version.
        sql += execute ? """
            , batch AS (
                SELECT a."Id", d.decision FROM "Agents" a JOIN decisions d ON d.id = a."Id" AND d.version = a.xmin::text
                WHERE d.decision IN ('mark', 'archive') OR (d.hold IS NOT NULL AND d.marked IS NOT NULL)
                ORDER BY a."Id" LIMIT @batch FOR UPDATE OF a SKIP LOCKED
            ), changed AS (
                UPDATE "Agents" a
                SET "WorkerArchiveMarkedAt" = CASE b.decision WHEN 'mark' THEN @now WHEN 'archive' THEN a."WorkerArchiveMarkedAt" END,
                    "WorkerArchivedAt" = CASE WHEN b.decision = 'archive' THEN @now END
                FROM batch b WHERE a."Id" = b."Id" RETURNING a."Id"
            )
            """ : """, changed AS (SELECT NULL::uuid AS "Id" WHERE false)""";
        sql += """
             SELECT d.id AS "Id", d.name AS "Name", d.decision AS "Decision", d.marked AS "MarkedAt",
                    c."Id" IS NOT NULL AS "Changed"
             FROM decisions d LEFT JOIN changed c ON d.id = c."Id" ORDER BY d.id
             """;
        return db.Database.SqlQueryRaw<WorkerArchiveRow>(sql,
            new NpgsqlParameter("now", now), new NpgsqlParameter("cutoff", now.AddDays(-60)),
            new NpgsqlParameter("due", now.AddDays(-7)), new NpgsqlParameter("batch", batchSize),
            new NpgsqlParameter("unresolved", CheckCompactionRecoveryStates.Unresolved.Select(x => (int)x).ToArray()),
            new NpgsqlParameter("call", TranscriptKinds.ToolCall), new NpgsqlParameter("result", TranscriptKinds.ToolResult),
            new NpgsqlParameter("turn", TranscriptKinds.TurnEnd), new NpgsqlParameter("restart", TranscriptKinds.SessionRestartBoundary),
            new NpgsqlParameter("question", GrokQuestionTool.AskUserQuestionName)).ToListAsync(ct);
    }
}
