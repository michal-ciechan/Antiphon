using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class SessionOwnerLookupStore(AppDbContext db) : ISessionOwnerLookupStore
{
    public Task<Guid?> FindStandingOwnerAsync(Guid sessionId, CancellationToken ct)
    {
        var sessionIdText = sessionId.ToString("D");
        return db.Agents
            .Where(a => a.PersistentSessionId == sessionIdText)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(ct);
    }

    public Task<Guid?> FindNewestExistingTaskAgentAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.AgentSessionId == sessionId
                && t.AgentId != null
                && db.Agents.Any(a => a.Id == t.AgentId))
            .OrderByDescending(t => t.DispatchedAt ?? t.CreatedAt)
            .Select(t => t.AgentId)
            .FirstOrDefaultAsync(ct);
}
