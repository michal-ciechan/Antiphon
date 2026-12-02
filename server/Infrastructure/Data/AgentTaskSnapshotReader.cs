using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9: <see cref="IAgentTaskSnapshotReader"/> over the caller's <see cref="AppDbContext"/>.</summary>
public sealed class AgentTaskSnapshotReader(AppDbContext db) : IAgentTaskSnapshotReader
{
    public Task<AgentTask?> FindAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId, ct);

    public async Task<IReadOnlyList<AgentTask>> ListAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken ct) =>
        await db.AgentTasks.AsNoTracking().Where(t => taskIds.Contains(t.Id)).ToListAsync(ct);
}
