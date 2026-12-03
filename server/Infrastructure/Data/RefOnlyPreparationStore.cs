using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class RefOnlyPreparationStore(AppDbContext db) : IRefOnlyPreparationStore
{
    public Task<bool> IsCurrentQueuedAttemptAsync(AgentTask task, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().AnyAsync(t => t.Id == task.Id && t.Attempt == task.Attempt
            && t.RunnerId == task.RunnerId && t.Status == AgentTaskStatus.Queued
            && t.ConcurrencyToken == task.ConcurrencyToken, ct);

    public Task<int> AdvanceBindingAsync(Guid? bindingId, Guid taskId, long? revision,
        TaskRefWorkspacePreparationState? current, TaskRefWorkspacePreparationState next, CancellationToken ct) =>
        db.TaskRefWorkspaceBindings.Where(b => b.Id == bindingId
                && b.TaskId == taskId && b.Revision == revision && b.PreparationState == current)
            .ExecuteUpdateAsync(u => u.SetProperty(b => b.PreparationState, next)
                .SetProperty(b => b.Revision, b => b.Revision + 1), ct);

    public void StageProgressBaseline(AgentTask task, string baselineJson)
    {
        if (db.Entry(task).State == EntityState.Detached)
            db.Attach(task);
        task.ProgressBaselineJson = baselineJson;
        db.Entry(task).Property(t => t.ProgressBaselineJson).IsModified = true;
    }
}
