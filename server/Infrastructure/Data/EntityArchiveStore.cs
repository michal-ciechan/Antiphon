using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class EntityArchiveStore(AppDbContext db) : IEntityArchiveStore
{
    private static readonly SessionStatus[] LiveSessionStatuses =
    [
        SessionStatus.Created,
        SessionStatus.Starting,
        SessionStatus.Running,
        SessionStatus.Stopping
    ];

    private static readonly AgentTaskStatus[] OpenTaskStatuses =
    [
        AgentTaskStatus.Queued,
        AgentTaskStatus.Dispatched,
        AgentTaskStatus.Working,
        AgentTaskStatus.Blocked
    ];

    public Task<List<string>> ListBoardAgentNamesAsync(Guid boardId, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.BoardId == boardId)
            .Select(a => a.Name)
            .ToListAsync(ct);

    public Task<List<string>> ListProjectAgentNamesAsync(Guid projectId, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.PoolProjectId == projectId
                || (a.BoardId != null && db.Boards.Any(b => b.Id == a.BoardId && b.ProjectId == projectId)))
            .Select(a => a.Name)
            .ToListAsync(ct);

    public Task<List<Guid>> ListProjectBoardIdsAsync(Guid projectId, CancellationToken ct) =>
        db.Boards.AsNoTracking()
            .Where(b => b.ProjectId == projectId)
            .Select(b => b.Id)
            .ToListAsync(ct);

    public Task<bool> AnyLiveCardSessionOnBoardAsync(Guid boardId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .AnyAsync(
                s => s.CardId != null
                    && LiveSessionStatuses.Contains(s.Status)
                    && db.Cards.Any(c => c.Id == s.CardId && c.BoardId == boardId),
                ct);

    public Task<List<string>> ListBoardPersistentSessionIdsAsync(Guid boardId, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.BoardId == boardId && a.PersistentSessionId != null)
            .Select(a => a.PersistentSessionId!)
            .ToListAsync(ct);

    public Task<bool> AnyLiveSessionAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .AnyAsync(s => sessionIds.Contains(s.Id) && LiveSessionStatuses.Contains(s.Status), ct);

    public Task<bool> AnyOpenCardTaskOnBoardAsync(Guid boardId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .AnyAsync(
                t => OpenTaskStatuses.Contains(t.Status)
                    && t.CardId != null
                    && db.Cards.Any(c => c.Id == t.CardId && c.BoardId == boardId),
                ct);

    public Task<bool> AnyOpenProjectTaskAsync(Guid projectId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .AnyAsync(t => t.ProjectId == projectId && OpenTaskStatuses.Contains(t.Status), ct);
}
