using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Durable episode storage, dormant until the publication/release integrations are commissioned.
/// No Git, runner, queue, settlement or card mutation is performed here. State persistence does
/// not authorize any external operation; callers must obtain its separately bound evidence.
/// </summary>
public sealed class BlockedTaskParkingService(
    IBlockedTaskParkingStore store, IUnitOfWork unitOfWork, IRowLocks rowLocks,
    ICurrentTaskWorkspaceReader workspaceContexts, TimeProvider clock, IOptions<BlockedTaskParkingOptions> options)
{
    public async Task<Guid?> RegisterAsync(Guid taskId, int attempt, Guid blockEventId,
        Guid taskConcurrencyToken, CancellationToken ct, bool legacy = false)
    {
        if (!options.Value.Enabled || !CanOwnTransaction()) return null;
        await using var tx = await unitOfWork.BeginAsync(ct, joinExisting: false);
        await rowLocks.LockAsync<AgentTask>(taskId, ct);
        var task = await store.ReadTaskAsync(taskId, ct);
        if (task is null || task.Status != AgentTaskStatus.Blocked || task.Attempt != attempt
            || task.ConcurrencyToken != taskConcurrencyToken) return null;
        var block = await store.ReadLatestBlockAsync(taskId, ct);
        if (block?.Id != blockEventId) return null;

        // The task row lock serializes cooperating writers across scopes/processes. The unique
        // index independently protects the identity from noncooperating/direct writers.
        var existing = await store.ReadEpisodeAsync(taskId, attempt, blockEventId, ct);
        if (existing is not null) return existing.Id;

        var session = await store.ReadSessionAsync(task.AgentSessionId, ct);
        var floor = task.AgentSessionId is Guid sessionId ? await store.ReadTranscriptFloorAsync(sessionId, ct) : null;
        var now = clock.GetUtcNow().UtcDateTime;
        var baseline = Antiphon.Server.Application.Dtos.TaskProgressJson.TryReadBaseline(task.ProgressBaselineJson)?.Primary;
        var park = new AgentTaskPark
        {
            Id = Guid.NewGuid(), TaskId = taskId, Attempt = attempt, BlockEventId = blockEventId,
            TaskConcurrencyToken = taskConcurrencyToken, AgentId = task.AgentId,
            SessionId = task.AgentSessionId, RunnerId = task.RunnerId,
            RunnerStoreId = session?.RunnerStoreId, AcceptedStartedAt = session?.StartedAt,
            Workspace = task.Workspace, WorktreeId = task.WorktreeId,
            WorktreePath = task.WorktreePath ?? task.WorkingDirectory ?? task.RepoPath,
            RemoteWorktreePath = task.RemoteWorktreePath,
            WorkspaceSnapshotJson = await SettlementSyncWorkspaceSnapshot.CaptureAsync(workspaceContexts, task, ct),
            FullRef = task.WorktreeBranch is null ? baseline?.FullRef : "refs/heads/" + task.WorktreeBranch,
            BaselineSha = task.WorktreeBaseSha ?? baseline?.LocalSha, ReportReference = task.ResultFilePath,
            ReportDigest = await store.ReadHandoffDigestAsync(task, floor, ct),
            TranscriptSequence = floor, BlockedAt = block.At, CompletedAt = task.CompletedAt,
            State = AgentTaskParkState.Requested, CreatedAt = now, UpdatedAt = now,
            LegacyDiscovery = legacy, ReasonCode = legacy ? "park_legacy" : "park_requested"
        };
        store.AddPark(park);
        await unitOfWork.SaveAsync(ct);
        await tx.CommitAsync(ct);
        return park.Id;
    }

    /// <summary>
    /// Internal storage CAS for the later evidence-owning coordinator. Deliberately not an API
    /// or a release caller. Original task, report and generation coordinates are immutable.
    /// Reconciliation may persist already accepted work while new registration is disabled.
    /// </summary>
    internal async Task<bool> PersistStateAsync(Guid parkId, long revision, AgentTaskParkState expected,
        AgentTaskParkState next, string reasonCode, CancellationToken ct, DateTime? nextAttemptAt = null)
    {
        if (!CanOwnTransaction() || !Allowed(expected, next)) return false;
        if (string.IsNullOrEmpty(reasonCode) || reasonCode.Length > 64
            || reasonCode.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')))
            throw new ArgumentException("A bounded park reason code is required.", nameof(reasonCode));
        var snapshot = await store.ReadParkAsync(parkId, ct);
        if (snapshot is null) return false;
        await using var tx = await unitOfWork.BeginAsync(ct, joinExisting: false);
        await rowLocks.LockAsync<AgentTask>(snapshot.TaskId, ct);
        var task = await store.ReadTaskAsync(snapshot.TaskId, ct);
        if (task is null || task.Status != AgentTaskStatus.Blocked || task.Attempt != snapshot.Attempt
            || task.ConcurrencyToken != snapshot.TaskConcurrencyToken || task.AgentId != snapshot.AgentId
            || task.AgentSessionId != snapshot.SessionId || task.RunnerId != snapshot.RunnerId
            || task.ResultFilePath != snapshot.ReportReference
            || await store.ReadHandoffDigestAsync(task, snapshot.TranscriptSequence, ct) != snapshot.ReportDigest
            || (await store.ReadLatestBlockAsync(task.Id, ct))?.Id != snapshot.BlockEventId) return false;
        // Same task-before-session lock order as CARD-0667. No lock spans external I/O.
        if (snapshot.SessionId is Guid sessionId)
            await rowLocks.LockAsync<AgentSession>(sessionId, ct);
        var session = await store.ReadSessionAsync(snapshot.SessionId, ct);
        if (snapshot.SessionId is not null && (session is null || session.RunnerId != snapshot.RunnerId
            || session.RunnerStoreId != snapshot.RunnerStoreId
            || session.StartedAt != snapshot.AcceptedStartedAt)) return false;
        var now = clock.GetUtcNow().UtcDateTime;
        DateTime? due = next == AgentTaskParkState.Held ? nextAttemptAt : null;
        var changed = await store.TransitionAsync(parkId, revision, expected, next, reasonCode, now, due, ct);
        await tx.CommitAsync(ct);
        return changed == 1;
    }

    /// <summary>
    /// Insert the legacy episode for one current Blocked task. An existing episode is reused
    /// unchanged, including a fast-path row that was never marked legacy.
    /// </summary>
    public async Task<Guid?> RegisterLegacyAsync(Guid taskId, CancellationToken ct)
    {
        if (!options.Value.Enabled || !options.Value.ReclaimExisting || !CanOwnTransaction()) return null;
        var task = await store.ReadTaskAsync(taskId, ct);
        if (task is null || task.Status != AgentTaskStatus.Blocked) return null;
        var block = await store.ReadLatestBlockAsync(taskId, ct);
        if (block is null) return null;
        return await RegisterAsync(taskId, task.Attempt, block.Id, task.ConcurrencyToken, ct, legacy: true);
    }

    /// <summary>One fair page after the persisted cursor, wrapping once the tail is short.</summary>
    internal Task<IReadOnlyList<Guid>> NextLegacyPageAsync(int pageSize, CancellationToken ct) =>
        store.NextLegacyPageAsync(pageSize, ct);

    internal async Task CommitLegacyCursorAsync(Guid taskId, CancellationToken ct)
    {
        unitOfWork.Discard();
        if (!CanOwnTransaction()) return;
        var now = clock.GetUtcNow().UtcDateTime;
        await using var tx = await unitOfWork.BeginAsync(ct, joinExisting: false);
        var updated = await store.UpdateCursorAsync(taskId, now, ct);
        if (updated == 0)
        {
            store.AddCursor(new BlockedTaskParkReclaimCursor
            {
                Id = 1, AfterTaskId = taskId, UpdatedAt = now
            });
            await unitOfWork.SaveAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    /// <summary>Held to Held is refused, so a due episode rewrites its next attempt and reason.</summary>
    internal async Task StampHeldAttemptAsync(Guid parkId, long revision, DateTime? nextAttemptAt, string reasonCode, CancellationToken ct)
    {
        if (!CanOwnTransaction()) return;
        if (string.IsNullOrEmpty(reasonCode) || reasonCode.Length > 64
            || reasonCode.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')))
            throw new ArgumentException("A bounded park reason code is required.", nameof(reasonCode));
        var now = clock.GetUtcNow().UtcDateTime;
        await store.StampHeldAttemptAsync(parkId, revision, nextAttemptAt, reasonCode, now, ct);
    }

    /// <summary>
    /// CARD-1143: a due Held park whose episode no longer loads records park_episode_changed
    /// with the ordinary Held backoff. Metadata only: State, Revision, HeldFromState and every
    /// evidence coordinate stay. A known future snapshot is skipped, and the database due
    /// predicate stops a repeated or concurrent stale snapshot from moving a future deadline.
    /// </summary>
    internal async Task<bool> StampUnloadedHeldAttemptAsync(Guid parkId, long revision,
        DateTime? observedNextAttemptAt, CancellationToken ct)
    {
        if (!options.Value.Enabled || !CanOwnTransaction()) return false;
        var now = clock.GetUtcNow().UtcDateTime;
        if (observedNextAttemptAt is DateTime observed && observed > now) return false;
        // One clock read: the deadline and the due cutoff share it, so a clock moved backward between
        // two overlapping callers cannot let the second move the first caller's deadline (CARD-1143 F1).
        var next = HeldBackoff(options.Value, now, IBlockedTaskParkingStore.UnloadedEpisodeReason);
        return await store.StampDueHeldAttemptAsync(parkId, revision, next, now, ct) == 1;
    }

    internal static DateTime? HeldBackoff(BlockedTaskParkingOptions options, TimeProvider clock, string reason) =>
        HeldBackoff(options, clock.GetUtcNow().UtcDateTime, reason);

    internal static DateTime? HeldBackoff(BlockedTaskParkingOptions options, DateTime now, string reason)
    {
        if (reason == "park_workspace_reserved") return null;
        var seconds = options.ReclaimHeldBackoffSeconds;
        if (seconds <= 0) return null;
        return now.AddSeconds(seconds);
    }

    private bool CanOwnTransaction() => !unitOfWork.InTransaction
        && System.Transactions.Transaction.Current is null && !store.HasPendingChanges;

    internal static string? Digest(string? value) => ParkFingerprint.Digest(value);

    private static bool Allowed(AgentTaskParkState from, AgentTaskParkState to) => (from, to) switch
    {
        (AgentTaskParkState.Requested, AgentTaskParkState.Published or AgentTaskParkState.Held) => true,
        (AgentTaskParkState.Published, AgentTaskParkState.ReleasePending or AgentTaskParkState.Held) => true,
        (AgentTaskParkState.Held, AgentTaskParkState.Requested) => true,
        (AgentTaskParkState.ReleasePending, AgentTaskParkState.Parked or AgentTaskParkState.ResumePending) => true,
        (AgentTaskParkState.Parked, AgentTaskParkState.ResumePending) => true,
        (AgentTaskParkState.ResumePending, AgentTaskParkState.Resumed) => true,
        _ => false
    };
}
