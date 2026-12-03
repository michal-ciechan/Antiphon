using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IStageOutcomeStore
{
    Task<IReadOnlyList<StageOutcome>> ListAsync(DateTime? since, DateTime? until,
        OrchestrationStage? stage, Guid? cardId, bool activeOnly, CancellationToken ct);
    Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct);
    Task ReloadTaskAsync(AgentTask task, CancellationToken ct);
    Task<AgentTask?> ReadTaskAsync(Guid id, CancellationToken ct);
    Task<StageOutcome?> FindPredecessorAsync(Guid taskId, OrchestrationStage stage, CancellationToken ct);
    Task<StageOutcome?> FindMergeFindingAsync(Guid parentId, CancellationToken ct);
    void AddFinding(StageOutcome outcome, AgentTaskEvent audit);
}
