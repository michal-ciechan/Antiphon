using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ReviewEvidenceRecoveryStore(AppDbContext db) : IReviewEvidenceRecoveryStore
{
    public Task<AgentTask?> FindTaskAsync(Guid? taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<AgentTask> GetTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct);

    public Task<StageOutcome?> FindOutcomeAsync(Guid outcomeId, CancellationToken ct) =>
        db.StageOutcomes.AsNoTracking().SingleOrDefaultAsync(o => o.Id == outcomeId, ct);

    public Task<List<StageOutcome>> FindSuccessorsAsync(Guid outcomeId, CancellationToken ct) =>
        db.StageOutcomes.AsNoTracking().Where(o => o.SupersedesId == outcomeId).ToListAsync(ct);

    public Task<StageOutcome?> FindActiveReviewOutcomeAsync(Guid? taskId, CancellationToken ct) =>
        StageOutcomeStore.ActiveQuery(db.StageOutcomes.AsNoTracking(), db)
            .Where(o => o.StageTaskId == taskId && o.Stage == OrchestrationStage.Review)
            .OrderByDescending(o => o.RecordedAt).ThenByDescending(o => o.Id).FirstOrDefaultAsync(ct);

    public Task<bool> HasSuccessorAsync(Guid outcomeId, CancellationToken ct) =>
        db.StageOutcomes.AnyAsync(o => o.SupersedesId == outcomeId, ct);

    public Task<List<AgentTaskEvent>> FindCompletionEventsAsync(
        Guid taskId, DateTime? completedAt, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == taskId
            && e.Type == AgentTaskEventType.Completed && e.At == completedAt
            && e.Detail.StartsWith("Delegate reported ")).ToListAsync(ct);

    public Task<List<AgentTaskLandNotification>> FindCompletionSnapshotsAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AsNoTracking().Where(n => n.TaskId == taskId
            && n.Kind == LandNotificationKind.TaskCompletion && n.CompletionSnapshotJson != null).ToListAsync(ct);

    public Task<AgentTaskSyncDebt?> FindSyncDebtAsync(Guid taskId, int attempt, CancellationToken ct) =>
        db.AgentTaskSyncDebts.AsNoTracking().SingleOrDefaultAsync(d => d.TaskId == taskId && d.Attempt == attempt, ct);

    public void AddOutcome(StageOutcome outcome) => db.StageOutcomes.Add(outcome);

    public void AddAudit(AgentTaskEvent audit) => db.AgentTaskEvents.Add(audit);
}
