using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IAgentSupervisorStore"/> over the caller's context. Each query is the one
/// <c>AgentSupervisorService</c> ran. The prune keeps the retention delete, the per-agent cap delete, the standing-boot
/// exemption, the pending runner-slot exemption and the current resume-note exemption.
/// </summary>
public sealed class AgentSupervisorStore(AppDbContext db) : IAgentSupervisorStore
{
    public Task<List<StandingRecoveryCandidate>> ListStandingRecoveryCandidatesAsync(CancellationToken ct) =>
        StandingRecoveryQuery.ListAsync(db, ct);

    public Task<List<StandingAgentWait>> ListStandingWaitsAsync(CancellationToken ct) =>
        StandingAgentWaitQuery.ListAsync(db, null, ct);

    public Task<List<StandingWaitRecipient>> ListUnnotifiedCallersAsync(Guid[] taskIds, CancellationToken ct) =>
        (from t in db.AgentTasks.AsNoTracking()
         join parent in db.AgentSessions on t.ParentSessionId equals parent.Id
         where taskIds.Contains(t.Id) && t.ReplyTo == AgentTaskReplyTo.Session
            && !db.TaskSupervisionNotices.Any(n => n.TaskId == t.Id && n.Attempt == t.Attempt
                && n.Purpose == TaskSupervisionNoticePurpose.StandingWaitParent)
         select new StandingWaitRecipient(t.Id, parent.Id, parent.StartedAt,
             db.TranscriptEntries.Where(e => e.AgentSessionId == parent.Id).Max(e => (long?)e.Sequence) ?? 0))
        .ToListAsync(ct);

    public void AddNotice(TaskSupervisionNotice notice) => db.TaskSupervisionNotices.Add(notice);

    public Task<HashSet<string>> ExistingAlertKeysAsync(string[] keys, CancellationToken ct) =>
        db.Alerts.Where(a => keys.Contains(a.DedupKey)).Select(a => a.DedupKey).ToHashSetAsync(ct);

    public Task<List<PendingNotesAgedRow>> ListAgedPendingNotesAsync(DateTime cutoff, CancellationToken ct) =>
        PendingNotesAgedQuery.ListAsync(db, cutoff, ct);

