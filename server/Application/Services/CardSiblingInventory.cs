using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Bounded discovery; pending requests are queried independently of the sampled rows. CARD-1729 Phase 9: the reads go
/// through the caller's <see cref="ICardSiblingInventoryStore"/>, each still inside the inspection's budget.
/// </summary>
public sealed class CardSiblingInventory(ICardSiblingInventoryStore store)
{
    public sealed record Pending(AgentTask Task, AgentTaskLandRequest Request, string? OriginalSourceSha);
    public sealed record Snapshot(
        IReadOnlyList<AgentTask> Rows, IReadOnlyList<Pending> PendingLands,
        IReadOnlySet<Guid> Landed, IReadOnlyDictionary<Guid, AgentTaskLandRequest> Requests,
        bool Overflow, bool PendingOverflow,
        IReadOnlyDictionary<Guid, AgentTaskSyncDebt> SyncDebts);

    public async Task<Snapshot> ReadAsync(AgentTask task, bool warningsOnly,
        WorktreeBaseInspection inspection, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var take = inspection.MaxInventoryRows + 1;
        var pending = await inspection.ReadAsync(token => store.ListPendingAsync(task.Id, task.CardId, warningsOnly,
            take, token));
        var operations = pending.Select(p => p.Request.LandingOperationId).OfType<Guid>().ToArray();
        var originals = await inspection.ReadAsync(token => store.MapOriginalSourceShasAsync(operations, token));
        var rows = await inspection.ReadAsync(token => store.ListSiblingsAsync(task.Id, task.CardId, warningsOnly,
            take, token));
        var ids = rows.Select(t => t.Id).ToArray();
        var requestIds = rows.Select(t => t.CurrentLandRequestId).OfType<Guid>().ToArray();
        var requests = await inspection.ReadAsync(token => store.MapRequestsAsync(requestIds, token));
        var landed = await inspection.ReadAsync(token => store.ListLandedAsync(ids, token));
        var debts = warningsOnly ? new Dictionary<Guid, AgentTaskSyncDebt>()
            : await UnpaidSyncDebtsAsync(rows.Concat(pending.Select(p => p.Task)).ToArray(), inspection);
        return new Snapshot(rows, pending.Select(p => new Pending(p.Task, p.Request,
                p.Request.LandingOperationId is Guid id ? originals.GetValueOrDefault(id) : null)).ToArray(),
            landed.ToHashSet(), requests, rows.Count > inspection.MaxInventoryRows,
            pending.Count > inspection.MaxInventoryRows, debts);
    }

    /// <summary>
    /// CARD-1480 D-3/D-5: one bounded read of the unpaid settlement syncs owed to these rows' local
    /// branches. Ready is paid; a prior attempt's debt belongs to an earlier settlement.
    /// </summary>
    private async Task<Dictionary<Guid, AgentTaskSyncDebt>> UnpaidSyncDebtsAsync(
        IReadOnlyList<AgentTask> tasks, WorktreeBaseInspection inspection)
    {
        var byId = tasks.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());
        if (byId.Count == 0) return new();
        var ids = byId.Keys.ToArray();
        var debts = await inspection.ReadAsync(token => store.ListUnpaidSyncDebtsAsync(ids, token));
        return debts.Where(d => byId[d.TaskId] is var t && d.Attempt == t.Attempt
                && d.FullRef == "refs/heads/" + t.WorktreeBranch && GitObjectId.IsFull(d.SourceSha))
            .GroupBy(d => d.TaskId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(d => d.CreatedAt).First());
    }
}
