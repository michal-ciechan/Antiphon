using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IAuditStore
{
    void Add(AuditRecord record);
    Task<List<AuditRecord>> ReadConversationAsync(Guid workflowId, CancellationToken cancellationToken);
    Task<AuditQueryResult> QueryAsync(
        Guid? workflowId,
        Guid? stageId,
        DateTime? from,
        DateTime? to,
        decimal? minCost,
        decimal? maxCost,
        int skip,
        int take,
        CancellationToken cancellationToken);
    Task<int> ArchiveFullContentBatchAsync(DateTime cutoff, int batchSize, CancellationToken cancellationToken);
}
