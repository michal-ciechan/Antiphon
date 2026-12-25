using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9: <see cref="ILandingOperationReader"/> over the caller's <see cref="AppDbContext"/>.</summary>
public sealed class LandingOperationReader(AppDbContext db) : ILandingOperationReader
{
    public async Task<IReadOnlyList<LandingOperationRow>> OperationsAsync(Guid taskId, CancellationToken ct) =>
        await db.AgentTaskLandings.AsNoTracking().Where(o => o.TaskId == taskId)
            .Select(o => new LandingOperationRow(o.Id, o.Phase, o.CreatedAt, o.UpdatedAt)).ToListAsync(ct);
}
