using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IReviewEvidenceCorrectionStore
{
    Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct);
    Task<AgentTask> GetTaskAsync(Guid taskId, CancellationToken ct);
    Task<StageOutcome?> FindOutcomeAsync(Guid outcomeId, CancellationToken ct);
    Task<StageOutcome?> FindActiveReviewOutcomeAsync(Guid taskId, CancellationToken ct);
    Task<ReviewEvidenceCorrection?> FindCorrectionAsync(Guid predecessorId, string bundleDigest, CancellationToken ct);
    Task<List<ReviewEvidenceCorrection>> FindLinksAsync(Guid successorId, CancellationToken ct);
    Task<Guid?> GetBoardIdAsync(Guid cardId, CancellationToken ct);
    void AddCorrection(ReviewEvidenceCorrection correction);
    void AddOutcome(StageOutcome outcome);
    void AddAudit(AgentTaskEvent audit);
}
