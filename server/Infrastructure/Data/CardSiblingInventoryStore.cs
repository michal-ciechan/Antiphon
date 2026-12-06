using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CardSiblingInventoryStore(AppDbContext db) : ICardSiblingInventoryStore
{
    private IQueryable<AgentTask> Siblings(Guid taskId, Guid? cardId, bool warningsOnly)
    {
        var query = db.AgentTasks.AsNoTracking().Where(t => t.Id != taskId
            && t.CardId == cardId && t.Workspace == WorkspaceMode.Worktree
            && t.WorktreeBranch != null);
        if (warningsOnly)
            query = query.Where(t => t.Status == AgentTaskStatus.Succeeded || t.Status == AgentTaskStatus.Blocked);
        return query;
    }

    public async Task<List<CardSiblingPendingRow>> ListPendingAsync(Guid taskId, Guid? cardId, bool warningsOnly, int take,
        CancellationToken ct)
    {
        // This join deliberately does not depend on the sampled IDs or on branch deduplication.
        var pendingQuery = from t in Siblings(taskId, cardId, warningsOnly)
            join r in db.AgentTaskLandRequests.AsNoTracking() on t.CurrentLandRequestId equals (Guid?)r.Id
            where r.IsPending && (r.State == LandRequestState.Queued
                || r.State == LandRequestState.Held || r.State == LandRequestState.Running)
            orderby t.Id
            select new { Task = t, Request = r };
        var pending = await pendingQuery.Take(take).ToListAsync(ct);
        return pending.Select(p => new CardSiblingPendingRow(p.Task, p.Request)).ToList();
    }

    public Task<Dictionary<Guid, string>> MapOriginalSourceShasAsync(Guid[] operationIds, CancellationToken ct) =>
        db.AgentTaskLandings.AsNoTracking()
            .Where(o => operationIds.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.OriginalSourceSha, ct);

    public Task<List<AgentTask>> ListSiblingsAsync(Guid taskId, Guid? cardId, bool warningsOnly, int take,
        CancellationToken ct) =>
        Siblings(taskId, cardId, warningsOnly).OrderBy(t => t.Id).Take(take).ToListAsync(ct);

    public Task<Dictionary<Guid, AgentTaskLandRequest>> MapRequestsAsync(Guid[] requestIds, CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking()
            .Where(r => requestIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);

    public Task<List<Guid>> ListLandedAsync(Guid[] taskIds, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => taskIds.Contains(e.AgentTaskId)
                && (e.Type == AgentTaskEventType.Landed || e.Type == AgentTaskEventType.LandedWithResidue))
            .Select(e => e.AgentTaskId).Distinct().ToListAsync(ct);

    public Task<List<AgentTaskSyncDebt>> ListUnpaidSyncDebtsAsync(Guid[] taskIds, CancellationToken ct) =>
        db.AgentTaskSyncDebts.AsNoTracking()
            .Where(d => taskIds.Contains(d.TaskId) && d.State != AgentTaskSyncDebtState.Ready)
            .ToListAsync(ct);
}
