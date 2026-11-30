using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

public sealed class AlertService : IAlertService
{
    private readonly AppDbContext _db;
    private readonly IEventBus _eventBus;
    private readonly IAlertRouter _router;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AlertService> _logger;

    public AlertService(
        AppDbContext db,
        IEventBus eventBus,
        IAlertRouter router,
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger<AlertService> logger)
    {
        _db = db;
        _eventBus = eventBus;
        _router = router;
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task RaiseAsync(AlertRaise raise, CancellationToken ct) =>
        _ = await RaiseCoreAsync(Guid.NewGuid(), raise, retryable: false, ct);

    public Task<bool> TryRaiseAsync(Guid id, AlertRaise raise, CancellationToken ct) =>
        RaiseCoreAsync(id, raise, retryable: true, ct);

    private async Task<bool> RaiseCoreAsync(Guid id, AlertRaise raise, bool retryable, CancellationToken ct)
    {
        var alert = CreateAlert(raise, id);
        try
        {
            if (!retryable || !await _db.Alerts.AsNoTracking().AnyAsync(row => row.Id == id, ct))
            {
                _db.Alerts.Add(alert);
                await _db.SaveChangesAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
            Forget(alert);
            throw;
        }
        catch (Exception ex)
        {
            if (!await PersistOutOfBandAsync(alert, ex, retryable, ct))
                return false;
        }

        await PublishAsync(alert, ct, route: false);

        try { return await _router.TryRouteAsync(alert.Id, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Alert routing intake failed for {AlertId}", alert.Id);
            return false;
        }
    }

    internal async Task<bool> TryRaiseAdmissionAsync(
        AlertRaise raise, Guid alertId, AdmissionQueueEntry? entry, CancellationToken ct)
    {
        var alert = CreateAlert(raise, alertId);
        if (entry is null)
        {
            // The same full-pass episode retries with the same id after an ambiguous save.
            if (await _db.Alerts.AnyAsync(a => a.Id == alertId, ct))
                return true;
            _db.Alerts.Add(alert);
            await _db.SaveChangesAsync(ct);
        }
        else
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var inserted = await _db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "AgentTaskAdmissionAlerts" AS marker ("TaskId", "Kind", "EntryId", "EnteredAt", "Attempt")
                SELECT "Id", {entry.Kind}, {entry.Id}, {entry.EnteredAt}, {entry.Attempt}
                FROM "AgentTasks"
                WHERE "Id" = {entry.TaskId} AND "Status" = {(int)AgentTaskStatus.Queued}
                    AND "ConcurrencyToken" = {entry.Revision}
                ON CONFLICT ("TaskId", "Kind") DO UPDATE SET
                    "EntryId" = EXCLUDED."EntryId", "EnteredAt" = EXCLUDED."EnteredAt", "Attempt" = EXCLUDED."Attempt"
                WHERE (marker."Attempt", marker."EnteredAt", marker."EntryId")
                    < (EXCLUDED."Attempt", EXCLUDED."EnteredAt", EXCLUDED."EntryId")
                """, ct);
            if (inserted == 0)
                return true;

            // The upsert owns the marker for this entry until commit. Pruning skips that
            // lock. If pruning won first, this fresh read rejects the upsert's stale snapshot.
            var stillQueued = await _db.AgentTasks.AnyAsync(t => t.Id == entry.TaskId
                && t.Status == AgentTaskStatus.Queued && t.ConcurrencyToken == entry.Revision, ct);
            if (!stillQueued)
                return true;

            _db.Alerts.Add(alert);
            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        // Both rows have committed; a routing or publish timeout does not revoke acceptance.
        try { await PublishAsync(alert, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        return true;
    }

    private Alert CreateAlert(AlertRaise raise, Guid id)
    {
        // Clipped BEFORE the write, not caught after it (CARD-0205). A detail too long for its
        // column used to fail the insert outright, and because the catch below only logs, the alert
        // simply never existed — for four days the pty-host census detector that was supposed to
        // catch CARD-0204's leak fired correctly every sweep and left no row anywhere. A clipped
        // report still names the problem; a rejected one names nothing.
        return new Alert
        {
            Id = id,
            Severity = raise.Severity,
            Source = ColumnText.Clip(raise.Source, Alert.SourceMaxLength),
            AgentId = raise.AgentId,
            SessionId = raise.SessionId,
            Title = ColumnText.Clip(raise.Title, Alert.TitleMaxLength),
            Detail = ColumnText.ClipOrNull(raise.Detail, Alert.DetailMaxLength),
            DedupKey = ColumnText.Clip(
                raise.DedupKey ?? $"{raise.Source}:{raise.Title}", Alert.DedupKeyMaxLength),
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime,
        };

    }

    private async Task PublishAsync(Alert alert, CancellationToken ct, bool route = true)
    {
        try
        {
            await _eventBus.PublishToAllAsync(
                "AlertRaised",
                new
                {
                    id = alert.Id,
                    severity = alert.Severity.ToString(),
                    source = alert.Source,
                    title = alert.Title,
                    detail = alert.Detail,
                    agentId = alert.AgentId,
                    createdAt = alert.CreatedAt,
                },
                ct);

            if (route)
                await _router.RouteAsync(alert.Id, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The alert pipeline must never take down its caller.
            _logger.LogWarning(ex, "Alert raise failed ({Source}: {Title})", alert.Source, alert.Title);
        }
    }

    /// <summary>
    /// Last resort when the caller's own <see cref="AppDbContext"/> refuses the save.
    ///
    /// <para>This exists because the context is SHARED: it is the caller's scoped instance, holding
    /// whatever else that caller has staged. In CARD-0205 the reconciler's orphan alert overflowed
    /// its column and stayed <c>Added</c> in the change tracker — EF does not evict a failed insert
    /// — so the very next raise in the same sweep, the pty-host census alert whose own detail was
    /// 617 perfectly legal characters, was re-submitted alongside the poison row and died with it.
    /// The detector's alert was never the oversized one; it was standing next to it.</para>
    ///
    /// <para>So: drop our row from the shared tracker (which also unblocks every later save in that
    /// scope), then try once more on a context of our own, where nobody else's pending work can
    /// take us down. Returns whether the alert is now persisted.</para>
    /// </summary>
    private async Task<bool> PersistOutOfBandAsync(Alert alert, Exception cause, bool retryable, CancellationToken ct)
    {
        Forget(alert);

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (retryable && await db.Alerts.AsNoTracking().AnyAsync(row => row.Id == alert.Id, ct))
                return true;
            db.Alerts.Add(alert);
            await db.SaveChangesAsync(ct);
            db.Entry(alert).State = EntityState.Detached;

            _logger.LogWarning(
                cause,
                "Alert raise could not use the caller's DbContext ({Source}: {Title}); it was saved "
                + "on a context of its own instead. Something else staged on that context is failing "
                + "to save.",
                alert.Source, alert.Title);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Alert raise failed ({Source}: {Title})", alert.Source, alert.Title);
            return false;
        }
    }

    /// <summary>
    /// Untracks our alert. A failed <c>SaveChangesAsync</c> leaves the entity <c>Added</c>, so
    /// leaving it there makes every subsequent save on this shared context retry — and re-fail on —
    /// a row its caller knows nothing about.
    /// </summary>
    private void Forget(Alert alert)
    {
        try
        {
            _db.Entry(alert).State = EntityState.Detached;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not detach the failed alert from the caller's DbContext");
        }
    }
}

internal sealed record AdmissionQueueEntry(Guid TaskId, Guid Revision, string Kind, Guid Id, DateTime EnteredAt, int Attempt);

/// <summary>Slice-4 placeholder: alerts persist + SignalR only. Slice 5 replaces with channel routing.</summary>
public sealed class NullAlertRouter : IAlertRouter
{
    public Task RouteAsync(Guid alertId, CancellationToken ct) => Task.CompletedTask;
}
