using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Routing half of the alert pipeline: fans a persisted alert into the per-sink throttle for every
/// catalog channel whose <c>AlertMinSeverity</c> admits it. Actual sending happens in
/// <see cref="AlertDigestFlusher"/> when a sink's hard window elapses.
/// </summary>
public sealed class ChannelAlertRouter : IAlertRouter
{
    private readonly IChannelAlertStore _store;
    private readonly AlertThrottle _throttle;
    private readonly AlertsSettings _settings;
    private readonly ILogger<ChannelAlertRouter> _logger;

    public ChannelAlertRouter(
        IChannelAlertStore store,
        AlertThrottle throttle,
        IOptions<AlertsSettings> settings,
        ILogger<ChannelAlertRouter> logger)
    {
        _store = store;
        _throttle = throttle;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task RouteAsync(Guid alertId, CancellationToken ct) =>
        _ = await TryRouteAsync(alertId, ct);

    // Warning and Error still complete immediately when there's no matching destination.
    // Otherwise the flusher alone enqueues from the ledger and releases it with the stamp.
    public async Task<bool> TryAcceptDiskAlertAsync(Guid alertId, AlertSeverity severity, CancellationToken ct) =>
        (await _store.ListEligibleSinksAsync(severity, ct)).Length == 0;

    public async Task<bool> TryRouteAsync(Guid alertId, CancellationToken ct)
    {
        if (!_settings.RoutingEnabled)
            return true;

        try
        {
            var alert = await _store.FindAlertAsync(alertId, ct);
            if (alert is null)
                return false;

            var sinks = await _store.ListEligibleSinksAsync(alert.Severity, ct);

            // The flusher reads these alerts from the persisted rows. Keeping
            // a single enqueue owner avoids racing replay against live intake.
            if (WorkspaceDiskPressure.IsRecoverableCriticalAlert(alert.Severity, alert.Source, alert.DedupKey))
                return true;
            foreach (var sinkId in sinks)
                _throttle.Enqueue(sinkId, alert);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Alert routing failed for {AlertId}", alertId);
            return false;
        }
    }
}

/// <summary>
/// Sending half: drains due sinks from the throttle on a short tick and delivers ONE grouped
/// digest per sink through the existing messaging outbound path (producer -> channels.outbound ->
/// gateway -> provider adapter). Marks exemplar alerts routed with their suppressed counts.
/// </summary>
public sealed class AlertDigestFlusher
{
    private static readonly Dictionary<AlertSeverity, string> SeverityEmoji = new()
    {
        [AlertSeverity.Critical] = "\U0001F534", // red circle
        [AlertSeverity.Error] = "\U0001F7E0",    // orange circle
        [AlertSeverity.Warning] = "\U0001F7E1",  // yellow circle
        [AlertSeverity.Info] = "\U0001F535",     // blue circle
    };

    private readonly IChannelAlertStore _store;
    private readonly AlertThrottle _throttle;
    private readonly IAntiphonMessagingProducer _producer;
    private readonly ChannelOutboundService? _outbound;
    private readonly AlertsSettings _settings;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AlertDigestFlusher> _logger;

    public AlertDigestFlusher(
        IChannelAlertStore store,
        AlertThrottle throttle,
        IAntiphonMessagingProducer producer,
        IOptions<AlertsSettings> settings,
        TimeProvider timeProvider,
        ILogger<AlertDigestFlusher> logger,
        ChannelOutboundService? outbound = null)
    {
        _store = store;
        _throttle = throttle;
        _producer = producer;
        _outbound = outbound;
        _settings = settings.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<int> FlushDueAsync(CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var recovered = await EnqueuePersistedDiskAlertsAsync(now, ct);
        var window = TimeSpan.FromMinutes(_settings.MinMinutesBetweenSends);
        var due = _throttle.DueSinks(now, window, _settings.CriticalBypassWindow);

        var sent = 0;
        foreach (var sinkId in due)
        {
            ct.ThrowIfCancellationRequested();
            var groups = _throttle.Reserve(sinkId, now, window, _settings.CriticalBypassWindow);
            if (groups is null)
                continue;
            var delivered = false;
            var disabled = false;
            try
            {
                var sink = await _store.FindSinkAsync(sinkId, ct);
                if (sink?.AlertMinSeverity is null)
                {
                    disabled = true;
                    continue;
                }
                var reply = new ChannelReply
                    {
                        Channel = sink.Provider,
                        ConversationId = sink.ExternalId,
                        Text = Format(groups),
                    };
                if (_outbound is null)
                    await _producer.SendAsync(reply, ct);
                else
                    await _outbound.SendAsync(reply, ChannelOutboundOrigin.Control, source: null, ct);
                delivered = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Alert digest delivery to sink {SinkId} failed", sinkId);
                continue;
            }
            finally
            {
                _throttle.Settle(sinkId, _timeProvider.GetUtcNow().UtcDateTime, delivered, disabled);
            }

            sent++;

            foreach (var group in groups)
                await _store.StampExemplarAsync(group.ExemplarAlertId, group.Count - 1,
                    group.Recoverable ? null : now, ct);
        }

        var accepted = recovered.SelectMany(batch => _throttle.AcceptedByEverySink(batch.Sinks, batch.Alerts)).ToArray();
        if (accepted.Length != 0)
        {
            // A crash after broker acceptance but before this transaction commits can
            // replay the same IDs. The broker and PostgreSQL do not share a transaction.
            await _store.StampRecoveredAsync(accepted, now, ct);
            _throttle.ForgetAccepted(accepted);
        }
        return sent;
    }

    private async Task<List<(Guid[] Alerts, Guid[] Sinks)>> EnqueuePersistedDiskAlertsAsync(DateTime now, CancellationToken ct)
    {
        if (!_settings.RoutingEnabled)
            return [];
        var cut = now.AddDays(-_settings.AlertRetentionDays);
        var pending = await _store.ListPendingDiskAlertsAsync(
            cut, WorkspaceDiskPressure.AlertSource, WorkspaceDiskPressure.AlertKeyPrefix, ct);
        var batches = new List<(Guid[], Guid[])>();
        foreach (var group in pending.GroupBy(alert => alert.Severity))
        {
            var sinks = await _store.ListEligibleSinksAsync(group.Key, ct);
            if (sinks.Length == 0)
                continue;
            foreach (var alert in group)
            foreach (var sink in sinks)
                _throttle.Enqueue(sink, alert, recoverable: true);
            batches.Add((group.Select(alert => alert.Id).ToArray(), sinks));
        }
        return batches;
    }

    private static string Format(IReadOnlyList<AlertThrottle.PendingGroup> groups)
    {
        var lines = new List<string> { "Antiphon alerts:" };
        foreach (var group in groups)
        {
            var emoji = SeverityEmoji.GetValueOrDefault(group.Severity, "⚪");
            var count = group.Count > 1 ? $" ×{group.Count}" : "";
            var detail = string.IsNullOrWhiteSpace(group.Detail)
                ? ""
                : $" — {Truncate(group.Detail!, 200)}";
            lines.Add($"{emoji} [{group.Source}] {group.Title}{count}{detail}");
        }

        return string.Join("\n", lines);
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..(max - 1)] + "…";
}
