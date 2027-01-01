using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class WorkspaceSlotReleaseStore(AppDbContext db) : IWorkspaceSlotReleaseStore
{
    // A preparation can be retried long after a replacement store's preparation was created.
    // Read only committed lease successes. For pre-upgrade leases, keep both historical warning
    // formats when the runner has at most one candidate. Never pick a store by preparation age.
    // CARD-2140 S3a: a direct slot (null runner) is keyed as runner "desktop", as its lease and binding were.
    private IQueryable<Release> Owed =>
        from t in db.AgentTasks
        where t.RemoteWorkspaceSlotId != null && t.RemoteWorkspaceSlotReleasedAt == null
        let runnerId = t.RunnerId ?? RunnerPlatformWire.DesktopId
        // SelectMany with Take(1) ranks every task's leases. Look up the latest lease
        // id for this candidate via (AgentTaskId, At), keeping tasks without a lease.
        let leaseId = t.Events
            .Where(e => e.Type == AgentTaskEventType.WorkspaceSlotLeased)
            .OrderByDescending(e => e.At).Select(e => (Guid?)e.Id).FirstOrDefault()
        // Keep the primary-key lookup lateral even when the planner overestimates the
        // number of unreleased tasks and would otherwise hash the entire event table.
        from lease in db.AgentTaskEvents.Where(e => e.Id == leaseId).Take(1).DefaultIfEmpty()
        let attempt = "slot " + t.RemoteWorkspaceSlotId + " generation " + (t.RemoteWorkspaceSlotGeneration ?? 0).ToString()
            + " task attempt " + t.Attempt.ToString()
        let runner = "runner '" + runnerId + "' "
        let prefix = attempt + " on " + runner + "preparation "
        from binding in db.TaskWorktreeMirrorBindings
            .Where(b => b.TaskId == t.Id && b.RunnerId == runnerId
                && (b.Attempt == t.Attempt && (lease == null || lease.Detail == prefix + b.PreparationId.ToString())
                    // CARD-2140 S3a D-1: a requeued direct slot keeps the attempt that leased it. The dispatcher never
                    // launches the new attempt there, so the lease still names the binding to release.
                    || t.RunnerId == null && lease != null && lease.Detail == "slot " + t.RemoteWorkspaceSlotId + " generation "
                        + (t.RemoteWorkspaceSlotGeneration ?? 0).ToString() + " task attempt " + b.Attempt.ToString() + " on "
                        + runner + "preparation " + b.PreparationId.ToString()))
            .DefaultIfEmpty()
        let ambiguous = lease != null ? binding == null :
            db.TaskWorktreeMirrorBindings.Any(b => b.TaskId == t.Id && b.Attempt == t.Attempt
                && b.RunnerId == runnerId && b.Id != binding.Id)
            || t.Events.Any(e => e.Type == AgentTaskEventType.Warning
                && e.Detail.StartsWith(WorkspaceSlotCodes.ReleaseRecorded + ": " + attempt + " on " + runner))
        let key = lease == null ? prefix + (binding == null ? "legacy" : binding.PreparationId.ToString()) + " "
            : lease.Detail + " lease " + lease.Id.ToString() + " "
        select new Release
        {
            Task = t,
            Key = key,
            StoreId = binding == null ? null : binding.RunnerStoreId,
            PreparationId = binding == null ? null : binding.PreparationId,
            HasLeaseEvent = lease != null,
            Ambiguous = ambiguous,
            Stuck = t.Events.Any(e => e.Type == AgentTaskEventType.Warning
                && (e.Detail.StartsWith(WorkspaceSlotCodes.ReleaseStuck + ": " + key + "was refused after ")
                    || lease == null && (e.Detail.StartsWith(WorkspaceSlotCodes.ReleaseStuck + ": " + attempt + " is unknown to " + runner)
                        || e.Detail.StartsWith(WorkspaceSlotCodes.ReleaseStuck + ": " + attempt + " was refused by " + runner)))),
            Refusals = t.Events.Count(e => e.Type == AgentTaskEventType.Warning
                && (e.Detail.StartsWith(WorkspaceSlotCodes.ReleaseUnknown + ": " + key + "was refused as ")
                    || lease == null && (e.Detail.StartsWith(WorkspaceSlotCodes.ReleaseUnknown + ": " + attempt
                            + " was refused as " + WorkspaceSlotCodes.UnknownSlot + " by " + runner)
                        || e.Detail.StartsWith(WorkspaceSlotCodes.ReleaseUnknown + ": " + attempt
                            + " was refused as " + WorkspaceSlotCodes.GenerationMismatch + " by " + runner)))),
        };

    private sealed class Release
    {
        public required AgentTask Task { get; init; }
        public required string Key { get; init; }
        public string? StoreId { get; init; }
        public Guid? PreparationId { get; init; }
        public bool HasLeaseEvent { get; init; }
        public bool Ambiguous { get; init; }
        public bool Stuck { get; init; }
        public int Refusals { get; init; }
    }

    public async Task<List<AgentTask>> ListOwedAsync(CancellationToken ct)
    {
        // Ids first. The full row, including Goal, is loaded only for the owed hits.
        var ids = await Owed.Where(r => !r.Ambiguous && !r.Stuck && r.Refusals < SlotReleaseHistory.RefusalLimit)
            .OrderBy(r => r.Task.CompletedAt)
            .Take(50)
            .Select(r => r.Task.Id)
            .ToListAsync(ct);
        if (ids.Count == 0)
            return [];
        var rows = await db.AgentTasks.Where(t => ids.Contains(t.Id)).ToListAsync(ct);
        var byId = rows.ToDictionary(t => t.Id);
        var ordered = new List<AgentTask>(ids.Count);
        foreach (var id in ids)
            if (byId.TryGetValue(id, out var task))
                ordered.Add(task);
        return ordered;
    }

    internal Task<List<AmbiguousSlotRelease>> ListAmbiguousAsync(CancellationToken ct) =>
        Owed.Where(r => r.Ambiguous)
            .Select(r => new AmbiguousSlotRelease(r.Task.Id, r.Task.RunnerId ?? RunnerPlatformWire.DesktopId, r.Task.RemoteWorkspaceSlotId!,
                r.Task.RemoteWorkspaceSlotGeneration, r.Task.Attempt)).Distinct().ToListAsync(ct);

    public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.SingleOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<AgentTaskStatus?> ReadStatusAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id == taskId)
            .Select(t => (AgentTaskStatus?)t.Status).SingleOrDefaultAsync(ct);

    public Task<SlotReleaseHistory?> ReadHistoryAsync(AgentTask task, CancellationToken ct) =>
        Owed.Where(r => !r.Ambiguous && r.Task.Id == task.Id && r.Task.ConcurrencyToken == task.ConcurrencyToken
                && r.Task.Attempt == task.Attempt && r.Task.RunnerId == task.RunnerId
                && r.Task.RemoteWorkspaceSlotId == task.RemoteWorkspaceSlotId
                && r.Task.RemoteWorkspaceSlotGeneration == task.RemoteWorkspaceSlotGeneration)
            .Select(r => new SlotReleaseHistory(r.Key, r.Refusals, r.Stuck, r.StoreId, r.PreparationId, r.HasLeaseEvent))
            .SingleOrDefaultAsync(ct);

    public Task<int> CountWarningsAsync(Guid taskId, string prefix, CancellationToken ct) =>
        Warnings(taskId, prefix).CountAsync(ct);

    public Task<bool> HasWarningAsync(Guid taskId, string prefix, CancellationToken ct) =>
        Warnings(taskId, prefix).AnyAsync(ct);

    private IQueryable<AgentTaskEvent> Warnings(Guid taskId, string prefix) =>
        db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == taskId
            && e.Type == AgentTaskEventType.Warning && e.Detail != null && e.Detail.StartsWith(prefix));

    // A failed launch may still own the working directory until its deferred generation kill settles.
    public Task<bool> SessionHoldsSeatAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId
                && s.Status != SessionStatus.Stopped && s.Status != SessionStatus.Failed)
            .Select(s => s.Id)
            .Concat(RunnerSlotStore.PendingIntents(db)
                .Where(i => i.SessionId == sessionId && i.FailureReason!.StartsWith(RunnerSlotIntentMarkers.KillGeneration))
                .Select(i => i.Id))
            .AnyAsync(ct);

    public Task<List<AgentTaskSyncDebt>> ListOpenDebtsAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskSyncDebts.AsNoTracking().Where(d => d.TaskId == taskId
                && (d.State == AgentTaskSyncDebtState.Pending || d.State == AgentTaskSyncDebtState.Held))
            .ToListAsync(ct);

    public Task<bool> HasFollowUpAsync(Guid taskId, AgentTaskStatus[] statuses, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().AnyAsync(t => t.FollowUpOfTaskId == taskId && statuses.Contains(t.Status), ct);

    public void AddEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);

    public async Task<bool> StampReleasedAsync(AgentTask task, DateTime at, string? retiredPath, CancellationToken ct)
    {
        var rows = db.AgentTasks.Where(t => t.Id == task.Id && t.Attempt == task.Attempt && t.RunnerId == task.RunnerId
            && t.RemoteWorkspaceSlotId == task.RemoteWorkspaceSlotId && t.RemoteWorkspaceSlotGeneration == task.RemoteWorkspaceSlotGeneration
            && t.RemoteWorkspaceSlotReleasedAt == null
            && (t.Status == AgentTaskStatus.Succeeded || t.Status == AgentTaskStatus.Failed || t.Status == AgentTaskStatus.Canceled));
        var stamped = retiredPath is null
            ? await rows.ExecuteUpdateAsync(set => set.SetProperty(t => t.RemoteWorkspaceSlotReleasedAt, at)
                .SetProperty(t => t.RemoteWorktreePath, (string?)null), ct)
            : await rows.ExecuteUpdateAsync(set => set.SetProperty(t => t.RemoteWorkspaceSlotReleasedAt, at)
                .SetProperty(t => t.RemoteWorktreePath, (string?)null).SetProperty(t => t.WorktreePath, retiredPath), ct);
        return stamped == 1;
    }

    public async Task<bool> ClaimDirectReleaseAsync(AgentTask task, CancellationToken ct) =>
        await db.AgentTasks.Where(t => t.Id == task.Id && t.Attempt == task.Attempt && t.RunnerId == null
                && t.RemoteWorkspaceSlotId == task.RemoteWorkspaceSlotId && t.RemoteWorkspaceSlotGeneration == task.RemoteWorkspaceSlotGeneration
                && t.RemoteWorkspaceSlotReleasedAt == null && t.RemoteWorktreePath == task.RemoteWorktreePath
                && (t.Status == AgentTaskStatus.Succeeded || t.Status == AgentTaskStatus.Failed || t.Status == AgentTaskStatus.Canceled))
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.RemoteWorktreePath, (string?)null), ct) == 1;

    public async Task<bool> RearmReleasedAsync(AgentTask task, string pendingPath, CancellationToken ct) =>
        await db.AgentTasks.Where(t => t.Id == task.Id && t.RunnerId == null && t.Status == AgentTaskStatus.Queued
                && t.RemoteWorkspaceSlotId == task.RemoteWorkspaceSlotId && t.RemoteWorkspaceSlotGeneration == task.RemoteWorkspaceSlotGeneration
                && t.RemoteWorkspaceSlotReleasedAt == null && t.RemoteWorktreePath == null)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.WorktreePath, pendingPath)
                .SetProperty(t => t.RemoteWorkspaceSlotId, (string?)null)
                .SetProperty(t => t.RemoteWorkspaceSlotGeneration, (int?)null), ct) == 1;

    public async Task<bool> RearmStampedAsync(AgentTask task, string pendingPath, CancellationToken ct) =>
        await db.AgentTasks.Where(t => t.Id == task.Id && t.RunnerId == null && t.Status == AgentTaskStatus.Queued
                && t.RemoteWorkspaceSlotId == task.RemoteWorkspaceSlotId && t.RemoteWorkspaceSlotGeneration == task.RemoteWorkspaceSlotGeneration
                && t.RemoteWorkspaceSlotReleasedAt != null)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.WorktreePath, pendingPath)
                .SetProperty(t => t.RemoteWorktreePath, (string?)null)
                .SetProperty(t => t.RemoteWorkspaceSlotId, (string?)null)
                .SetProperty(t => t.RemoteWorkspaceSlotGeneration, (int?)null)
                .SetProperty(t => t.RemoteWorkspaceSlotReleasedAt, (DateTime?)null), ct) == 1;
}
