using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class RemoteControlModalWatchStore(AppDbContext db) : IRemoteControlModalWatchStore
{
    private static readonly SessionStatus[] LiveStatuses =
        [SessionStatus.Starting, SessionStatus.Running, SessionStatus.Stopping];

    public Task<List<AgentSession>> ListLiveSessionsAsync(HashSet<Guid> runnerSessionIds, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => runnerSessionIds.Contains(s.Id) && LiveStatuses.Contains(s.Status))
            .ToListAsync(ct);
}
