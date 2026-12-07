using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class LandApprovalStore(AppDbContext db) : ILandApprovalStore
{
    public IReviewEvidenceCorrectionStore Corrections { get; } = new ReviewEvidenceCorrectionStore(db);

    public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<StageOutcome?> FindOutcomeAsync(Guid outcomeId, CancellationToken ct) =>
        db.StageOutcomes.AsNoTracking().SingleOrDefaultAsync(o => o.Id == outcomeId, ct);

    public Task<bool> IsSupersededAsync(Guid outcomeId, CancellationToken ct) =>
        db.StageOutcomes.AsNoTracking().AnyAsync(o => o.SupersedesId == outcomeId, ct);
}