    public Task<List<Agent>> ListAlwaysOnAsync(CancellationToken ct) =>
        db.Agents.Where(a => a.AlwaysOn)
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).ToListAsync(ct);

    public Task<DateTime?> ReadHerdrFailureHeldAtAsync(Guid agentId, CancellationToken ct) =>
        db.AgentSupervisionStates.AsNoTracking()
            .Where(s => s.AgentId == agentId).Select(s => s.HerdrFailureHeldAt).FirstOrDefaultAsync(ct);

    public Task ReloadAgentAsync(Agent agent, CancellationToken ct) => db.Entry(agent).ReloadAsync(ct);

    public Task<bool> HasCrashSinceAsync(Guid agentId, Guid sessionId, DateTime? since, CancellationToken ct) =>
        db.AgentIncidents.AnyAsync(i => i.AgentId == agentId
            && i.Kind == AgentIncidentKind.Crash && i.SessionId == sessionId
            && i.CreatedAt >= since, ct);

    public async Task<AgentSession?> FindSessionAsync(Guid sessionId, SessionStatus[]? statuses, CancellationToken ct)
    {
        var query = db.AgentSessions.Where(s => s.Id == sessionId);
        if (statuses is not null)
            query = query.Where(s => statuses.Contains(s.Status));
        return await query.FirstOrDefaultAsync(ct);
    }

    public Task<AgentSession?> FindSessionUntrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<bool> HasOpenCapacityWaitAsync(Guid agentId, CancellationToken ct)
    {
        var consumerKey = $"agent:{agentId:N}";
        return db.CapacityRecoveryWaits.AnyAsync(
            w => (w.AgentId == agentId || w.ConsumerKey == consumerKey)
                && w.State != CapacityRecoveryWaitState.Progressed && w.State != CapacityRecoveryWaitState.Canceled
                && w.State != CapacityRecoveryWaitState.Superseded && w.State != CapacityRecoveryWaitState.Exhausted, ct);
    }

    public async Task<CapacityRecoveryWait?> FindOpenCapacityWaitAsync(Guid agentId, CancellationToken ct)
    {
        var wait = await db.CapacityRecoveryWaits.FirstOrDefaultAsync(
            w => w.AgentId == agentId
                && w.State != CapacityRecoveryWaitState.Progressed
                && w.State != CapacityRecoveryWaitState.Canceled
                && w.State != CapacityRecoveryWaitState.Superseded
                && w.State != CapacityRecoveryWaitState.Exhausted,
            ct);
        if (wait is null)
        {
            var consumerKey = $"agent:{agentId:N}";
            wait = await db.CapacityRecoveryWaits.FirstOrDefaultAsync(
                w => w.ConsumerKey == consumerKey
                    && w.State != CapacityRecoveryWaitState.Progressed
                    && w.State != CapacityRecoveryWaitState.Canceled
                    && w.State != CapacityRecoveryWaitState.Superseded
                    && w.State != CapacityRecoveryWaitState.Exhausted,
                ct);
        }

        return wait;
    }

    public Task<CapacityRecoveryProviderState?> FindProviderAsync(AgentKind kind, CancellationToken ct) =>
        db.Set<CapacityRecoveryProviderState>().FirstOrDefaultAsync(s => s.Kind == kind, ct);

    public Task<Agent> RequireAgentAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.SingleAsync(a => a.Id == agentId, ct);

    public Task<AgentSupervisionState> RequireStateAsync(Guid agentId, CancellationToken ct) =>
        db.AgentSupervisionStates.SingleAsync(s => s.AgentId == agentId, ct);

    public async Task<AgentSupervisionState> GetOrCreateStateAsync(Guid agentId, DateTime updatedAt, CancellationToken ct)
    {
        var state = await db.AgentSupervisionStates.FirstOrDefaultAsync(s => s.AgentId == agentId, ct);
        if (state is not null && db.Entry(state).State != EntityState.Added)
            await db.Entry(state).ReloadAsync(ct);
        if (state is null)
        {
            state = new AgentSupervisionState { AgentId = agentId, UpdatedAt = updatedAt };
            db.AgentSupervisionStates.Add(state);
        }

        return state;
    }

    public Task<bool> HasStartFailureAsync(Guid agentId, string holdKey, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking().AnyAsync(
            i => i.AgentId == agentId
                && i.Kind == AgentIncidentKind.StartFailure
                && i.FailureReason == holdKey, ct);

    public Task<bool> BlocksAutomaticRestartAsync(Guid agentId, CancellationToken ct) =>
        CheckCompactionAdmission.BlocksAutomaticRestartAsync(db, agentId, ct);

    public Task<List<Guid>> ListPendingQueueIdsAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId
                && m.Status == QueuedMessageStatus.Pending
                && m.RulesRefreshKey == null)
            .OrderBy(m => m.Sequence).ThenBy(m => m.Id)
            .Select(m => m.Id)
            .ToListAsync(ct);

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);

    public void DetachAddedIncidents()
    {
        foreach (var entry in db.ChangeTracker.Entries<AgentIncident>()
            .Where(entry => entry.State == EntityState.Added).ToList())
            entry.State = EntityState.Detached;
    }

    public async Task ReloadStateIfTrackedAsync(AgentSupervisionState state, CancellationToken ct)
    {
        if (db.Entry(state).State == EntityState.Detached)
            return;
        await db.Entry(state).ReloadAsync(ct);
    }

    public Task<AgentIncident?> LatestFreshStartedAsync(Guid agentId, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .Where(i => i.AgentId == agentId && i.Kind == AgentIncidentKind.StandingAutomaticFreshStarted)
            .OrderByDescending(i => i.CreatedAt).ThenByDescending(i => i.Id)
            .FirstOrDefaultAsync(ct);

    public Task<bool> HasAlertAsync(Guid agentId, string dedupKey, CancellationToken ct) =>
        db.Alerts.AsNoTracking().AnyAsync(a => a.AgentId == agentId && a.DedupKey == dedupKey, ct);

    public bool CurrentTransactionSupportsSavepoints =>
        db.Database.CurrentTransaction is { SupportsSavepoints: true };

    public Task CreateSavepointAsync(string name, CancellationToken ct) =>
        db.Database.CurrentTransaction!.CreateSavepointAsync(name, ct);

    public Task RollbackToSavepointAsync(string name, CancellationToken ct) =>
        db.Database.CurrentTransaction!.RollbackToSavepointAsync(name, ct);

    public async Task<int> PruneIncidentsAsync(
        bool retainAllStanding,
        IReadOnlyList<string> protectedKeys,
        DateTime cutoff,
        int capPerAgent,
        CancellationToken ct)
    {
        var prunable = retainAllStanding
            ? db.AgentIncidents.Where(i => i.FailureReason == null
                || !i.FailureReason.StartsWith(StandingBootReceiptKey.Prefix))
            : db.AgentIncidents.Where(i => i.FailureReason == null || !protectedKeys.Contains(i.FailureReason));

        prunable = prunable.Where(i => i.Kind != AgentIncidentKind.RunnerSlotReleaseIntent
            || i.FailureReason == null
            || !i.FailureReason.StartsWith(RunnerSlotIntentMarkers.Pending));
        var resumeNotes = StandingResumeNote.CurrentUnresolved(db);
        prunable = prunable.Where(i => i.FailureReason != StandingResumeNote.RefusalReason
            || !resumeNotes.Any(m => m.AgentSessionId == i.SessionId && m.Id == i.Id));
        var removed = await prunable.Where(i => i.CreatedAt < cutoff).ExecuteDeleteAsync(ct);

        var overCap = await db.AgentIncidents
            .GroupBy(i => i.AgentId)
            .Where(g => g.Count() > capPerAgent)
            .Select(g => g.Key)
            .ToListAsync(ct);
        foreach (var agentId in overCap)
        {
            var keepIds = db.AgentIncidents
                .Where(i => i.AgentId == agentId)
                .OrderByDescending(i => i.CreatedAt)
                .Take(capPerAgent)
                .Select(i => i.Id);
            removed += await prunable
                .Where(i => i.AgentId == agentId && !keepIds.Contains(i.Id))
                .ExecuteDeleteAsync(ct);
        }

        return removed;
    }
}
