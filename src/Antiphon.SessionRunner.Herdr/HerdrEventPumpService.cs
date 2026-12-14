using System.Text.Json;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.SessionRunner;

/// <summary>
/// CARD-0162: long-lived herdr <c>events.subscribe</c> pump. Every event is a verification
/// TRIGGER, never evidence — herdr 0.8.2 REPLAYS historical <c>pane_closed</c> to every new subscriber
/// (measured E5). GitHub #250: herdr 0.9 does not (subscriptions start live), so each stream subscribes
/// first and runs its baseline sweep once herdr acknowledges, which is correct on both. An
/// <c>events_lost</c> end (0.9.2) resubscribes and sweeps again at once. Registered always; inert unless
/// <see cref="HerdrSettings.Enabled"/>.
/// </summary>
internal sealed class HerdrEventPumpService : BackgroundService
{
    private readonly IHerdrRunnerHost _runtime;
    private readonly HerdrClient _client;
    private readonly HerdrSettings _settings;
    private readonly ILogger<HerdrEventPumpService> _logger;
    private readonly TimeProvider _clock;
    internal Func<Task>? TimerFinalizing { get; set; }

    private readonly TaskCompletionSource _firstBaselineSwept = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Test seam: completes once the first stream's baseline sweep has run. GitHub #250: the sweep runs after herdr
    /// acknowledges the subscription, so a subscription herdr has recorded no longer implies the sweep is done.
    /// </summary>
    internal Task FirstBaselineSwept => _firstBaselineSwept.Task;

