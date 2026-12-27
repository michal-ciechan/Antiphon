using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class DelegationWorktreeStore(AppDbContext db) : IDelegationWorktreeStore
{
    public Task<string?> FindProjectBaseBranchAsync(Guid projectId, CancellationToken ct) =>
        db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => p.BaseBranch)
            .FirstOrDefaultAsync(ct);

    public Task<string?> FindCardIdentifierAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.AsNoTracking().Where(c => c.Id == cardId).Select(c => c.Identifier).SingleOrDefaultAsync(ct);

    public Task<bool> IsParkedAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskParks.AnyAsync(p => p.TaskId == taskId, ct);

    public Task<Guid?> FindOtherBranchOwnerAsync(Guid taskId, string branch, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.Id != taskId && t.WorktreeBranch == branch)
            .Select(t => (Guid?)t.Id)
            .FirstOrDefaultAsync(ct);
}
