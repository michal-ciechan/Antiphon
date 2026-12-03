using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IReviewEvidenceRecoveryStore
{
    Task<AgentTask?> FindTaskAsync(Guid? taskId, CancellationToken ct);
    Task<AgentTask> GetTaskAsync(Guid taskId, CancellationToken ct);
    Task<StageOutcome?> FindOutcomeAsync(Guid outcomeId, CancellationToken ct);
    Task<List<StageOutcome>> FindSuccessorsAsync(Guid outcomeId, CancellationToken ct);
    Task<StageOutcome?> FindActiveReviewOutcomeAsync(Guid? taskId, CancellationToken ct);
    Task<bool> HasSuccessorAsync(Guid outcomeId, CancellationToken ct);
    Task<List<AgentTaskEvent>> FindCompletionEventsAsync(Guid taskId, DateTime? completedAt, CancellationToken ct);
    Task<List<AgentTaskLandNotification>> FindCompletionSnapshotsAsync(Guid taskId, CancellationToken ct);
    void AddOutcome(StageOutcome outcome);
    void AddAudit(AgentTaskEvent audit);
}
