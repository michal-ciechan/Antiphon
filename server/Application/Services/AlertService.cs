using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

public sealed class AlertService : IAlertService
{
    private readonly IAlertStore _store;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IEventBus _eventBus;
    private readonly IAlertRouter _router;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AlertService> _logger;

    public AlertService(
        IAlertStore store,
        IUnitOfWork unitOfWork,
        IEventBus eventBus,
        IAlertRouter router,
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger<AlertService> logger)
    {
        _store = store;
        _unitOfWork = unitOfWork;
        _eventBus = eventBus;
        _router = router;
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task RaiseAsync(AlertRaise raise, CancellationToken ct) =>
        _ = await RaiseCoreAsync(CreateAlert(raise, Guid.NewGuid()), retryable: false, publishExisting: true, ct);

    public Task<bool> TryRaiseAsync(Guid id, AlertRaise raise, CancellationToken ct) =>
        RaiseCoreAsync(CreateAlert(raise, id), retryable: true, publishExisting: true, ct);

    internal Task<bool> TryRaiseDiskAlertAsync(Alert alert, CancellationToken ct) =>
        RaiseCoreAsync(alert, retryable: true, publishExisting: false, ct);

    private async Task<bool> RaiseCoreAsync(Alert alert, bool retryable, bool publishExisting, CancellationToken ct)
    {
        bool inserted;
        try
        {
            inserted = !retryable || !await _store.ExistsAsync(alert.Id, ct);
            if (inserted)
            {
                _store.Add(alert);
                await _unitOfWork.SaveAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
            Forget(alert);
            throw;
        }
        catch (Exception ex)
        {
            var recovered = await PersistOutOfBandAsync(alert, ex, retryable, ct);
            if (!recovered.Persisted)
                return false;
            inserted = recovered.Inserted;
        }

        if (inserted || publishExisting)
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
            if (await _store.ExistsAsync(alertId, ct))
                return true;
            _store.Add(alert);
            await _unitOfWork.SaveAsync(ct);
        }
        else
        {
            await using var transaction = await _unitOfWork.BeginAsync(ct, IsolationLevel.ReadCommitted, joinExisting: false);
            var inserted = await _store.TryAdvanceAdmissionAsync(entry, ct);
            if (inserted == 0)
                return true;

            // The upsert owns the marker for this entry until commit. Pruning skips that
            // lock. If pruning won first, this fresh read rejects the upsert's stale snapshot.
            var stillQueued = await _store.IsQueuedRevisionAsync(entry.TaskId, entry.Revision, ct);
            if (!stillQueued)
                return true;

            _store.Add(alert);
            await _unitOfWork.SaveAsync(ct);
            await transaction.CommitAsync(ct);
        }

        // Both rows have committed; a routing or publish timeout does not revoke acceptance.
        try { await PublishAsync(alert, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        return true;
    }

    private Alert CreateAlert(AlertRaise raise, Guid id) =>
        CreateAlert(raise, id, _timeProvider.GetUtcNow().UtcDateTime);

    internal static Alert CreateAlert(AlertRaise raise, Guid id, DateTime createdAt)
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
            CreatedAt = createdAt,
        };

    }

    internal Task PublishPersistedAsync(Alert alert, CancellationToken ct) => PublishAsync(alert, ct, route: false);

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
    /// Last resort when the caller's own unit of work refuses the save.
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
    private async Task<(bool Persisted, bool Inserted)> PersistOutOfBandAsync(
        Alert alert, Exception cause, bool retryable, CancellationToken ct)
    {
        Forget(alert);

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IAlertStore>();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            if (retryable && await store.ExistsAsync(alert.Id, ct))
                return (true, false);
            store.Add(alert);
            await unitOfWork.SaveAsync(ct);
            store.Detach(alert);

            _logger.LogWarning(
                cause,
                "Alert raise could not use the caller's DbContext ({Source}: {Title}); it was saved "
                + "on a context of its own instead. Something else staged on that context is failing "
                + "to save.",
                alert.Source, alert.Title);
            return (true, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Alert raise failed ({Source}: {Title})", alert.Source, alert.Title);
            return (false, false);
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
            _store.Detach(alert);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not detach the failed alert from the caller's DbContext");
        }
    }
}

/// <summary>Slice-4 placeholder: alerts persist + SignalR only. Slice 5 replaces with channel routing.</summary>
public sealed class NullAlertRouter : IAlertRouter
{
    public Task RouteAsync(Guid alertId, CancellationToken ct) => Task.CompletedTask;
}
