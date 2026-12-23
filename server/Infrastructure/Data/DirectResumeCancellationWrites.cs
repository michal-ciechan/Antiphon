using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>Both cancellation writers and the sweep use the session row as their serialization point.</summary>
internal static class DirectResumeCancellationWrites
{
    private static IQueryable<AgentSession> Generation(AppDbContext db, ResumeFence fence) =>
        db.AgentSessions.Where(s => s.Id == fence.SessionId && s.CardId == fence.CardId
            && s.StartedAt == fence.Generation && s.RunnerId == fence.RunnerId && s.RunnerStoreId == fence.StoreId);

    internal static async Task<bool> RecordAsync(
        AppDbContext db, ResumeFence fence, SessionTerminationSource source, CancellationToken ct)
    {
        await using var transaction = db.Database.CurrentTransaction is null && System.Transactions.Transaction.Current is null
            ? await db.Database.BeginTransactionAsync(ct) : null;
        var changed = await Generation(db, fence).Where(s => s.Status == SessionStatus.Starting)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, SessionStatus.Stopping)
                .SetProperty(s => s.LastSeenAt, fence.CreatedAt)
                .SetProperty(s => s.FailureReason, DirectResumeCancellation.PendingReason)
                .SetProperty(s => s.TerminationSource, s => s.TerminationSource == SessionTerminationSource.Unknown
                    ? source : s.TerminationSource), ct);
        if (changed != 1) return false;
        if (fence.CardId.HasValue) await InsertIntentAsync(db, fence, ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return true;
    }

    // Do not SaveChanges here. The interrupted launch may have other uncommitted tracked edits.
    private static Task InsertIntentAsync(AppDbContext db, ResumeFence fence, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AgentIncidents" ("Id", "SessionId", "Kind", "Severity", "Message", "FailureReason", "CreatedAt")
            VALUES ({fence.IntentId}, {fence.SessionId}, {(int)AgentIncidentKind.RunnerSlotReleaseIntent},
                    {(int)AlertSeverity.Warning}, 'Canceled remote launch awaiting a generation fence.',
                    {fence.RetryMarker}, {fence.CreatedAt})
            """, ct);

    internal static async Task<ResumeFence?> InitializeLegacyAsync(
        AppDbContext db, AgentSession session, DateTime now, CancellationToken ct)
    {
        var fence = ResumeFence.For(session, null, session.LastSeenAt < now ? session.LastSeenAt : now);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var current = await db.AgentSessions.FromSqlInterpolated(
            $"""SELECT * FROM "AgentSessions" WHERE "Id" = {session.Id} FOR UPDATE""")
            .AsNoTracking().SingleOrDefaultAsync(ct);
        if (current is null || !fence.Matches(current) || !DirectResumeCancellation.IsPending(current)
            || await RunnerSlotStore.ResumeIntents(db).AnyAsync(i => i.SessionId == session.Id, ct)
            // A successor left by an obsolete retry close cannot be a pre-upgrade launch.
            || await db.AgentIncidents.AnyAsync(i => i.SessionId == session.Id
                && i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent
                && i.FailureReason!.StartsWith(RunnerSlotIntentMarkers.ClosedResumeFence), ct))
            return null;
        await InsertIntentAsync(db, fence, ct);
        await transaction.CommitAsync(ct);
        return fence;
    }

    internal static async Task<bool> SettleAsync(
        AppDbContext db, ResumeFence fence, bool confirmed, DateTime now, CancellationToken ct)
    {
        if (!confirmed && now < fence.Deadline) return false;

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var changed = await Generation(db, fence)
            .Where(s => s.Status == SessionStatus.Stopping && s.FailureReason == DirectResumeCancellation.PendingReason)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, confirmed ? SessionStatus.Stopped : SessionStatus.Failed)
                .SetProperty(s => s.EndedAt, now)
                .SetProperty(s => s.LastSeenAt, now)
                .SetProperty(s => s.FailureReason, confirmed ? null : DirectResumeCancellation.RecoveryReason), ct);
        if (changed != 1) return false;

        if (fence.CardId is Guid card)
        {
            var marker = confirmed ? RunnerSlotIntentMarkers.Reconciled + ": " + fence.RetryMarker : fence.RecoveryMarker;
            if (await RunnerSlotStore.ResumeIntents(db)
                .Where(i => i.Id == fence.IntentId && i.SessionId == fence.SessionId
                    && i.CreatedAt == fence.CreatedAt && i.FailureReason == fence.RetryMarker)
                .ExecuteUpdateAsync(u => u.SetProperty(i => i.FailureReason, marker), ct) != 1)
                return false;
            await db.Cards.Where(c => c.Id == card && c.OwnerSessionId == fence.SessionId)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(c => c.OwnerSessionId, (Guid?)null)
                    .SetProperty(c => c.ConcurrencyToken, Guid.NewGuid())
                    .SetProperty(c => c.UpdatedAt, now), ct);
            if (!confirmed && !await ExchangeAsync(db, fence, now, ct)) return false;
        }

        await transaction.CommitAsync(ct);
        return true;
    }

    private static async Task<bool> ExchangeAsync(AppDbContext db, ResumeFence fence, DateTime now, CancellationToken ct)
    {
        using var admission = new WorkspaceReservationJournal.AdmissionLock(null, null);
        await admission.AcquireAsync(db, ct);
        var launches = db.WorkspaceUseReservations.Where(r => r.Active && r.Kind == WorkspaceReservationKind.Launch
            && r.SessionId == fence.SessionId && r.TaskId == null && r.RetirementId == null);
        var admitted = await launches.AsNoTracking().ToListAsync(ct);
        var selected = fence.ReservationId is Guid id
            ? admitted.SingleOrDefault(r => r.Id == id) : admitted.FirstOrDefault();
        if (fence.ReservationId.HasValue && selected is null) return false;

        string path;
        if (selected is null)
        {
            var cwd = await db.AgentSessions.Where(s => s.Id == fence.SessionId).Select(s => s.Cwd).SingleAsync(ct);
            path = WorkspaceReservationKey.NormalizePath(cwd);
        }
        else
        {
            path = selected.CanonicalPath;
            var matching = admitted.Where(r => r.CanonicalPath == path && r.SourceFullRef == selected.SourceFullRef
                && r.CommonDirectory == selected.CommonDirectory).Select(r => r.Id).ToArray();
            if (fence.ReservationId is null && matching.Length != admitted.Count)
            {
                db.GetService<ILoggerFactory>().CreateLogger<SessionReconciliationStore>().LogWarning(
                    "Resume intent {IntentId} for session {SessionId} has conflicting admission IDs {Reservations}",
                    fence.IntentId, fence.SessionId, string.Join(", ", admitted.Select(r => r.Id)));
                return false;
            }
            await launches.Where(r => matching.Contains(r.Id)).ExecuteUpdateAsync(u => u
                .SetProperty(r => r.Active, false).SetProperty(r => r.ReleasedAt, now), ct);
        }
        if (string.IsNullOrWhiteSpace(path)) return false;

        // A cwd-only key blocks other refs too. Only an operator close can release this id.
        db.WorkspaceUseReservations.Add(new WorkspaceUseReservation
        {
            Id = fence.IntentId, Kind = WorkspaceReservationKind.HistoricalFence,
            CanonicalPath = path, CommonDirectory = path, SourceFullRef = "", CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);
        return true;
    }
}
