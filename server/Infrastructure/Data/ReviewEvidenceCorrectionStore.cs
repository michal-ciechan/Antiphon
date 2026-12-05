using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed class ReviewEvidenceCorrectionStore(AppDbContext db) : IReviewEvidenceCorrectionStore
{
    public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<AgentTask> GetTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct);

    public Task<StageOutcome?> FindOutcomeAsync(Guid outcomeId, CancellationToken ct) =>
        db.StageOutcomes.AsNoTracking().SingleOrDefaultAsync(o => o.Id == outcomeId, ct);

    public Task<StageOutcome?> FindActiveReviewOutcomeAsync(Guid taskId, CancellationToken ct) =>
        StageOutcomeStore.ActiveQuery(db.StageOutcomes.AsNoTracking(), db)
            .Where(o => o.StageTaskId == taskId && o.Stage == OrchestrationStage.Review)
            .OrderByDescending(o => o.RecordedAt).ThenByDescending(o => o.Id).FirstOrDefaultAsync(ct);

    public Task<ReviewEvidenceCorrection?> FindCorrectionAsync(
        Guid predecessorId, string bundleDigest, CancellationToken ct) =>
        db.ReviewEvidenceCorrections.AsNoTracking()
            .SingleOrDefaultAsync(c => c.PredecessorOutcomeId == predecessorId && c.CanonicalBundleDigest == bundleDigest, ct);

    public Task<List<ReviewEvidenceCorrection>> FindLinksAsync(Guid successorId, CancellationToken ct) =>
        db.ReviewEvidenceCorrections.AsNoTracking().Where(c => c.SuccessorOutcomeId == successorId).ToListAsync(ct);

    public Task<Guid?> GetBoardIdAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.Where(c => c.Id == cardId).Select(c => (Guid?)c.BoardId).SingleAsync(ct);

    public void AddCorrection(ReviewEvidenceCorrection correction) => db.ReviewEvidenceCorrections.Add(correction);
    public void AddOutcome(StageOutcome outcome) => db.StageOutcomes.Add(outcome);
    public void AddAudit(AgentTaskEvent audit) => db.AgentTaskEvents.Add(audit);
}
