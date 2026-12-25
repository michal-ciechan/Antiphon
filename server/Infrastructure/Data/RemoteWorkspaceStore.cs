using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class RemoteWorkspaceStore(AppDbContext db) : IRemoteWorkspaceStore
{
    public Task<TaskWorktreeMirrorBinding?> FindPreparationAsync(
        Guid taskId, int attempt, string runnerId, string runnerStoreId, CancellationToken ct) =>
        db.TaskWorktreeMirrorBindings.AsNoTracking()
            .Where(row => row.TaskId == taskId && row.Attempt == attempt && row.RunnerId == runnerId
                && row.RunnerStoreId == runnerStoreId)
            .OrderBy(row => row.CreatedAt)
            .FirstOrDefaultAsync(ct);

    public void AddMirrorBinding(TaskWorktreeMirrorBinding row) => db.TaskWorktreeMirrorBindings.Add(row);

    public Task<List<WorkspaceSlotDecisionEvent>> ListSlotDecisionEventsAsync(Guid taskId, string preparation, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.WorkspaceSlotDecision
                && e.Detail.Contains(preparation))
            .OrderBy(e => e.At)
            .Select(e => new WorkspaceSlotDecisionEvent(e.Detail, e.At))
            .ToListAsync(ct);

    public void AddEvent(AgentTaskEvent entry) => db.AgentTaskEvents.Add(entry);

    public Task LockTaskAsync(Guid taskId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT \"Id\" FROM \"AgentTasks\" WHERE \"Id\" = {taskId} FOR UPDATE", ct);

    public Task<TaskWorktreeMirrorBinding?> FindBindingByPreparationAsync(Guid preparationId, CancellationToken ct) =>
        db.TaskWorktreeMirrorBindings
            .FirstOrDefaultAsync(candidate => candidate.PreparationId == preparationId, ct);
}
