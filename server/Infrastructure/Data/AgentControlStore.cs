using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IAgentControlStore"/> over the caller's context. Each query is the one
/// <c>AgentControlService</c> ran. The row locks stay <c>SELECT * ... FOR UPDATE</c>, and the lost-commit reread stays
/// a direct <c>SELECT "Id" FROM "Agents" ... FOR UPDATE</c> so PostgreSQL takes the lock.
/// </summary>
public sealed class AgentControlStore(AppDbContext db) : IAgentControlStore
{
    public Task<bool> AgentExistsAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().AnyAsync(a => a.Id == agentId, ct);

    public Task<Agent?> FindAgentUntrackedAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == agentId, ct);

    public Task<string?> ReadPersistentSessionIdAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(a => a.Id == agentId).Select(a => a.PersistentSessionId).SingleAsync(ct);

    public Task<Agent?> LockAgentAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.FromSqlInterpolated($"""SELECT * FROM "Agents" WHERE "Id" = {agentId} FOR UPDATE""")
            .FirstOrDefaultAsync(ct);

    public async Task LockAgentUntrackedAsync(Guid agentId, CancellationToken ct) =>
        await db.Agents.FromSqlInterpolated($"SELECT * FROM \"Agents\" WHERE \"Id\" = {agentId} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(ct);

    public Task<List<Guid>> ListInFlightTaskIdsAsync(Guid agentId, Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.Where(t => t.AgentId == agentId && t.AgentSessionId == sessionId
                && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working))
            .OrderBy(t => t.Id).Select(t => t.Id).ToListAsync(ct);

    public async Task LockSessionAsync(Guid sessionId, CancellationToken ct) =>
        await db.AgentSessions.FromSqlInterpolated($"SELECT * FROM \"AgentSessions\" WHERE \"Id\" = {sessionId} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(ct);

    public async Task<LostCommitObservation?> ObserveLostCommitAsync(
        Guid agentId, Guid sessionId, int timeoutSeconds, CancellationToken ct)
    {
        // A composed FromSql ends up as a subquery, and PostgreSQL will not take the
        // row lock from FOR UPDATE in that position. The in-doubt reread has to wait
        // on the agent row itself, the same statement the stand-in holds.
        var connection = db.Database.GetDbConnection();
        await using var hold = connection.CreateCommand();
        hold.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        // A commit that never finishes must not stall the serial supervisor loop. 120s is the
        // grant reconcile bound. A timeout is a reread failure: the caller rethrows the original
        // commit exception, and the S-3 charge refuses not-action-pending if the commit landed.
        hold.CommandTimeout = timeoutSeconds < 1 ? 120 : timeoutSeconds;
        hold.CommandText = """SELECT "Id" FROM "Agents" WHERE "Id" = @id FOR UPDATE""";
        var id = hold.CreateParameter();
        id.ParameterName = "id";
        id.Value = agentId;
        hold.Parameters.Add(id);
        if (await hold.ExecuteScalarAsync(ct) is null)
            return null;

        var pointer = await db.Agents.AsNoTracking()
            .Where(a => a.Id == agentId)
            .Select(a => a.PersistentSessionId)
            .SingleAsync(ct);
        var startedAt = await db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => (DateTime?)s.StartedAt)
            .SingleOrDefaultAsync(ct);
        return new LostCommitObservation(pointer, startedAt);
    }

    public Task ReloadAsync(object entity, CancellationToken ct) => db.Entry(entity).ReloadAsync(ct);

    public bool IsAdded(object entity) => db.Entry(entity).State == EntityState.Added;

    public async Task<List<BoundChannelRow>> ListBoundChannelsAsync(Guid agentId, CancellationToken ct)
    {
        var rows = await db.ChatChannels.AsNoTracking()
            .Where(c => c.AgentId == agentId)
            .OrderBy(c => c.Provider).ThenBy(c => c.Title)
            .Select(c => new { c.Provider, Title = c.Title ?? c.ExternalId })
            .ToListAsync(ct);
        return rows.Select(c => new BoundChannelRow(c.Provider, c.Title)).ToList();
    }

    public Task<CheckCompactionRecovery?> FindCompactionUntrackedAsync(Guid episodeId, CancellationToken ct) =>
        db.CheckCompactionRecoveries.AsNoTracking().FirstOrDefaultAsync(r => r.Id == episodeId, ct);

    public Task<CheckCompactionRecovery> RequireCompactionUntrackedAsync(Guid episodeId, CancellationToken ct) =>
        db.CheckCompactionRecoveries.AsNoTracking().FirstAsync(r => r.Id == episodeId, ct);

    public Task<CheckCompactionRecovery?> FindCompactionAsync(Guid episodeId, CancellationToken ct) =>
        db.CheckCompactionRecoveries.FirstOrDefaultAsync(r => r.Id == episodeId, ct);

    public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<AgentSession?> FindSessionUntrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<AgentSession> RequireSessionUntrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId, ct);

    public Task<DateTime?> ReadSessionStartedAtAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => (DateTime?)s.StartedAt).SingleOrDefaultAsync(ct);

    public Task<List<EarlierSession>> ListRemoteSessionsWithoutEndAsync(Guid agentId, Guid? pointer, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => (s.StandingAgentId == agentId || s.Id == pointer)
                && s.RunnerId != null && s.RunnerId != "" && s.RunnerId != PhoneHomeProtocol.LocalRunnerId
                && s.ExitCode == null && s.ExitSignal == null
                && (s.FailureReason == null || !s.FailureReason.EndsWith(SessionEndProof.Runner)))
            .OrderByDescending(s => s.Id == pointer).ThenByDescending(s => s.CreatedAt)
            .Take(200)
            .Select(s => new EarlierSession(s.Id, s.RunnerId!, s.StartedAt, s.Status, s.FailureReason))
            .ToListAsync(ct);

    public Task<SessionRunnerState?> FindRetiredRunnerAsync(string runnerId, CancellationToken ct) =>
        db.SessionRunnerStates.AsNoTracking().SingleOrDefaultAsync(s => s.RunnerId == runnerId && s.RetiredAt != null, ct);

    public Task<bool> HasLiveSessionAsync(Guid sessionId, SessionStatus[] statuses, CancellationToken ct) =>
        db.AgentSessions.AnyAsync(s => s.Id == sessionId && statuses.Contains(s.Status), ct);

    public Task<CapacityRecoveryWait?> FindOpenCapacityWaitAsync(Guid agentId, CancellationToken ct)
    {
        var consumerKey = $"agent:{agentId:N}";
        return db.CapacityRecoveryWaits.AsNoTracking().FirstOrDefaultAsync(w =>
            (w.AgentId == agentId || w.ConsumerKey == consumerKey)
            && w.State != CapacityRecoveryWaitState.Progressed && w.State != CapacityRecoveryWaitState.Canceled
            && w.State != CapacityRecoveryWaitState.Superseded && w.State != CapacityRecoveryWaitState.Exhausted, ct);
    }

    public Task<CapacityRecoveryProviderState?> FindProviderUntrackedAsync(AgentKind kind, CancellationToken ct) =>
        db.Set<CapacityRecoveryProviderState>().AsNoTracking().FirstOrDefaultAsync(s => s.Kind == kind, ct);

    public Task<bool> BlocksAutomaticRestartAsync(Guid agentId, CancellationToken ct) =>
        CheckCompactionAdmission.BlocksAutomaticRestartAsync(db, agentId, ct);

    public Task<bool> HasInFlightWorkAsync(
        Guid agentId, Guid[] sessionIds, bool includeAgentRows, CancellationToken ct) =>
        db.AgentTasks.AnyAsync(t =>
            (t.AgentSessionId != null && sessionIds.Contains(t.AgentSessionId.Value)
                || includeAgentRows && t.AgentId == agentId)
            && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working
                || t.Status == AgentTaskStatus.Blocked), ct);

    public Task<List<SessionQueuedMessage>> ListPendingSwitchMessagesAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.Where(m => m.AgentSessionId == sessionId
            && m.Status == QueuedMessageStatus.Pending && m.RulesRefreshKey == null)
            .OrderBy(m => m.Sequence).ThenBy(m => m.Id).ToListAsync(ct);

    public Task<List<Guid>> ListUnresolvedSentIdsAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.Where(m => m.AgentSessionId == sessionId
                && m.Status == QueuedMessageStatus.Sent && m.DeliveryVerdict == null
                && m.DeliveryAttempts > 0
                && !(m.Origin == QueuedMessageOrigin.System && m.RuntimeActionKey != null
                    && m.RuntimeActionKey.StartsWith(LaunchNote.KeyPrefix)))
            .OrderBy(m => m.Sequence).ThenBy(m => m.Id).Select(m => m.Id).ToListAsync(ct);

    public async Task<long> MaxMessageSequenceAsync(Guid sessionId, CancellationToken ct) =>
        await db.SessionQueuedMessages.Where(m => m.AgentSessionId == sessionId)
            .MaxAsync(m => (long?)m.Sequence, ct) ?? 0;

    public Task<AgentSession?> FindHistoryCursorAsync(
        Guid agentId, string? persistentSessionId, Guid cursor, CancellationToken ct) =>
        History(agentId, persistentSessionId).SingleOrDefaultAsync(s => s.Id == cursor, ct);

    public Task<List<AgentSession>> ListHistoryAsync(
        Guid agentId, string? persistentSessionId, DateTime? beforeCreatedAt, Guid? beforeId, int take, CancellationToken ct)
    {
        var candidates = History(agentId, persistentSessionId);
        if (beforeCreatedAt is { } created && beforeId is { } id)
            candidates = candidates.Where(s => s.CreatedAt < created
                || s.CreatedAt == created && s.Id.CompareTo(id) < 0);
        return candidates.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).Take(take).ToListAsync(ct);
    }

    public Task<bool> AnyResumableOwnedHistoryAsync(Guid agentId, bool supportsNativeResume, CancellationToken ct) =>
        OwnedHistory(agentId).AnyAsync(s => supportsNativeResume
            || s.AgentKind == AgentKind.ClaudeCode || s.AgentKind == AgentKind.Grok, ct);

    public Task<bool> AnyClaudeOrGrokOwnedHistoryAsync(Guid agentId, CancellationToken ct) =>
        OwnedHistory(agentId).AnyAsync(s =>
            s.AgentKind == AgentKind.ClaudeCode || s.AgentKind == AgentKind.Grok, ct);

    public Task<bool> HasRefOnlyWorkAsync(Guid agentId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().AnyAsync(t => t.AgentId == agentId
            && t.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly
            && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working
                || t.Status == AgentTaskStatus.Blocked), ct);

    public async Task<OwnedWorktreeHint?> LatestOwnedWorktreeAsync(Guid agentId, CancellationToken ct)
    {
        var owned = await db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentId == agentId && t.WorktreePath != null)
            .OrderByDescending(t => t.CreatedAt)
            .Select(t => new { t.WorktreePath, t.WorktreeBranch, t.RepoPath })
            .FirstOrDefaultAsync(ct);
        return owned is null ? null : new OwnedWorktreeHint(owned.WorktreePath, owned.WorktreeBranch, owned.RepoPath);
    }

    public Task<Agent?> FindAgentByPersistentSessionAsync(string persistentSessionId, CancellationToken ct) =>
        db.Agents.FirstOrDefaultAsync(a => a.PersistentSessionId == persistentSessionId, ct);

    public Task<AgentSupervisionState?> FindSupervisionStateAsync(Guid agentId, CancellationToken ct) =>
        db.AgentSupervisionStates.FirstOrDefaultAsync(s => s.AgentId == agentId, ct);

    public Task<Card?> FindCardAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.Include(c => c.BoardColumn).FirstOrDefaultAsync(c => c.Id == cardId, ct);

    public Task<List<Card>> ListQueuedCardsAsync(Guid agentId, CancellationToken ct) =>
        db.Cards.Include(c => c.BoardColumn)
            .Where(c => c.AssignedAgentId == agentId && c.AgentQueuePosition != null)
            .OrderBy(c => c.AgentQueuePosition)
            .ThenBy(c => c.CreatedAt)
            .ToListAsync(ct);

    public void AddSession(AgentSession session) => db.AgentSessions.Add(session);

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);

    public void AddSupervisionState(AgentSupervisionState state) => db.AgentSupervisionStates.Add(state);

    private IQueryable<AgentSession> History(Guid agentId, string? persistentSessionId) =>
        db.AgentSessions.AsNoTracking().Where(s => s.CardId == null && s.WorktreeId == null
            && (s.StandingAgentId == agentId || s.StandingAgentId == null
                && (persistentSessionId == s.Id.ToString()
                    || db.AgentTasks.Any(t => t.AgentId == agentId && t.AgentSessionId == s.Id)
                    || db.AgentIncidents.Any(i => i.AgentId == agentId && i.SessionId == s.Id
                        && (i.Kind == AgentIncidentKind.Crash || i.Kind == AgentIncidentKind.RestartScheduled
                            || i.Kind == AgentIncidentKind.Recovered)))));

    private IQueryable<AgentSession> OwnedHistory(Guid agentId) =>
        db.AgentSessions.Where(s => s.CardId == null && s.WorktreeId == null
            && (s.StandingAgentId == agentId || s.StandingAgentId == null
                && (db.AgentTasks.Any(t => t.AgentId == agentId && t.AgentSessionId == s.Id)
                    || db.AgentIncidents.Any(i => i.AgentId == agentId && i.SessionId == s.Id
                        && (i.Kind == AgentIncidentKind.Crash || i.Kind == AgentIncidentKind.RestartScheduled
                            || i.Kind == AgentIncidentKind.Recovered)))));
}
