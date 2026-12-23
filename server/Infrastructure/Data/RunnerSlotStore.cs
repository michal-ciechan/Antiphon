using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9: <see cref="IRunnerSlotStore"/> over the scoped context. The queries are the ones
/// <c>RunnerSlotService</c> ran, with the <see cref="RunnerSlotIntentMarkers"/> constants still SQL literals.
/// </summary>
public sealed class RunnerSlotStore(AppDbContext db) : IRunnerSlotStore
{
    private const string PendingPrefix = RunnerSlotIntentMarkers.Pending;
    private const string PendingCustodyReleasePrefix = RunnerSlotIntentMarkers.PendingCustodyRelease;
    private const string ReconciledMarker = RunnerSlotIntentMarkers.Reconciled;
    private const string ClosedPrefix = RunnerSlotIntentMarkers.Closed;

    /// <summary>Pending runner slot release intents, untracked; also the attention feed's stop-stuck inventory.</summary>
    internal static IQueryable<AgentIncident> PendingIntents(AppDbContext db) =>
        db.AgentIncidents.AsNoTracking()
            .Where(i => i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent
                && i.FailureReason != null && i.FailureReason.StartsWith(PendingPrefix));

    internal static IQueryable<AgentIncident> ResumeIntents(AppDbContext db) =>
        PendingIntents(db).Where(i => i.FailureReason!.StartsWith(RunnerSlotIntentMarkers.ResumeFence)
            || i.FailureReason.StartsWith(RunnerSlotIntentMarkers.ResumeRecovery));

    public Task<Dictionary<Guid, SeatDesktopRow>> LoadDesktopAsync(Guid[] sessionIds, CancellationToken ct) =>
        SeatDesktopJoin.LoadAsync(db, sessionIds, ct);

    public Task<List<RunnerSlotPendingIntent>> ListPendingAsync(bool localCustodyOnly, CancellationToken ct)
    {
        var query = PendingIntents(db);
        if (localCustodyOnly)
        {
            const string local = PendingCustodyReleasePrefix + PhoneHomeProtocol.LocalRunnerId + ":";
            query = query.Where(incident => incident.FailureReason!.StartsWith(local)
                && !incident.FailureReason.Substring(local.Length).Contains(":"));
        }
        return query
            .OrderBy(incident => incident.CreatedAt)
            .Select(incident => new RunnerSlotPendingIntent(incident.Id, incident.SessionId, incident.FailureReason,
                incident.Message, incident.CreatedAt))
            .ToListAsync(ct);
    }

    public Task<List<RunnerSlotIntentState>> ListIntentStatesAsync(IReadOnlyCollection<Guid> intentIds, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .Where(incident => intentIds.Contains(incident.Id))
            .OrderBy(incident => incident.CreatedAt)
            .Select(incident => new RunnerSlotIntentState(incident.Id, incident.SessionId, incident.FailureReason))
            .ToListAsync(ct);

    public Task<RunnerSlotIntentHistoryDto?> FindIntentAsync(Guid intentId, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .Where(i => i.Id == intentId && i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent)
            .Select(i => new RunnerSlotIntentHistoryDto(i.Id, i.SessionId, i.Message, i.FailureReason, i.CreatedAt))
            .SingleOrDefaultAsync(ct);

    public Task<List<RunnerSlotIntentHistoryDto>> ListPendingPageAsync(
        RunnerSlotPendingRunnerFilter? runner, Guid? sessionId, Guid? after, int take, CancellationToken ct)
    {
        var query = PendingIntents(db);
        if (runner is not null)
        {
            var direct = runner.Direct;
            var orphan = runner.Orphan;
            var kill = runner.Kill;
            var custody = runner.Custody;
            var runnerId = direct[PendingPrefix.Length..];
            var retry = RunnerSlotIntentMarkers.ResumeFence + runnerId + ":";
            var recovery = RunnerSlotIntentMarkers.ResumeRecovery + runnerId + ":";
            query = query.Where(i => i.FailureReason == direct || i.FailureReason == orphan
                || (i.FailureReason!.StartsWith(kill) && !i.FailureReason.Substring(kill.Length).Contains(":"))
                || (i.FailureReason.StartsWith(retry) && !i.FailureReason.Substring(retry.Length).Contains(":"))
                || (i.FailureReason.StartsWith(recovery) && !i.FailureReason.Substring(recovery.Length).Contains(":"))
                || (i.FailureReason.StartsWith(custody) && !i.FailureReason.Substring(custody.Length).Contains(":")));
        }
        if (sessionId is Guid session)
            query = query.Where(i => i.SessionId == session);
        if (after is Guid cursor)
            query = query.Where(i => i.Id.CompareTo(cursor) > 0);
        return query.OrderBy(i => i.Id).Take(take)
            .Select(i => new RunnerSlotIntentHistoryDto(i.Id, i.SessionId, i.Message, i.FailureReason, i.CreatedAt))
            .ToListAsync(ct);
    }

    public Task<int> MarkPendingAsync(Guid intentId, string failureReason, CancellationToken ct) =>
        db.AgentIncidents
            .Where(incident => incident.Id == intentId && incident.Kind == AgentIncidentKind.RunnerSlotReleaseIntent
                && incident.FailureReason != null
                && incident.FailureReason.StartsWith(PendingPrefix))
            .ExecuteUpdateAsync(set => set.SetProperty(incident => incident.FailureReason, failureReason), ct);

    public async Task<bool> CloseResumeIntentAsync(ResumeFence fence, bool recovery, string outcome, DateTime now, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var marker = recovery ? fence.RecoveryMarker : fence.RetryMarker;
        var exact = ResumeIntents(db).Where(i => i.Id == fence.IntentId && i.SessionId == fence.SessionId
            && i.CreatedAt == fence.CreatedAt && i.FailureReason == marker);
        if (!recovery)
            exact = exact.Where(i => db.AgentSessions.Any(s => s.Id == i.SessionId && s.StartedAt != fence.Generation));

        if (await exact.ExecuteUpdateAsync(u => u.SetProperty(i => i.FailureReason, outcome), ct) != 1)
            return false;
        if (recovery && await db.WorkspaceUseReservations
            .Where(r => r.Id == fence.IntentId && r.Active && r.Kind == WorkspaceReservationKind.HistoricalFence
                && r.SessionId == null && r.TaskId == null && r.RetirementId == null)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.Active, false).SetProperty(r => r.ReleasedAt, now), ct) != 1)
            return false;
        await transaction.CommitAsync(ct);
        return true;
    }

