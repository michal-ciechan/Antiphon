using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class SessionDeliveryProfileStore(AppDbContext db) : ISessionDeliveryProfileStore
{
    public Task<SessionDeliverySnapshot?> FindSnapshotAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new SessionDeliverySnapshot(s.SessionBackend, s.RunnerId, s.AgentKind))
            .FirstOrDefaultAsync(ct);
}
