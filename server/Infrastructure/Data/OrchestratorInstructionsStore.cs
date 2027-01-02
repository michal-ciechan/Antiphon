using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class OrchestratorInstructionsStore(AppDbContext db) : IOrchestratorInstructionsStore
{
    public Task<OrchestratorInstructionsState?> ReadStateAsync(CancellationToken ct) =>
        db.OrchestratorInstructionsStates.AsNoTracking()
            .SingleOrDefaultAsync(state => state.Id == OrchestratorInstructionsState.FleetId, ct);

    public Task<OrchestratorInstructionsState?> FindStateAsync(CancellationToken ct) =>
        db.OrchestratorInstructionsStates
            .SingleOrDefaultAsync(state => state.Id == OrchestratorInstructionsState.FleetId, ct);

    public void AddState(OrchestratorInstructionsState row) => db.OrchestratorInstructionsStates.Add(row);

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);

    public Task<List<Guid>> ListOrchestratorBundleAgentIdsAsync(CancellationToken ct) =>
        db.AgentBundleAttachments.AsNoTracking()
            .Where(attachment => attachment.BundleKey == IOrchestratorInstructionsStore.OrchestratorBundleKey)
            .Select(attachment => attachment.AgentId)
            .ToListAsync(ct);

    public Task<List<OrchestratorInstructionsAgentRow>> ListAgentsAsync(CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Select(agent => new OrchestratorInstructionsAgentRow(
                agent.Id,
                agent.IsPoolDelegate,
                agent.StandingSpecialistRole,
                agent.PersistentSessionId,
                agent.PolicyRefreshMode))
            .ToListAsync(ct);

    public Task<List<OrchestratorInstructionsTask>> ListActiveTasksAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(task => task.Status == AgentTaskStatus.Dispatched || task.Status == AgentTaskStatus.Working)
            .Select(task => new OrchestratorInstructionsTask(task.Kind, task.Status, task.AgentSessionId))
            .ToListAsync(ct);

    public async Task<List<OrchestratorInstructionsSession>> ListSessionsAsync(Guid[] sessionIds, CancellationToken ct)
    {
        var rows = await SessionRows(db, sessionIds).ToListAsync(ct);
        return rows.Select(row => new OrchestratorInstructionsSession(
                row.Id,
                row.StandingAgentId,
                row.Status,
                row.SessionBackend,
                row.CardId,
                row.OrchestratorInstructionsVersion,
                Latest(Latest(row.StartedAt, row.LaunchResumedAt), row.LastTranscriptAt)))
            .ToList();
    }

    internal sealed record SessionRow(Guid Id, Guid? StandingAgentId, SessionStatus Status, SessionBackend SessionBackend,
        Guid? CardId, string? OrchestratorInstructionsVersion, DateTime StartedAt, DateTime? LaunchResumedAt, DateTime? LastTranscriptAt);

    // Each session's newest line comes from its last line alone, as in AgentTaskStore.LatestTranscriptAt: a maximum per
    // session read the whole history of every standing session once a minute.
    internal static IQueryable<SessionRow> SessionRows(AppDbContext db, Guid[] sessionIds) =>
        db.AgentSessions.AsNoTracking()
            .Where(session => sessionIds.Contains(session.Id))
            .Select(session => new SessionRow(
                session.Id,
                session.StandingAgentId,
                session.Status,
                session.SessionBackend,
                session.CardId,
                session.OrchestratorInstructionsVersion,
                session.StartedAt,
                session.LaunchResumedAt,
                db.TranscriptEntries.Where(line => line.AgentSessionId == session.Id)
                    .OrderByDescending(line => line.Sequence).Select(line => (DateTime?)line.CreatedAt).FirstOrDefault()));

    private static DateTime Latest(DateTime first, DateTime? second) =>
        second is { } value && value > first ? value : first;

    public Task<List<AgentSession>> ListTrackedSessionsAsync(IReadOnlyList<Guid> sessionIds, CancellationToken ct) =>
        db.AgentSessions.Where(session => sessionIds.Contains(session.Id)).ToListAsync(ct);

    public Task<List<SessionQueuedMessage>> ListPendingNoticesAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages
            .Where(message => message.AgentSessionId == sessionId
                && message.Status == QueuedMessageStatus.Pending
                && message.NoteHeader == IOrchestratorInstructionsStore.NoteHeader)
            .ToListAsync(ct);

    public Task<Guid?> FindAgentIdBySessionTextAsync(string sessionText, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(agent => agent.PersistentSessionId == sessionText)
            .Select(agent => (Guid?)agent.Id)
            .FirstOrDefaultAsync(ct);
}