    public Task SetRetryMessageAsync(Guid intentId, string message, CancellationToken ct) =>
        PendingIntents(db).Where(i => i.Id == intentId)
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.Message, message), ct);

    public Task<int> ClaimPendingAsync(Guid sessionId, string direct, string swept, CancellationToken ct) =>
        db.AgentIncidents
            .Where(incident => incident.Kind == AgentIncidentKind.RunnerSlotReleaseIntent
                && incident.SessionId == sessionId
                && (incident.FailureReason == direct || incident.FailureReason == swept))
            .ExecuteUpdateAsync(set => set.SetProperty(incident => incident.FailureReason, ReconciledMarker), ct);

    public Task<AgentIncident?> LockIntentAsync(Guid intentId, CancellationToken ct) =>
        db.AgentIncidents
            .FromSqlInterpolated($"SELECT * FROM \"AgentIncidents\" WHERE \"Id\" = {intentId} FOR UPDATE SKIP LOCKED")
            .AsNoTracking()
            .SingleOrDefaultAsync(ct);

    public Task LockObligationAsync(string key, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);

    public Task<Guid?> FindObligationAsync(Guid? sessionId, string? failureReason, string? custodyIdentity, CancellationToken ct)
    {
        var candidates = db.AgentIncidents.AsNoTracking()
            .Where(i => i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent && i.SessionId == sessionId);
        var matches = custodyIdentity is null
            ? candidates.Where(i => i.FailureReason == failureReason)
            : candidates.Where(i => i.FailureReason != null
                && (i.FailureReason.StartsWith(PendingPrefix + custodyIdentity)
                    || i.FailureReason.StartsWith(ReconciledMarker + ":" + custodyIdentity)
                    || i.FailureReason.StartsWith(ClosedPrefix + custodyIdentity)));
        return matches
            .OrderBy(i => i.CreatedAt).ThenBy(i => i.Id).Select(i => (Guid?)i.Id).FirstOrDefaultAsync(ct);
    }

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);

    public async Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct)
    {
        var pending = ResumeIntents(db);
        var tracked = db.AgentSessions.Local.FindEntry(sessionId);
        var session = await db.AgentSessions.FromSqlInterpolated(
                $"""SELECT * FROM "AgentSessions" WHERE "Id" = {sessionId} FOR UPDATE""")
            .Where(s => s.Status != SessionStatus.Stopping || s.FailureReason != DirectResumeCancellation.PendingReason)
            .Where(s => !pending.Any(i => i.SessionId == s.Id))
            .AsTracking() // Override the untracked intent subquery for the session the audit updates.
            .SingleOrDefaultAsync(ct);
        // A tracking query does not refresh an existing entity. The audit needs
        // the runner, status and generation under this transaction's lock.
        if (session is not null && tracked is not null) await tracked.ReloadAsync(ct);
        return session;
    }

    public Task<Guid?> FindPointerAgentIdAsync(string sessionKey, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId == sessionKey)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(ct);

    public Task<VerificationExecution?> FindExecutionAsync(Guid executionId, Guid sessionId, DateTime generation, CancellationToken ct) =>
        db.VerificationExecutions.AsNoTracking().SingleOrDefaultAsync(e =>
            e.Id == executionId && e.SessionId == sessionId && e.AcceptedStartedAt == generation, ct);
}
