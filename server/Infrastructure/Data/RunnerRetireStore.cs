using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class RunnerRetireStore(AppDbContext db) : IRunnerRetireStore
{
    public Task<List<SessionRunnerState>> ListRetiringAsync(CancellationToken ct) =>
        db.SessionRunnerStates
            .Where(row => row.Draining && row.RetireWhenIdle && row.RetiredAt == null)
            .ToListAsync(ct);

    public Task<bool> HasBoundSessionAsync(string runnerId, CancellationToken ct) =>
        db.AgentSessions.AnyAsync(s => s.RunnerId == runnerId
            && s.Status != SessionStatus.Stopped && s.Status != SessionStatus.Failed, ct);

    public Task<List<Guid>> ListQueuedUnboundTaskIdsAsync(string runnerId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.RunnerId == runnerId && t.Status == AgentTaskStatus.Queued
                && t.AgentSessionId == null)
            .Select(t => t.Id).ToListAsync(ct);

    public Task<SessionRunnerState?> FindStateAsync(string runnerId, CancellationToken ct) =>
        db.SessionRunnerStates.SingleOrDefaultAsync(s => s.RunnerId == runnerId, ct);

    public Task<List<AgentSession>> ListBoundSessionsAsync(string runnerId, CancellationToken ct) =>
        db.AgentSessions
            .Where(s => s.RunnerId == runnerId
                && s.Status != SessionStatus.Stopped && s.Status != SessionStatus.Failed)
            .ToListAsync(ct);

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);

    public async Task<List<RunnerResetSessionRow>> ListResetSessionsAsync(
        string runnerId, IReadOnlyCollection<Guid> listedIds, CancellationToken ct)
    {
        var ids = listedIds.ToList();
        var sessions = await db.AgentSessions.AsNoTracking()
            .Where(s => (s.RunnerId == runnerId || ids.Contains(s.Id))
                && s.Status != SessionStatus.Stopped && s.Status != SessionStatus.Failed)
            .Select(s => new { s.Id, s.Status, s.StartedAt, s.CreatedAt, s.StandingAgentId })
            .ToListAsync(ct);
        if (sessions.Count == 0)
            return [];
        var sessionIds = sessions.Select(s => s.Id).ToList();
        var tasks = await db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentSessionId != null && sessionIds.Contains(t.AgentSessionId.Value)
                && OpenStatuses.Contains(t.Status))
            .Select(t => new { t.Id, SessionId = t.AgentSessionId!.Value, t.Status, t.Attempt, t.LandRequestedAt, t.LandStartedAt })
            .ToListAsync(ct);
        var persistent = sessionIds.Select(id => id.ToString("D")).ToList();
        var standing = sessions.Where(s => s.StandingAgentId != null).Select(s => s.StandingAgentId!.Value).Distinct().ToList();
        var owners = await db.Agents.AsNoTracking()
            .Where(a => a.AlwaysOn && ((a.PersistentSessionId != null && persistent.Contains(a.PersistentSessionId))
                || standing.Contains(a.Id)))
            .Select(a => new { a.Id, a.PersistentSessionId })
            .ToListAsync(ct);
        var bySession = tasks.ToLookup(t => t.SessionId);
        return sessions.Select(s => new RunnerResetSessionRow(
                s.Id,
                s.Status,
                s.StartedAt == default ? s.CreatedAt : s.StartedAt,
                bySession[s.Id]
                    .Select(t => new RunnerResetTaskRow(t.Id, t.Status, t.LandRequestedAt != null || t.LandStartedAt != null))
                    .ToList(),
                owners.Any(a => a.PersistentSessionId == s.Id.ToString("D") || a.Id == s.StandingAgentId))
                { Attempts = bySession[s.Id].ToDictionary(t => t.Id, t => t.Attempt) })
            .ToList();
    }

    public async Task<(List<AgentTask> Tasks, List<AgentSession> Sessions)> LockResetRowsAsync(
        SessionRunnerState state, Guid[] taskIds, Guid[] sessionIds, CancellationToken ct)
    {
        var tasks = await db.AgentTasks.FromSqlInterpolated(
                $"""SELECT * FROM "AgentTasks" WHERE "Id" = ANY({taskIds}) ORDER BY "Id" FOR NO KEY UPDATE""")
            .ToListAsync(ct);
        var sessions = await db.AgentSessions.FromSqlInterpolated(
                $"""SELECT * FROM "AgentSessions" WHERE "Id" = ANY({sessionIds}) ORDER BY "Id" FOR NO KEY UPDATE""")
            .ToListAsync(ct);
        await new EfRowLocks(db).LockAsync<SessionRunnerState>(state.RunnerId, ct);
        await db.Entry(state).ReloadAsync(ct);
        return (tasks, sessions);
    }

    private static readonly AgentTaskStatus[] OpenStatuses =
        [AgentTaskStatus.Queued, AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked];
}
