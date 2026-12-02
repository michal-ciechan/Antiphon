using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class SourceLandingAdmissionStore(AppDbContext db) : ISourceLandingAdmissionStore
{
    public Task<AgentTaskLanding?> FindLandingAsync(Guid? operationId, CancellationToken ct) =>
        db.AgentTaskLandings.AsNoTracking().SingleOrDefaultAsync(o => o.Id == operationId, ct);

    public Task<AgentTask?> FindSourceTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId, ct);

    public async Task<IReadOnlyList<Guid>> ReadBoardIdsAsync(Guid? companionCardId, Guid? sourceCardId, CancellationToken ct) =>
        await db.Cards.AsNoTracking().Where(c => c.Id == companionCardId || c.Id == sourceCardId)
            .Select(c => c.BoardId).ToListAsync(ct);

    public Task<Guid?> FindOpenTaskIdAsync(Guid operationId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.SourceLandingOperationId == operationId
                && (t.Status == AgentTaskStatus.Queued || t.Status == AgentTaskStatus.Dispatched
                    || t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Blocked))
            .Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct);
}
