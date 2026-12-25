using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CostTrackingStore(AppDbContext db) : ICostTrackingStore
{
    public void AddEntry(CostLedgerEntry entry) => db.CostLedgerEntries.Add(entry);

    public Task<CostSummaryDto> GetWorkflowSummaryAsync(Guid workflowId, CancellationToken ct)
    {
        var query = db.CostLedgerEntries.Where(e => e.WorkflowId == workflowId);
        return BuildSummaryAsync(query, ct);
    }

    public Task<CostSummaryDto> GetStageSummaryAsync(Guid stageId, CancellationToken ct)
    {
        var query = db.CostLedgerEntries.Where(e => e.StageId == stageId);
        return BuildSummaryAsync(query, ct);
    }

    public async Task<List<CostLedgerEntryDto>> QueryAsync(Guid? workflowId, Guid? stageId, DateTime? from, DateTime? to,
        int skip, int take, CancellationToken ct)
    {
        var query = db.CostLedgerEntries.AsQueryable();

        if (workflowId.HasValue)
            query = query.Where(e => e.WorkflowId == workflowId.Value);

        if (stageId.HasValue)
            query = query.Where(e => e.StageId == stageId.Value);

        if (from.HasValue)
            query = query.Where(e => e.CreatedAt >= from.Value);

        if (to.HasValue)
            query = query.Where(e => e.CreatedAt <= to.Value);

        return await query
            .OrderByDescending(e => e.CreatedAt)
            .Skip(skip)
            .Take(take)
            .Select(e => new CostLedgerEntryDto(
                e.Id,
                e.WorkflowId,
                e.StageId,
                e.StageExecutionId,
                e.ModelName,
                e.TokensIn,
                e.TokensOut,
                e.CostUsd,
                e.DurationMs,
                e.CreatedAt
            ))
            .ToListAsync(ct);
    }

    private static async Task<CostSummaryDto> BuildSummaryAsync(IQueryable<CostLedgerEntry> query, CancellationToken ct)
    {
        var totalCost = await query.SumAsync(e => e.CostUsd, ct);
        var totalTokensIn = await query.SumAsync(e => e.TokensIn, ct);
        var totalTokensOut = await query.SumAsync(e => e.TokensOut, ct);
        var totalCalls = await query.CountAsync(ct);

        var byModel = await query
            .GroupBy(e => e.ModelName)
            .Select(g => new CostByModelDto(
                g.Key,
                g.Sum(e => e.CostUsd),
                g.Sum(e => e.TokensIn),
                g.Sum(e => e.TokensOut),
                g.Count()
            ))
            .ToListAsync(ct);

        return new CostSummaryDto(totalCost, totalTokensIn, totalTokensOut, totalCalls, 0, byModel);
    }
}
