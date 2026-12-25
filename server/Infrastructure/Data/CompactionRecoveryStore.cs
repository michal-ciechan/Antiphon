using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed class CompactionRecoveryStore(AppDbContext db) : ICompactionRecoveryStore
{
    public Task<bool> UsesGrokRulesAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AnyAsync(s => s.Id == sessionId && s.AgentKind == AgentKind.Grok
            && s.GrokRulesGeneration != null, ct);

    public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<Agent?> FindStandingAgentAsync(Guid sessionId, CancellationToken ct)
    {
        var sessionText = sessionId.ToString("D");
        return db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.PersistentSessionId == sessionText, ct);
    }
}
