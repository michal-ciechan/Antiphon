using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9: <see cref="IAgentTaskCeilingDecisionStore"/> over the decision scope's context.</summary>
public sealed class AgentTaskCeilingDecisionStore(AppDbContext db) : IAgentTaskCeilingDecisionStore
{
    public ITaskDeadlineStore Deadlines { get; } = new TaskDeadlineStore(db);

    public Task<AgentTask?> TrackedTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.SingleOrDefaultAsync(t => t.Id == taskId, ct);

    public Task ReloadAsync(AgentTask task, CancellationToken ct) => db.Entry(task).ReloadAsync(ct);

    public Task<bool> RunningGenerationExistsAsync(Guid sessionId, DateTime generation, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().AnyAsync(s => s.Id == sessionId
            && s.StartedAt == generation && s.Status == SessionStatus.Running && s.EndedAt == null, ct);

    public void AddTaskEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);

    public async Task<bool> TrySaveFencedAsync(Guid taskId, int attempt, Guid sessionId, DateTime generation, CancellationToken ct)
    {
        db.RuntimeActionTaskFence = new(taskId, attempt, sessionId, generation);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException) { return false; }
        finally { db.RuntimeActionTaskFence = null; }
    }

    public Task<List<AgentTask>> FamilyAsync(AgentTask task, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.RootTaskId == task.RootTaskId).ToListAsync(ct);
}
