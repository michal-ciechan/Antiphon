using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class SessionHealthStore(AppDbContext db) : ISessionHealthStore
{
    private static readonly SessionStatus[] LiveSessionStatuses =
        [SessionStatus.Starting, SessionStatus.Running, SessionStatus.Stopping];

    public Task<List<Agent>> ListAlwaysOnAgentsAsync(CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(a => a.AlwaysOn).ToListAsync(ct);

    public Task<AgentSession?> FindCandidateSessionAsync(Guid sessionId, AgentKind[] kinds, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .FirstOrDefaultAsync(
                s => s.Id == sessionId
                    && s.CardId == null
                    && kinds.Contains(s.AgentKind)
                    && LiveSessionStatuses.Contains(s.Status),
                ct);
}
