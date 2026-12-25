using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Manages cost ledger entries — the permanent tier of the two-tier audit storage.
/// Cost ledger entries are NEVER deleted (FR49, NFR22). CARD-1729 Phase 9: the ledger reads and adds go through
/// <see cref="ICostTrackingStore"/> and a recorded entry is saved through the scope's <see cref="IUnitOfWork"/>.
/// </summary>
public class CostTrackingService
{
    private readonly ICostTrackingStore _store;
    private readonly IUnitOfWork _work;

    public CostTrackingService(ICostTrackingStore store, IUnitOfWork work)
    {
        _store = store;
        _work = work;
    }

    /// <summary>
    /// Record a cost ledger entry for an LLM call. These entries are permanent and never deleted.
    /// </summary>
    public async Task<CostLedgerEntry> RecordCostAsync(
        Guid workflowId,
        Guid stageId,
        Guid? stageExecutionId,
        Guid? auditRecordId,
        string modelName,
        long tokensIn,
        long tokensOut,
        decimal costUsd,
        long durationMs,
        CancellationToken cancellationToken)
    {
        var entry = new CostLedgerEntry
        {
            Id = Guid.NewGuid(),
            WorkflowId = workflowId,
            StageId = stageId,
            StageExecutionId = stageExecutionId,
            AuditRecordId = auditRecordId,
            ModelName = modelName,
            TokensIn = tokensIn,
            TokensOut = tokensOut,
            CostUsd = costUsd,
            DurationMs = durationMs,
            CreatedAt = DateTime.UtcNow
        };

        _store.AddEntry(entry);
        await _work.SaveAsync(cancellationToken);
        return entry;
    }

    /// <summary>
    /// Get cost breakdown for a workflow.
    /// </summary>
    public Task<CostSummaryDto> GetWorkflowCostSummaryAsync(
        Guid workflowId,
        CancellationToken cancellationToken) =>
        _store.GetWorkflowSummaryAsync(workflowId, cancellationToken);

    /// <summary>
    /// Get cost breakdown for a stage.
    /// </summary>
    public Task<CostSummaryDto> GetStageCostSummaryAsync(
        Guid stageId,
        CancellationToken cancellationToken) =>
        _store.GetStageSummaryAsync(stageId, cancellationToken);

    /// <summary>
    /// Get cost ledger entries with optional filters. These are permanent and always available.
    /// </summary>
    public Task<List<CostLedgerEntryDto>> QueryAsync(
        Guid? workflowId,
        Guid? stageId,
        DateTime? from,
        DateTime? to,
        int skip,
        int take,
        CancellationToken cancellationToken) =>
        _store.QueryAsync(workflowId, stageId, from, to, skip, take, cancellationToken);
}
