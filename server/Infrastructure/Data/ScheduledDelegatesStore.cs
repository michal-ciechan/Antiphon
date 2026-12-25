using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ScheduledDelegatesStore(AppDbContext db) : IScheduledDelegatesStore
{
    public Task<bool> IsTaskOpenAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AnyAsync(t => t.Id == taskId
            && t.Status != AgentTaskStatus.Succeeded && t.Status != AgentTaskStatus.Failed && t.Status != AgentTaskStatus.Canceled, ct);
}
