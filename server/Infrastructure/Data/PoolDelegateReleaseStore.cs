using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class PoolDelegateReleaseStore(AppDbContext db) : IPoolDelegateReleaseStore
{
    public Task<PoolDelegateSessionState?> ReadSessionStateAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new PoolDelegateSessionState(s.Status, s.RunnerId))
            .FirstOrDefaultAsync(ct);

    public async Task<bool> HasReleaseUnresolvedAsync(Guid agentId, Guid? sessionId, CancellationToken ct)
    {
        var kind = AgentIncidentKind.DelegateReleaseUnresolved;
        return db.AgentIncidents.Local.Any(i => i.AgentId == agentId && i.SessionId == sessionId && i.Kind == kind)
            || await db.AgentIncidents.AnyAsync(
                i => i.AgentId == agentId && i.SessionId == sessionId && i.Kind == kind, ct);
    }

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);
}

/// <summary>
/// CARD-0691's composable pool-release predicates, which (d) callers still nest inside their own context's queries.
/// They lived on <c>PoolDelegateRelease</c> until CARD-1729 Phase 9 moved its persistence behind
/// <see cref="IPoolDelegateReleaseStore"/>.
/// </summary>
internal static class PoolDelegateReleaseQueries
{
    /// <summary>
    /// Tasks launched with a requested model alias. The shop, the desktop warm query, and a
    /// pinned pool follow-up share this predicate: that row's process still carries the alias.
    /// </summary>
    internal static IQueryable<AgentTask> WithRequestedAlias(AppDbContext db) =>
        db.AgentTasks.Where(t => t.RequestedModelAlias != null);

    // Scope the reservation to its still-open blocked attempt. Continuation or explicit
    // cancellation releases only that attempt; another blocked task's custody survives.
    internal static IQueryable<AgentTaskPark> Reservations(AppDbContext db) => db.AgentTaskParks.Where(p =>
        p.State != AgentTaskParkState.Resumed && db.AgentTasks.Any(t => t.Id == p.TaskId
            && t.Status == AgentTaskStatus.Blocked && t.Attempt == p.Attempt));
}
