using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class LandCompletionFactsStore(AppDbContext db) : ILandCompletionFactsStore
{
    public Task<AgentTaskLanding?> FindLandingAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskLandings.AsNoTracking().SingleOrDefaultAsync(o => o.Id == id, ct);

    public Task<AgentTaskLandRequest?> FindLandRequestAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct);

    public Task<AgentTaskLandNotification?> FindLatestOutcomeNoteAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AsNoTracking().Where(n => n.TaskId == taskId && n.Kind == LandNotificationKind.Outcome)
            .OrderByDescending(n => n.CreatedAt).FirstOrDefaultAsync(ct);

    public Task<StageOutcome?> FindLatestActiveReviewAsync(Guid stageTaskId, CancellationToken ct) =>
        StageOutcomeStore.ActiveQuery(db.StageOutcomes.AsNoTracking(), db)
            .Where(o => o.StageTaskId == stageTaskId && o.Stage == OrchestrationStage.Review)
            .OrderByDescending(o => o.RecordedAt).ThenByDescending(o => o.Id)
            .FirstOrDefaultAsync(ct);
}
