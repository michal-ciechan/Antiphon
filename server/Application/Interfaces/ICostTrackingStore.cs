using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the cost ledger reads and adds behind <c>CostTrackingService</c>, on the scope's
/// context. An added entry is saved through the scope's <see cref="IUnitOfWork"/>.
/// </summary>
public interface ICostTrackingStore
{
    void AddEntry(CostLedgerEntry entry);

    /// <summary>The workflow's totals (cost, tokens in, tokens out, calls) and per-model rows, as five queries.</summary>
    Task<CostSummaryDto> GetWorkflowSummaryAsync(Guid workflowId, CancellationToken ct);

    /// <summary>The stage's totals and per-model rows, as five queries.</summary>
    Task<CostSummaryDto> GetStageSummaryAsync(Guid stageId, CancellationToken ct);

    /// <summary>
    /// The entries matching each given filter (inclusive bounds), newest first, after <paramref name="skip"/>, at most
    /// <paramref name="take"/>, projected to the DTO.
    /// </summary>
    Task<List<CostLedgerEntryDto>> QueryAsync(Guid? workflowId, Guid? stageId, DateTime? from, DateTime? to, int skip,
        int take, CancellationToken ct);
}
