using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Services;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class SessionReconciliationStore(AppDbContext db) : ISessionReconciliationStore
{
    public IRunnerSlotStore RunnerSlots => new RunnerSlotStore(db);
    public Task<int> DeferCancellationAsync(AgentSession session, CancellationToken ct) =>
        db.AgentSessions.Where(s => s.Id == session.Id && s.StartedAt == session.StartedAt && s.RunnerId == session.RunnerId
                && s.LastSeenAt == session.LastSeenAt && s.Status == SessionStatus.Stopping && s.FailureReason == DirectResumeCancellation.PendingReason)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.FailureReason, DirectResumeCancellation.DeferredReason), ct);

    public Task<List<AgentSession>> ListPendingCancellationsAsync(string runnerId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.RunnerId == runnerId && s.Status == SessionStatus.Stopping
                && s.FailureReason == DirectResumeCancellation.PendingReason)
            .ToListAsync(ct);

    public Task<bool> CompleteCancellationAsync(Guid sessionId, Guid? cardId, DateTime generation, DateTime now, CancellationToken ct) =>
        DirectResumeCancellationWrites.CompleteAsync(db, sessionId, cardId, generation, now, ct);

    // The pickup drain owns its running HTTP recipient across restarts. It has no runner
    // process to lose or reattach. A user-supplied session definition alone proves nothing.
    private IQueryable<AgentSession> RunnerSessions()
    {
        var inProcess = from pickup in db.GitHubReviewPickups
                        join task in db.AgentTasks on pickup.TaskId equals task.Id
                        where pickup.Disposition == ReviewPickupDisposition.Admitted
                            && (task.Status == AgentTaskStatus.Dispatched || task.Status == AgentTaskStatus.Working
                                || task.Status == AgentTaskStatus.Blocked)
                        select task.AgentSessionId;
        return db.AgentSessions.Where(s => s.Status != SessionStatus.Running || !inProcess.Any(id => id == s.Id));
    }

    public Task<List<AgentSession>> ListLiveAsync(SessionStatus[] liveStatuses, string? ownerRunnerId, CancellationToken ct)
    {
        var liveSessionsQuery = RunnerSessions().Where(s => liveStatuses.Contains(s.Status));
        liveSessionsQuery = ownerRunnerId is null
            ? liveSessionsQuery.Where(s => s.RunnerId == null)
            : liveSessionsQuery.Where(s => s.RunnerId == ownerRunnerId);
        return liveSessionsQuery.ToListAsync(ct);
    }

    public Task<List<StoredExitEvidence>> ListTerminalEvidenceAsync(Guid[] exitedIds, string? ownerRunnerId, CancellationToken ct) =>
        Terminal(exitedIds, ownerRunnerId).AsNoTracking()
            .Select(s => new StoredExitEvidence(s.Id, s.StartedAt, s.ExitCode, s.ExitSignal, s.ExitStopIntentJson))
            .TagWith("rt.reconcile.exit-evidence")
            .ToListAsync(ct);

    public Task<List<AgentSession>> ListTerminalAsync(Guid[] exitedIds, string? ownerRunnerId, CancellationToken ct) =>
        Terminal(exitedIds, ownerRunnerId).ToListAsync(ct);

    private IQueryable<AgentSession> Terminal(Guid[] exitedIds, string? ownerRunnerId)
    {
        var terminalQuery = db.AgentSessions.Where(s => exitedIds.Contains(s.Id)
            && (s.Status == SessionStatus.Stopped || s.Status == SessionStatus.Failed));
        return ownerRunnerId is null
            ? terminalQuery.Where(s => s.RunnerId == null)
            : terminalQuery.Where(s => s.RunnerId == ownerRunnerId);
    }

    public Task ReloadAsync(AgentSession row, CancellationToken ct) =>
        db.Entry(row).ReloadAsync(ct);

    public Task ReloadAsync(Agent row, CancellationToken ct) =>
        db.Entry(row).ReloadAsync(ct);

    public bool HasChanges() =>
        db.ChangeTracker.HasChanges();

    public Task<List<InterruptedLaunchCandidate>> ListInterruptedLaunchCandidatesAsync(string? owner, CancellationToken ct)
    {
        var query = RunnerSessions().Where(s =>
            s.Status == SessionStatus.Starting
            || (s.Status == SessionStatus.Running
                && db.AgentTasks.Any(t =>
                    t.AgentSessionId == s.Id
                    && t.Status == AgentTaskStatus.Dispatched
                    && t.DispatchedAt != null
                    && !db.TranscriptEntries.Any(e =>
                        e.AgentSessionId == s.Id
                        && e.Kind == TranscriptKinds.UserPrompt
                        && (e.Timestamp ?? e.CreatedAt) > t.DispatchedAt)
                    && (!db.SessionQueuedMessages.Any(m =>
                            m.AgentSessionId == s.Id
                            && m.Origin == QueuedMessageOrigin.Delegation
                            && (m.ExecutionTaskId == t.Id || m.SourceTaskId == t.Id)
                            && m.CreatedAt >= t.DispatchedAt)
                        || db.SessionQueuedMessages.Any(m =>
                            m.AgentSessionId == s.Id
                            && m.Origin == QueuedMessageOrigin.Delegation
                            && m.ExecutionTaskId == t.Id
                            && m.Status == QueuedMessageStatus.Pending
                            && m.DeliveryAttempts == 0
                            && m.SentAt == null
                            && m.CanceledAt == null
                            && m.LastDeliveryStartedAt == null
                            && m.DeliveryVerdict == null
                            && m.CreatedAt >= t.DispatchedAt)))));
        var candidates = owner is null
            ? query.Where(s => s.RunnerId == null)
            : query.Where(s => s.RunnerId == owner);
        // The settled-check gate matches SettledSubjectCheck.TryCancelAsync's own first filter.
        return candidates
            .Select(s => new InterruptedLaunchCandidate(s, db.AgentTasks.Any(t =>
                t.AgentSessionId == s.Id
                && t.Status == AgentTaskStatus.Dispatched
                && t.Role == StandingSpecialistSeats.Role)))
            .ToListAsync(ct);
    }

    public Task<bool> BlocksLaunchResumeAsync(Guid sessionId, DateTime generation, CancellationToken ct) =>
        CheckCompactionAdmission.BlocksGenericLaunchResumeAsync(db, sessionId, generation, ct);

    public void AddIncident(AgentIncident row) =>
        db.AgentIncidents.Add(row);

    public Task<bool> HasChannelAsync(Guid agentId, CancellationToken ct) =>
        db.ChatChannels.AsNoTracking().AnyAsync(c => c.AgentId == agentId, ct);

    public Task<Dictionary<Guid, AgentSession>> FindSessionsAsync(List<Guid> ids, CancellationToken ct) =>
        db.AgentSessions
            .Where(s => ids.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, ct);

    public async Task PersistEscalationIncidentAsync(AgentIncident incident, CancellationToken ct)
    {
        var options = (DbContextOptions<AppDbContext>)db.GetService<IDbContextOptions>();
        await using var isolated = new AppDbContext(options);
        if (await isolated.AgentIncidents.AnyAsync(i => i.Id == incident.Id, ct))
            return;
        isolated.AgentIncidents.Add(incident);
        await isolated.SaveChangesAsync(ct);
    }

    public Task<Agent?> FindClaimantAsync(Guid sessionId, CancellationToken ct) =>
        db.Agents.FirstOrDefaultAsync(a => a.PersistentSessionId == sessionId.ToString("D"), ct);

    public Task<List<Agent>> ListRunningAgentsAsync(CancellationToken ct) =>
        db.Agents
            .Where(a => a.Status == AgentStatus.Running)
            .ToListAsync(ct);

    public Task<bool> HasLiveSessionAsync(Guid sessionId, SessionStatus[] liveStatuses, CancellationToken ct) =>
        db.AgentSessions.AnyAsync(
                    s => s.Id == sessionId && liveStatuses.Contains(s.Status), ct);

    public Task<List<Guid>> ListKnownIdsAsync(List<Guid> runningIds, CancellationToken ct) =>
        db.AgentSessions
            .Where(s => runningIds.Contains(s.Id))
            .Select(s => s.Id)
            .ToListAsync(ct);

    public Task<int> CountLiveAsync(SessionStatus[] liveStatuses, CancellationToken ct) =>
        db.AgentSessions.CountAsync(s => liveStatuses.Contains(s.Status), ct);

    public async Task<(Guid TaskId, DateTime DispatchedAt)?> FindUndeliveredDispatchAsync(
        Guid sessionId, CancellationToken ct)
    {
        var row = await db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Status == AgentTaskStatus.Dispatched
                && t.DispatchedAt != null)
            .OrderByDescending(t => t.DispatchedAt)
            .Select(t => new { t.Id, t.DispatchedAt })
            .FirstOrDefaultAsync(ct);
        if (row?.DispatchedAt is not DateTime dispatchedAt)
            return null;
        return (row.Id, dispatchedAt);
    }

    public Task<bool> CancelSettledSubjectCheckAsync(Guid sessionId, DateTime utcNow, CancellationToken ct) =>
        SettledSubjectCheck.TryCancelAsync(db, sessionId, utcNow, ct);
}
