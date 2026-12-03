using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Recovers accepted publication debt, including while new parking is disabled. Claims and
/// results commit separately from Git. This service cannot settle, approve, release or launch.
/// </summary>
public sealed class BlockedTaskSyncRecoveryService(IBlockedTaskSyncRecoveryStore store,
    IUnitOfWork unitOfWork, IRowLocks rowLocks, RemoteWorkspaceService workspace,
    TaskParkPublicationService publication, IEventBus events, TimeProvider clock,
    ILogger<BlockedTaskSyncRecoveryService> logger)
{
    internal Func<string, CancellationToken, Task>? BoundaryAsync { get; set; }

    public async Task<int> SweepAsync(CancellationToken ct)
    {
        if (unitOfWork.InTransaction || System.Transactions.Transaction.Current is not null
            || store.HasPendingChanges) return 0;
        var now = clock.GetUtcNow().UtcDateTime;
        var ids = await store.ListDueIdsAsync(now, ct);
        var attempted = 0;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var claim = await ClaimAsync(id, now, ct);
                if (claim is null) continue;
                attempted++;
                if (BoundaryAsync is not null) await BoundaryAsync("claimed", ct);
                var result = await workspace.SyncParkedAsync(claim.Task, claim.Park, ct);
                if (BoundaryAsync is not null) await BoundaryAsync("synced", ct);
                if (!await SaveAsync(claim, result, ct)) continue;
                if (BoundaryAsync is not null) await BoundaryAsync("saved", ct);
                // Missed invalidation is recoverable from the persisted projection on fresh GET.
                await events.PublishToGroupAsync("dashboard", "AgentTaskChanged",
                    new { taskId = claim.Task.Id, rootId = claim.Task.RootTaskId }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The claim already paced this item. Never let a poison row starve its neighbor,
                // or persist Git stderr/endpoint text in an actionable reason code.
                logger.LogWarning("Park sync {ParkId} remains pending ({Type})", id, ex.GetType().Name);
            }
        }
        return attempted;
    }

    private async Task<Claim?> ClaimAsync(Guid id, DateTime due, CancellationToken ct)
    {
        var snapshot = await store.FindParkAsync(id, ct);
        if (snapshot is null) return null;
        await using var tx = await unitOfWork.BeginAsync(ct, joinExisting: false);
        await rowLocks.LockAsync<AgentTask>(snapshot.TaskId, ct);
        var park = await store.ReadParkAsync(id, ct);
        if (park.SyncState != AgentTaskParkSyncState.Pending || park.SyncNextAttemptAt is null
            || park.SyncNextAttemptAt > due) return null;
        var task = await store.FindTaskAsync(park.TaskId, ct);
        // Reuse the stored, digest-bound proof. This is a DB-only check: a released runner
        // need not still be online for its desktop debt to recover.
        var read = await publication.ReadEvidenceOrRefusalAsync(id, ct);
        var proof = read.Evidence;
        if (task is null || proof is null || proof.SourceSha != park.SyncSourceSha)
        {
            var refusal = task is null ? read.Refusal ?? "park_task_missing"
                : proof is null ? read.Refusal ?? "park_sync_episode_changed"
                : "park_sync_source_changed";
            // park_other_writer and park_commit_recovery clear. Held is only a permanent refusal.
            if (refusal is "park_other_writer" or "park_commit_recovery")
            {
                var paced = park.SyncAttempts + 1;
                var pacedChanged = await store.PaceAsync(id, park.Revision, paced, NextDue(due, paced), refusal, due, ct);
                if (pacedChanged != 1) return null;
                await tx.CommitAsync(ct);
                return null;
            }
            var held = await store.HoldAsync(id, park.Revision, refusal, due, ct);
            if (held != 1) return null;
            await tx.CommitAsync(ct);
            return null;
        }
        var attempts = park.SyncAttempts + 1;
        var next = NextDue(due, attempts);
        var changed = await store.ClaimAsync(id, park.Revision, attempts, next, due, ct);
        if (changed != 1) return null;
        await tx.CommitAsync(ct);
        park.Revision++; park.SyncAttempts = attempts; park.SyncNextAttemptAt = next;
        return new(task, park);
    }

    private async Task<bool> SaveAsync(Claim claim, RemoteSettlementSyncResult result, CancellationToken ct)
    {
        await using var tx = await unitOfWork.BeginAsync(ct, joinExisting: false);
        await rowLocks.LockAsync<AgentTask>(claim.Task.Id, ct);
        var task = await store.FindTaskAsync(claim.Task.Id, ct);
        if (task is null || task.Status != AgentTaskStatus.Blocked || task.Attempt != claim.Task.Attempt
            || task.ConcurrencyToken != claim.Task.ConcurrencyToken
            || task.ProgressBaselineJson != claim.Task.ProgressBaselineJson
            || await publication.ReadEvidenceAsync(claim.Park.Id, ct) is null) return false;
        var ready = result.Confirmed && result.DesktopAfterSha == claim.Park.SyncSourceSha
            && result.RemoteSha == claim.Park.SyncSourceSha && result.FullRef == claim.Park.FullRef;
        var held = result.State is RemoteSettlementSyncState.Refused or RemoteSettlementSyncState.NotApplicable
            || result.Reason == RemoteSettlementSyncReasons.BaselineUnavailable
            || result.Reason == RemoteSettlementSyncReasons.BranchNotPushed;
        var state = ready ? AgentTaskParkSyncState.Ready : held ? AgentTaskParkSyncState.Held : AgentTaskParkSyncState.Pending;
        var reason = ready ? "park_source_ready" : result.Reason ?? "park_sync_unavailable";
        var now = clock.GetUtcNow().UtcDateTime;
        var changed = await store.RecordResultAsync(claim.Park, state, reason, ready, now, ct);
        await tx.CommitAsync(ct);
        return changed == 1;
    }

    private static DateTime NextDue(DateTime due, int attempts) =>
        due.AddMinutes(attempts switch { 1 => 1, 2 => 2, 3 => 4, _ => 5 });

    private sealed record Claim(AgentTask Task, AgentTaskPark Park);
}
