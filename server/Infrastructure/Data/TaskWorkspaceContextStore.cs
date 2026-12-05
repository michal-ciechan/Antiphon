using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class TaskWorkspaceContextStore(AppDbContext db) : ITaskWorkspaceContextStore
{
    public Task<AgentSession?> ReadSessionAsync(Guid? sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<bool> HasExecutionOwnerAsync(AgentTask task, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().AnyAsync(t => t.Id == task.Id
            && t.AgentSessionId == task.AgentSessionId && t.AgentId == task.AgentId, ct);

    public Task<AgentTask?> ReadTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<AgentTask> RequireTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct);

    public Task<TaskRefWorkspaceBinding?> ReadBindingAsync(Guid bindingId, CancellationToken ct) =>
        db.TaskRefWorkspaceBindings.AsNoTracking().SingleOrDefaultAsync(b => b.Id == bindingId, ct);

    public Task<bool> HasBindingAsync(Guid taskId, CancellationToken ct) =>
        db.TaskRefWorkspaceBindings.AnyAsync(b => b.TaskId == taskId, ct);

    public async Task<IReadOnlyList<LegacyWorkspaceOwner>> ReadLegacyOwnersAsync(
        Guid taskId, string fullRef, CancellationToken ct) =>
        await db.AgentTasks.AsNoTracking()
            .Where(t => t.Id != taskId && t.RepoPath != null
                && (t.WorktreeBranch == fullRef || t.WorktreeBranch == fullRef.Substring(11)))
            .Select(t => new LegacyWorkspaceOwner(t.RepoPath, t.WorktreeBranch)).ToListAsync(ct);

    public async Task<IReadOnlyList<string>> ReadBindingOwnersAsync(string fullRef, CancellationToken ct) =>
        await db.TaskRefWorkspaceBindings.AsNoTracking()
            .Where(b => b.FullRef == fullRef).Select(b => b.RepositoryPath).ToListAsync(ct);

    public void AddBinding(TaskRefWorkspaceBinding binding) => db.TaskRefWorkspaceBindings.Add(binding);

    public void DetachBinding(TaskRefWorkspaceBinding binding) => db.Entry(binding).State = EntityState.Detached;
}