    public HerdrEventPumpService(
        IHerdrRunnerHost runtime,
        HerdrClient client,
        IOptions<HerdrSettings> settings,
        ILogger<HerdrEventPumpService> logger,
        TimeProvider? timeProvider = null)
    {
        _runtime = runtime;
        _client = client;
        _settings = settings.Value;
        _logger = logger;
        _clock = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _settings.ValidateLabelFollow();
        if (!_settings.Enabled)
        {
            _logger.LogInformation("Herdr event pump idle — SessionRunner:Herdr:Enabled is false");
            return;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var stream = RunStreamLoopAsync(lifetime.Token);
        var timer = RunLabelTimerAsync(lifetime.Token);
        try { await await Task.WhenAny(stream, timer); }
        finally
        {
            await lifetime.CancelAsync();
            try { await Task.WhenAll(stream, timer); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
    }

    private async Task RunLabelTimerAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60), _clock);
            while (await timer.WaitForNextTickAsync(ct)) await _runtime.Herdr.SweepLabelsAsync(ct);
        }
        finally { if (TimerFinalizing is not null) await TimerFinalizing(); }
    }

    private async Task RunStreamLoopAsync(CancellationToken stoppingToken)
    {

        var paneChanged = NewTcs();
        void OnPaneSetChanged() =>
            Interlocked.Exchange(ref paneChanged, NewTcs()).TrySetResult();

        _runtime.PaneSetChanged += OnPaneSetChanged;
        try
        {
            var backoffSeconds = Math.Max(1, _settings.EventsReconnectMinSeconds);
            var maxBackoff = Math.Max(backoffSeconds, _settings.EventsReconnectMaxSeconds);
            var lastEndedLost = false;

            while (!stoppingToken.IsCancellationRequested)
            {
                if (_runtime.LiveHerdrPanes().Count == 0)
                {
                    _logger.LogDebug("Herdr event pump waiting — no live herdr sessions");
                    await WaitForPaneChangeOrCancelAsync(paneChanged.Task, stoppingToken);
                    paneChanged = NewTcs();
                    continue;
                }

                using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                void RecycleOnPaneChange() => streamCts.Cancel();
                _runtime.PaneSetChanged += RecycleOnPaneChange;
                var endedLost = false;
                try
                {
                    await RunOneStreamAsync(streamCts.Token);
                    backoffSeconds = Math.Max(1, _settings.EventsReconnectMinSeconds);
                }
                catch (HerdrApiException ex) when (string.Equals(ex.Code, "events_lost", StringComparison.Ordinal) && !lastEndedLost)
                {
                    // GitHub #250 (herdr 0.9.2): this reader fell behind herdr's retained history. Nothing is skipped
                    // silently: resubscribe now, and the stream's baseline sweep re-verifies every pane. A second loss in a
                    // row falls through to the backoff below.
                    _logger.LogWarning(ex, "Herdr dropped events for the runner's subscription (events_lost); resubscribing and re-verifying every pane");
                    endedLost = true;
                    backoffSeconds = Math.Max(1, _settings.EventsReconnectMinSeconds);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested
                                                         && streamCts.IsCancellationRequested)
                {
                    _logger.LogDebug("Herdr event pump recycling subscription after pane-set change");
                    backoffSeconds = Math.Max(1, _settings.EventsReconnectMinSeconds);
                }
                catch (HerdrApiException ex) when (string.Equals(ex.Code, "pane_not_found", StringComparison.Ordinal))
                {
                    _logger.LogWarning(ex, "Herdr subscribe pane_not_found — verifying set and retrying");
                    await BaselineSweepAsync(stoppingToken);
                    backoffSeconds = Math.Max(1, _settings.EventsReconnectMinSeconds);
                }
                catch (Exception ex) when (ex is HerdrBackendUnavailableException
                                           or HerdrProtocolException
                                           or HerdrApiException
                                           or IOException
                                           or OperationCanceledException)
                {
                    // GitHub #250: an API error ending the stream (a repeated events_lost, server_unavailable) reconnects
                    // like a dropped stream rather than ending the pump.
                    stoppingToken.ThrowIfCancellationRequested();
                    _logger.LogWarning(ex,
                        "Herdr event stream dropped; reconnecting in {Backoff}s", backoffSeconds);
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), _clock, stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        throw;
                    }

                    backoffSeconds = Math.Min(backoffSeconds * 2, maxBackoff);
                }
                finally
                {
                    _runtime.PaneSetChanged -= RecycleOnPaneChange;
                    lastEndedLost = endedLost;
                }
            }
        }
        finally
        {
            _runtime.PaneSetChanged -= OnPaneSetChanged;
        }
    }

    private async Task RunOneStreamAsync(CancellationToken ct)
    {
        var live = _runtime.LiveHerdrPanes();
        if (live.Count == 0)
            return;

        var subscriptions = BuildSubscriptions(live);
        var byPane = live.ToDictionary(p => p.PaneId, p => p, StringComparer.Ordinal);

        // The baseline runs once herdr acknowledges the subscription: herdr is change-only (E3), so no snapshot
        // event arrives on subscribe, and since herdr 0.9 nothing before the subscription is replayed either
        // (GitHub #250). Events from the acknowledgement on wait in the pipe and are handled after the sweep, in order,
        // so a pane ends on its latest status. Reconnect verification (§6B) is this same sweep. A pane the sweep finds
        // gone changes the pane set, which recycles this stream.
        await foreach (var evt in _client.SubscribeEventsAsync(subscriptions, ct, SweepAfterSubscribedAsync))
            await HandleEventAsync(evt, byPane, ct);

        throw new HerdrBackendUnavailableException("Herdr event stream ended without a closing event.");
    }

    private static List<HerdrSubscription> BuildSubscriptions(
        IReadOnlyList<LiveHerdrPane> live)
    {
        var subscriptions = new List<HerdrSubscription>
        {
            new(HerdrEventTypes.PaneClosedSubscribe),
            new(HerdrEventTypes.PaneExitedSubscribe),
        };
        foreach (var pane in live)
            subscriptions.Add(new HerdrSubscription(HerdrEventTypes.PaneAgentStatusChangedSubscribe, pane.PaneId));
        return subscriptions;
    }

    private async Task HandleEventAsync(
        HerdrEvent evt,
        Dictionary<string, LiveHerdrPane> byPane,
        CancellationToken ct)
    {
        if (string.Equals(evt.Name, HerdrEventTypes.PaneClosedWire, StringComparison.Ordinal)
            || string.Equals(evt.Name, HerdrEventTypes.PaneExitedWire, StringComparison.Ordinal))
        {
            var closed = JsonSerializer.Deserialize<HerdrPaneClosedEventData>(evt.Data.GetRawText());
            if (closed is null || !byPane.TryGetValue(closed.PaneId, out var tracked))
            {
                _logger.LogDebug("Ignoring herdr {Event} for untracked pane", evt.Name);
                return;
            }

            await tracked.Session.VerifyHerdrLivenessAsync(_client, ct);
            return;
        }

        if (string.Equals(evt.Name, HerdrEventTypes.PaneAgentStatusChangedWire, StringComparison.Ordinal)
            || string.Equals(evt.Name, HerdrEventTypes.PaneAgentStatusChangedWireDotted, StringComparison.Ordinal))
        {
            var status = JsonSerializer.Deserialize<HerdrPaneStatusEventData>(evt.Data.GetRawText());
            if (status is null || !byPane.TryGetValue(status.PaneId, out var tracked))
            {
                _logger.LogDebug("Ignoring herdr status event for untracked pane");
                return;
            }

            tracked.Session.ApplyHerdrAgentStatus(status.AgentStatus, DateTime.UtcNow);
            return;
        }

        _logger.LogDebug("Ignoring unhandled herdr event {Event}", evt.Name);
    }

    private async Task SweepAfterSubscribedAsync(CancellationToken ct)
    {
        await BaselineSweepAsync(ct);
        _firstBaselineSwept.TrySetResult();
    }

    internal async Task BaselineSweepAsync(CancellationToken ct)
    {
        foreach (var pane in _runtime.LiveHerdrPanes())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var info = await _client.PaneGetAsync(pane.PaneId, ct);
                if (info.AgentStatus is { } status)
                    pane.Session.ApplyHerdrAgentStatus(status, DateTime.UtcNow);
                await pane.Session.VerifyHerdrLivenessAsync(_client, ct);
                await _runtime.Herdr.ObserveLabelsAsync(pane.Session, ct);
            }
            catch (HerdrBackendUnavailableException)
            {
                return;
            }
            catch (HerdrApiException ex)
            {
                _logger.LogDebug(ex, "Baseline pane.get failed for {PaneId}", pane.PaneId);
                await pane.Session.VerifyHerdrLivenessAsync(_client, ct);
            }
        }
    }

    private static TaskCompletionSource NewTcs() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitForPaneChangeOrCancelAsync(Task paneChanged, CancellationToken ct)
    {
        var cancelTcs = NewTcs();
        await using var reg = ct.Register(() => cancelTcs.TrySetCanceled(ct));
        await Task.WhenAny(paneChanged, cancelTcs.Task);
        ct.ThrowIfCancellationRequested();
    }
}
