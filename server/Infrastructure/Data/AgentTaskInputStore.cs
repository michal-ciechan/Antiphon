using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AgentTaskInputStore(AppDbContext db) : IAgentTaskInputStore
{
    public async Task<AgentTaskInputRow?> FindInputAsync(Guid taskId, Guid eventId, CancellationToken ct)
    {
        var input = await db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.Id == eventId && e.AgentTaskId == taskId
                && e.InputBody != null
                && (e.Type == AgentTaskEventType.Refined || e.Type == AgentTaskEventType.Replied))
            .Select(e => new { e.AgentSessionId, e.InputBody })
            .FirstOrDefaultAsync(ct);
        return input is null ? null : new AgentTaskInputRow(input.AgentSessionId, input.InputBody);
    }
}
