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
    public IUnitOfWork UnitOfWork => new EfUnitOfWork(db);

    private const string PendingPrefix = RunnerSlotIntentMarkers.Pending;
    private const string PendingCustodyReleasePrefix = RunnerSlotIntentMarkers.PendingCustodyRelease;
    private const string ReconciledMarker = RunnerSlotIntentMarkers.Reconciled;
    private const string ClosedPrefix = RunnerSlotIntentMarkers.Closed;

    /// <summary>Pending runner slot release intents, untracked; also the attention feed's stop-stuck inventory.</summary>
    internal static IQueryable<AgentIncident> PendingIntents(AppDbContext db) =>
        db.AgentIncidents.AsNoTracking()
            .Where(i => i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent
                && i.FailureReason != null && i.FailureReason.StartsWith(PendingPrefix));

    public Task<Dictionary<Guid, SeatDesktopRow>> LoadDesktopAsync(Guid[] sessionIds, CancellationToken ct) =>
        SeatDesktopJoin.LoadAsync(db, sessionIds, ct);

    public Task<List<RunnerSlotPendingIntent>> ListPendingAsync(bool localCustodyOnly, CancellationToken ct)
    {
        var query = PendingIntents(db);
        if (localCustodyOnly)
        {
            const string local = PendingCustodyReleasePrefix + PhoneHomeProtocol.LocalRunnerId + ":";
            const string stop = RunnerSlotIntentMarkers.KillGeneration + PhoneHomeProtocol.LocalRunnerId + ":";
            query = query.Where(incident => incident.FailureReason!.StartsWith(local)
                    && !incident.FailureReason.Substring(local.Length).Contains(":")
                || incident.FailureReason!.StartsWith(stop)
                    && !incident.FailureReason.Substring(stop.Length).Contains(":"));
        }
        return query
            .OrderBy(incident => incident.CreatedAt)
            .Select(incident => new RunnerSlotPendingIntent(incident.Id, incident.SessionId, incident.FailureReason, incident.Message, incident.CreatedAt))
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
            query = query.Where(i => i.FailureReason == direct || i.FailureReason == orphan
                || (i.FailureReason!.StartsWith(kill) && !i.FailureReason.Substring(kill.Length).Contains(":"))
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

    public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task RecordEndProofAsync(Guid sessionId, DateTime generation, string proof, string[] keep, CancellationToken ct)
    {
        var room = SessionEndProof.MaxLength - proof.Length - 1;
        return db.AgentSessions
            .Where(s => s.Id == sessionId && s.StartedAt == generation
                && s.RunnerId != null && s.RunnerId != ""
                && (s.Status == SessionStatus.Stopped || s.Status == SessionStatus.Failed)
                && (s.FailureReason == null || !s.FailureReason.EndsWith(proof) && !keep.Contains(s.FailureReason)))
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.FailureReason, s =>
                s.FailureReason == null ? proof : s.FailureReason.Substring(0, room) + " " + proof), ct);
    }

    public Task StopReleasedAsync(Guid sessionId, DateTime requestedAt, string reason, DateTime now, CancellationToken ct) =>
        db.AgentSessions
            .Where(s => s.Id == sessionId && s.StartedAt <= requestedAt && (s.Status == SessionStatus.Created
                || s.Status == SessionStatus.Starting || s.Status == SessionStatus.Running || s.Status == SessionStatus.Stopping))
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.Status, SessionStatus.Stopped)
                .SetProperty(s => s.TerminationSource, s => s.TerminationSource == SessionTerminationSource.Unknown
                    ? SessionTerminationSource.OperatorRequest : s.TerminationSource)
                .SetProperty(s => s.EndedAt, now).SetProperty(s => s.LastSeenAt, now).SetProperty(s => s.FailureReason, reason), ct);

    public async Task CloseStoppingAsync(Guid sessionId, DateTime generation, DateTime now, string proof, CancellationToken ct)
    {
        var changed = await db.AgentSessions
            .Where(s => s.Id == sessionId && s.StartedAt == generation && s.RunnerId != null && s.RunnerId != ""
                && s.Status == SessionStatus.Stopping
                && (proof == SessionEndProof.Operator || s.FailureReason != DirectResumeCancellation.PendingReason))
            .ExecuteUpdateAsync(set => set
                .SetProperty(s => s.Status, SessionStatus.Stopped)
                .SetProperty(s => s.EndedAt, now)
                .SetProperty(s => s.LastSeenAt, now)
                .SetProperty(s => s.FailureReason, proof), ct);
        if (changed == 1)
            await db.Cards.Where(c => c.OwnerSessionId == sessionId && db.AgentSessions.Any(s => s.Id == sessionId && s.CardId == c.Id))
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.OwnerSessionId, (Guid?)null)
                    .SetProperty(c => c.ConcurrencyToken, Guid.NewGuid()).SetProperty(c => c.UpdatedAt, now), ct);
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
