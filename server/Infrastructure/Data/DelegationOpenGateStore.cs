using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class DelegationOpenGateStore(AppDbContext db) : IDelegationOpenGateStore
{
    private static readonly AgentTaskStatus[] OpenStatuses =
    [
        AgentTaskStatus.Queued,
        AgentTaskStatus.Dispatched,
        AgentTaskStatus.Working,
    ];

    public Task<List<TaskPopulationRow>> ReadOpenAsync(Guid? projectId, CancellationToken ct) =>
        db.AgentTasks
            .AsNoTracking()
            .Where(AgentTaskRoles.NotSpecialist)
            .Where(t => OpenStatuses.Contains(t.Status))
            .Where(t => t.ProjectId == projectId)
            .Select(t => new TaskPopulationRow(t.Id, t.ProjectId, t.Role, t.Status, t.CreatedAt, false, t.Title, null))
            .ToListAsync(ct);

    public Task<List<TaskPopulationRow>> ReadPopulationAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Select(t => new TaskPopulationRow(
                t.Id, t.ProjectId, t.Role, t.Status, t.CreatedAt, t.CapacityWaitRetained, t.Title, null))
            .ToListAsync(ct);

    public Task<List<OpenGateFinding>> ReadFindingsAsync(IReadOnlyList<Guid> taskIds, CancellationToken ct) =>
        db.WorktreeHealthFindings
            .AsNoTracking()
            .Where(f => f.ClearedAt == null && f.TaskId != null && taskIds.Contains(f.TaskId.Value))
            .Select(f => new OpenGateFinding(f.TaskId!.Value, f.Detail, f.Shape))
            .ToListAsync(ct);
}
