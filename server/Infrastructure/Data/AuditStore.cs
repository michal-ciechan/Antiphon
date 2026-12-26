using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AuditStore(AppDbContext db) : IAuditStore
{
    public void Add(AuditRecord record) => db.AuditRecords.Add(record);

    public Task<List<AuditRecord>> ReadConversationAsync(Guid workflowId, CancellationToken cancellationToken) =>
        db.AuditRecords
            .Where(r => r.WorkflowId == workflowId &&
                        (r.EventType == AuditEventType.LlmCall ||
                         r.EventType == AuditEventType.ToolInvocation))
            .Include(r => r.Stage)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(cancellationToken);

    public async Task<AuditQueryResult> QueryAsync(
        Guid? workflowId,
        Guid? stageId,
        DateTime? from,
        DateTime? to,
        decimal? minCost,
        decimal? maxCost,
        int skip,
        int take,
        CancellationToken cancellationToken)
    {
        var query = db.AuditRecords.AsQueryable();

        if (workflowId.HasValue)
            query = query.Where(r => r.WorkflowId == workflowId.Value);

        if (stageId.HasValue)
            query = query.Where(r => r.StageId == stageId.Value);

        if (from.HasValue)
            query = query.Where(r => r.CreatedAt >= from.Value);

        if (to.HasValue)
            query = query.Where(r => r.CreatedAt <= to.Value);

        if (minCost.HasValue)
            query = query.Where(r => r.CostUsd >= minCost.Value);

        if (maxCost.HasValue)
            query = query.Where(r => r.CostUsd <= maxCost.Value);

        var totalCount = await query.CountAsync(cancellationToken);

        var records = await query
            .OrderByDescending(r => r.CreatedAt)
            .Skip(skip)
            .Take(take)
            .Select(r => new AuditRecordDto(
                r.Id,
                r.WorkflowId,
                r.StageId,
                r.StageExecutionId,
                r.EventType.ToString(),
                r.ModelName,
                r.TokensIn,
                r.TokensOut,
                r.CostUsd,
                r.DurationMs,
                r.ClientIp,
                r.GitTagName,
                r.UserId,
                r.Summary,
                r.FullContent,
                r.CreatedAt
            ))
            .ToListAsync(cancellationToken);

        // Build cost summary from the filtered set (without pagination)
        var costSummary = await BuildCostSummaryAsync(query, cancellationToken);

        return new AuditQueryResult(records, totalCount, costSummary);
    }

    public Task<int> ArchiveFullContentBatchAsync(DateTime cutoff, int batchSize, CancellationToken cancellationToken) =>
        db.AuditRecords
            .Where(r => r.CreatedAt < cutoff && r.FullContent != null
                && r.EventType != AuditEventType.QueueDeliveryPendingReport)
            .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).Take(batchSize)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.FullContent, (string?)null), cancellationToken);

    private static async Task<CostSummaryDto> BuildCostSummaryAsync(
        IQueryable<AuditRecord> query,
        CancellationToken cancellationToken)
    {
        var totalCost = await query.SumAsync(r => r.CostUsd, cancellationToken);
        var totalTokensIn = await query.SumAsync(r => r.TokensIn, cancellationToken);
        var totalTokensOut = await query.SumAsync(r => r.TokensOut, cancellationToken);
        var totalLlmCalls = await query.CountAsync(r => r.EventType == AuditEventType.LlmCall, cancellationToken);
        var totalToolCalls = await query.CountAsync(r => r.EventType == AuditEventType.ToolInvocation, cancellationToken);

        var byModel = await query
            .Where(r => r.ModelName != null)
            .GroupBy(r => r.ModelName!)
            .Select(g => new CostByModelDto(
                g.Key,
                g.Sum(r => r.CostUsd),
                g.Sum(r => r.TokensIn),
                g.Sum(r => r.TokensOut),
                g.Count()
            ))
            .ToListAsync(cancellationToken);

        return new CostSummaryDto(totalCost, totalTokensIn, totalTokensOut, totalLlmCalls, totalToolCalls, byModel);
    }
}
