using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AgentChannelStore(AppDbContext db) : IAgentChannelStore
{
    // Static fields, as on the service, so the SQL parameters keep their names.
    private static readonly SessionStatus[] SourceStatuses = [SessionStatus.Starting, SessionStatus.Running];
    private static readonly SessionStatus[] TargetStatuses = [SessionStatus.Running];

    public Task<AgentSession?> FindObservedSourceAsync(Guid sourceSessionId, CancellationToken ct) =>
        db.AgentSessions
            .AsNoTracking()
            .Include(s => s.Card)
            .FirstOrDefaultAsync(s => s.Id == sourceSessionId, ct);

    public Task<AgentSession?> FindMentionSourceAsync(Guid sourceSessionId, CancellationToken ct) =>
        db.AgentSessions
            .AsNoTracking()
            .Include(s => s.Card)
            .FirstOrDefaultAsync(s => s.Id == sourceSessionId && SourceStatuses.Contains(s.Status), ct);

    public Task<AgentSession?> FindSourceAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions
            .AsNoTracking()
            .Include(s => s.Card)
            .FirstOrDefaultAsync(s => s.Id == sessionId && SourceStatuses.Contains(s.Status), ct);

    public Task<AgentSession?> FindTargetAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions
            .AsNoTracking()
            .Include(s => s.Card)
            .FirstOrDefaultAsync(s => s.Id == sessionId && TargetStatuses.Contains(s.Status), ct);

    public Task<List<AgentSession>> ListMentionTargetsAsync(
        AgentSession source, HashSet<Guid> liveSessionIds, IReadOnlyList<string> pendingRunnerIds, CancellationToken ct) =>
        db.AgentSessions
            .AsNoTracking()
            .Include(s => s.Card)
            .Where(s => s.Id != source.Id
                && (liveSessionIds.Contains(s.Id) || pendingRunnerIds.Contains(s.RunnerId!))
                && TargetStatuses.Contains(s.Status)
                && s.Card.BoardId == source.Card.BoardId)
            .ToListAsync(ct);
}
