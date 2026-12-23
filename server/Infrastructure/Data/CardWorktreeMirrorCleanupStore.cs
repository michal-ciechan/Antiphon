using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CardWorktreeMirrorCleanupStore(AppDbContext db,
    IOptions<WorkspaceAdmissionSettings>? settings = null, ILoggerFactory? loggerFactory = null)
    : ICardWorktreeMirrorCleanupStore
{
    public Task<CardWorktreeCleanupEndpoint> GetEndpointAsync(Guid endpointId, CancellationToken ct) =>
        db.CardWorktreeCleanupEndpoints.Include(e => e.Target).ThenInclude(t => t.Cleanup)
            .Include(e => e.MirrorBinding).SingleAsync(e => e.Id == endpointId, ct);

    public Task<bool?> FindPreviewAsync(Guid run, CancellationToken ct) =>
        db.WorktreeResidueRuns.AsNoTracking()
            .Where(r => r.Id == run).Select(r => (bool?)r.Preview).SingleOrDefaultAsync(ct);

    public Task<AgentTask> GetTaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == id, ct);

    public Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);

    public Task<Card> LockCardAsync(Guid id, CancellationToken ct) =>
        db.Cards.FromSqlInterpolated($"""SELECT * FROM "Cards" WHERE "Id" = {id} FOR UPDATE""").AsNoTracking().SingleAsync(ct);

    public Task<CardWorktreeCleanupEndpoint> LockEndpointAsync(Guid id, CancellationToken ct) =>
        db.CardWorktreeCleanupEndpoints.FromSqlInterpolated($"""SELECT * FROM "CardWorktreeCleanupEndpoints" WHERE "Id" = {id} FOR UPDATE""").AsNoTracking().SingleAsync(ct);

    public Task<AgentTask> LockTaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.FromSqlInterpolated($"""SELECT * FROM "AgentTasks" WHERE "Id" = {id} FOR UPDATE""").AsNoTracking().SingleAsync(ct);

    public Task ReloadEndpointAsync(CardWorktreeCleanupEndpoint endpoint, CancellationToken ct) =>
        db.Entry(endpoint).ReloadAsync(ct);

    // Session ownership survives transaction boundaries and ends on disconnect.
    // A previous sender may already have saved a receipt or backoff and released
    // the lock while this caller was between intent and dispatch.
    public async Task<IAsyncDisposable?> TryClaimSendAsync(CardWorktreeCleanupEndpoint endpoint, CancellationToken ct)
    {
        var key = $"card-mirror-send:{endpoint.Id:N}";
        await db.Database.OpenConnectionAsync(ct);
        SendClaim? claim = null;
        var current = false;
        try
        {
            var acquired = await db.Database.SqlQueryRaw<bool>(
                "SELECT pg_try_advisory_lock(hashtextextended({0}, 0)) AS \"Value\"", key).ToListAsync(ct);
            if (!acquired.Single()) return null;
            claim = new SendClaim(db, key);
            var revision = endpoint.ConcurrencyToken;
            await ReloadEndpointAsync(endpoint, ct);
            current = db.Entry(endpoint).State != EntityState.Detached && endpoint.ConcurrencyToken == revision;
            return current ? claim : null;
        }
        finally
        {
            if (claim is null) await db.Database.CloseConnectionAsync();
            else if (!current) await claim.DisposeAsync();
        }
    }

    private sealed class SendClaim(AppDbContext db, string key) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_unlock(hashtextextended({key}, 0))", CancellationToken.None);
            }
            finally { await db.Database.CloseConnectionAsync(); }
        }
    }

    public Task<TaskWorktreeMirrorBinding> GetBindingAsync(Guid id, CancellationToken ct) =>
        db.TaskWorktreeMirrorBindings.AsNoTracking().SingleAsync(b => b.Id == id, ct);

    public Task<Card> GetCardAsync(Guid id, CancellationToken ct) =>
        db.Cards.AsNoTracking().SingleAsync(c => c.Id == id, ct);

    public Task<Guid> LatestDoneRevisionIdAsync(Guid cardId, CancellationToken ct) =>
        db.CardRevisions.AsNoTracking().Where(r => r.CardId == cardId && r.ToStatus == CardStatus.Done && r.FromStatus != CardStatus.Done)
            .OrderByDescending(r => r.RevisionNumber).Select(r => r.Id).FirstOrDefaultAsync(ct);

    public Task<bool> HasPendingLandRequestAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskLandRequests.AnyAsync(r => r.TaskId == taskId && r.IsPending, ct);

    public Task<bool> HasActiveLandingAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskLandings.AnyAsync(r => r.TaskId == taskId && r.Active, ct);

    public Task<bool> HasConfirmedPublicationAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskLandings.AsNoTracking().AnyAsync(r => r.Id == id
                && r.RemoteConfirmedAt != null && (r.Publication == LandPublicationOutcome.Landed || r.Publication == LandPublicationOutcome.AlreadyPresent), ct);

    public Task<List<WorkspaceUseReservation>> ListActiveReservationsAsync(CancellationToken ct) =>
        db.WorkspaceUseReservations.AsNoTracking().Where(r => r.Active).ToListAsync(ct);

    public Task<List<AgentTaskLanding>> ListActiveLandingsAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskLandings.AsNoTracking().Where(o => o.TaskId == taskId && o.Active).ToListAsync(ct);

    public void AddReservation(WorkspaceUseReservation reservation) =>
        db.WorkspaceUseReservations.Add(reservation);

    public async Task<IReadOnlyList<string>> ListArtifactRootPathsAsync(Guid cleanupId, CancellationToken ct)
    {
        var roots = await db.CardWorktreeCleanupEndpoints.AsNoTracking()
            .Where(e => e.Target.CleanupId == cleanupId).Select(e => e.WorktreePath).ToListAsync(ct);
        roots.AddRange(await db.CardWorktreeCleanupTargets.AsNoTracking()
            .Where(t => t.CleanupId == cleanupId).Select(t => t.WorktreePath).ToListAsync(ct));
        return roots;
    }

    public ICardWorktreeMirrorAdmissionLock MeasureAdmissionLock() =>
        new MeasuredLock(db, new WorkspaceReservationJournal.AdmissionLock(settings,
            loggerFactory?.CreateLogger("Antiphon.Server.Application.Services.WorkspaceUseAdmission")));

    private sealed class MeasuredLock(AppDbContext db, WorkspaceReservationJournal.AdmissionLock admissionLock)
        : ICardWorktreeMirrorAdmissionLock
    {
        public Task AcquireAsync(CancellationToken ct) => admissionLock.AcquireAsync(db, ct);
        public void Released() => admissionLock.Released();
        public void Dispose() => admissionLock.Dispose();
    }
}
