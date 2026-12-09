using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AgentTaskWorktreeBaseResolverStore(AppDbContext db) : IAgentTaskWorktreeBaseResolverStore
{
    public ICardSiblingInventoryStore Siblings { get; } = new CardSiblingInventoryStore(db);

    public async Task<string?> FindProjectBaseBranchAsync(Guid projectId, CancellationToken token) =>
        await db.Projects.AsNoTracking().Where(p => p.Id == projectId)
            .Select(p => p.BaseBranch).FirstOrDefaultAsync(token);

    public Task<bool> HasOpenWriterAsync(AgentTask task, AgentTask row, CancellationToken token) =>
        db.AgentTasks.AsNoTracking()
            .AnyAsync(w => w.Id != task.Id && w.Id != row.Id
                && (w.Status == AgentTaskStatus.Queued || w.Status == AgentTaskStatus.Dispatched
                    || w.Status == AgentTaskStatus.Working || w.Status == AgentTaskStatus.Blocked)
                && (w.WorktreePath == row.WorktreePath || w.WorkingDirectory == row.WorktreePath), token);
}
