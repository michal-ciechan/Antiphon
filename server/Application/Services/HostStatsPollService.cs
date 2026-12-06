using System.Diagnostics;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;
using Antiphon.Server.Infrastructure.HostLoad;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Infrastructure.Agents.SessionRunner;

public sealed class HostStatsPollService : BackgroundService
{
    private readonly ISessionRunnerDirectory _directory;
    private readonly HostStatsCache _cache;
    private readonly IHostStatsAntiphonCounters _counters;
    private readonly IEventBus _bus;
    private readonly HostStatsSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<HostStatsPollService> _logger;
    private readonly int _desktopCapacity;
    private readonly HostLoadCounterCache? _historyCounters;
    private readonly Dictionary<string, HostPollState> _polls = new(StringComparer.Ordinal);
    private readonly WorkspaceDiskPressure? _diskPressure;
    private readonly IServiceScopeFactory? _scopes;
    private readonly Dictionary<WorkspaceDiskAlertVolume, PendingDiskObservations> _diskCaptures = [];
    private const int MaxDiskSamplesPerVolume = 16;

    internal int BufferedDiskObservationCount(WorkspaceDiskAlertVolume volume) =>
        _diskCaptures.TryGetValue(volume, out var pending) ? pending.Samples.Count : 0;

    public HostStatsPollService(ISessionRunnerDirectory directory, HostStatsCache cache,
        IHostStatsAntiphonCounters counters, IEventBus bus, IOptions<HostStatsSettings> settings,
        TimeProvider time, ILogger<HostStatsPollService> logger,
        IOptions<DelegationSettings>? delegation = null, HostLoadCounterCache? historyCounters = null,
        WorkspaceDiskPressure? diskPressure = null, IServiceScopeFactory? scopes = null)
    {
        _directory = directory;
        _cache = cache;
        _counters = counters;
        _bus = bus;
        _settings = settings.Value;
        _time = time;
        _logger = logger;
        _desktopCapacity = delegation?.Value.MaxConcurrentTasks ?? new DelegationSettings().MaxConcurrentTasks;
        _historyCounters = historyCounters;
        _diskPressure = diskPressure;
        _scopes = scopes;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await TickOnceAsync(stoppingToken);
        if (!_settings.Enabled)
            return;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_settings.PollIntervalMs), _time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
            await TickOnceAsync(stoppingToken);
    }

    public async Task TickOnceAsync(CancellationToken ct = default)
    {
        if (!_settings.Enabled)
        {
            // Keep the catalogue visible during rollback without touching either runner.
            var disabledRows = _directory.KnownRunnerIds
                .Select(id => RunnerRequestIntent.IsDesktopAlias(id) ? RunnerPlatformWire.DesktopId : id)
                .Distinct(StringComparer.Ordinal)
                .Select(id => new SessionRunnerCatalogueEntryDto(id,
                    id == RunnerPlatformWire.DesktopId ? "Desktop" : id, null, null, false, false,
                    "disabled", null, null, "sessions", null, true, []))
                .ToArray();
            _cache.SetProjection(disabledRows, new Dictionary<string, HostStatsAntiphonDto>());
            _cache.Project();
            return;
        }
        _cache.BeginTick();
        var ids = _directory.KnownRunnerIds
            .Select(id => RunnerRequestIntent.IsDesktopAlias(id) ? RunnerPlatformWire.DesktopId : id)
            .Distinct(StringComparer.Ordinal).ToArray();
        var reads = ids.Select(id =>
        {
            if (!_polls.TryGetValue(id, out var state))
                _polls.Add(id, state = new HostPollState(_time));
            return PollHostAsync(id, state, ct);
        }).ToArray();
        await Task.WhenAll(reads);
        await PublishDiskAlertsAsync(ids, ct);
        IReadOnlyDictionary<string, HostStatsAntiphonDto> counts;
        var countsKnown = true;
        try { counts = await _counters.ReadAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Host stats task counter read failed");
            counts = new Dictionary<string, HostStatsAntiphonDto>();
            countsKnown = false;
        }
        var rows = await Task.WhenAll(ids.Select(id => DescribeAsync(id, ct)));
        var countedAt = _time.GetUtcNow();
        var annotated = counts.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        foreach (var id in ids)
        {
            annotated.TryGetValue(id, out var count);
            count ??= new HostStatsAntiphonDto(0, new Dictionary<string, int>(),
                new Dictionary<string, int>(), 0, 0, 0, null, null, null);
            int? sessions = id == RunnerPlatformWire.DesktopId ? count.TasksInFlight
                : (_directory as IPhoneHomeRunnerDirectory)?.KnownLiveSessionCount(id);
            annotated[id] = count with { SessionsLive = sessions };
            _historyCounters?.Observe(id, countsKnown
                ? new HostLoadCounters(countedAt, count.TasksInFlight, count.ByStage, count.ByKind,
                    count.PendingLaunches, count.PendingMirrors, count.Queued, count.Held, sessions,
                    rows.FirstOrDefault(r => r.RunnerId == id)?.Capacity)
                : new HostLoadCounters(countedAt, null, null, null, null, null, null, null, null, null));
        }
        _cache.SetProjection(rows, annotated);
        var projected = _cache.Project();
        if (!_cache.Changed)
            return;
        try
        {
            await _bus.PublishToGroupAsync("hosts", "HostStatsUpdated", projected, ct);
            _cache.Published();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Host stats SignalR publish failed");
        }
    }

    private async Task PublishDiskAlertsAsync(string[] ids, CancellationToken ct)
    {
        if (_diskPressure is null || _scopes is null)
            return;

        var activeRunners = ids.Where(id => _directory.DrainState(id)?.RetiredAt is null).ToHashSet(StringComparer.Ordinal);
        var watched = _diskPressure.WatchedVolumes().Where(volume => activeRunners.Contains(volume.RunnerId)).ToArray();
        foreach (var runnerId in watched.Select(volume => volume.RunnerId).Distinct(StringComparer.Ordinal))
        foreach (var observation in _diskPressure.ReadAlertObservations(runnerId))
        {
            if (!_diskCaptures.TryGetValue(observation.Volume, out var pending))
                _diskCaptures.Add(observation.Volume, pending = new());
            if (pending.Add(observation) is { } evicted)
                _logger.LogWarning("Workspace disk alert buffer full for {RunnerId} {VolumePath}; evicted observation {CapturedAt}",
                    evicted.Volume.RunnerId, evicted.Volume.VolumePath, evicted.CapturedAt);
        }

        await RunDiskAlertPhaseAsync("capture", async token =>
        {
            foreach (var (volume, pending) in _diskCaptures.ToArray())
            {
                await CaptureDiskObservationsAsync(volume, pending, token);
                if (pending.Samples.Count == 0)
                    _diskCaptures.Remove(volume);
            }
        }, ct);

        await RunDiskAlertPhaseAsync("replay", async token =>
        {
            await using var scope = _scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IWorkspaceDiskAlertStore>();
            var claimed = await store.ClaimDueAsync(_time.GetUtcNow().UtcDateTime, token);
            if (claimed.Count > 0)
            {
                var routing = scope.ServiceProvider.GetRequiredService<IOptions<AlertsSettings>>().Value;
                var router = scope.ServiceProvider.GetRequiredService<IAlertRouter>();
                foreach (var claim in claimed)
                {
                    token.ThrowIfCancellationRequested();
                    var accepted = !routing.RoutingEnabled || claim.AlreadyRouted;
                    if (!accepted && claim.Severity != AlertSeverity.Critical)
                    {
                        try { accepted = await router.TryRouteAsync(claim.AlertId, token); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            _logger.LogWarning(ex, "Workspace disk alert routing failed for {AlertId}", claim.AlertId);
                        }
                    }
                    await store.SettleAsync(claim, accepted, _time.GetUtcNow().UtcDateTime, token);
                }
            }
            await store.PruneRetiredAsync(watched, token);
        }, ct);
    }

    private async Task CaptureDiskObservationsAsync(WorkspaceDiskAlertVolume volume, PendingDiskObservations pending,
        CancellationToken ct)
    {
        while (pending.Samples.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            await using var scope = _scopes!.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IWorkspaceDiskAlertStore>();
            IReadOnlyList<Alert> inserted;
            try
            {
                inserted = await store.CaptureAsync(pending.Samples[0], _time.GetUtcNow().UtcDateTime, ct);
            }
            catch (WorkspaceDiskAlertCommitUnconfirmedException ex)
            {
                // Retry under the ledger lock with the same sample and IDs. Its watermark may
                // already have advanced, even if the resulting pending alert has since settled.
                pending.CommitUnconfirmed = true;
                _logger.LogWarning(ex, "Workspace disk alert capture commit unconfirmed for {RunnerId}", volume.RunnerId);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Workspace disk alert capture failed for {RunnerId}", volume.RunnerId);
                if (!pending.CommitUnconfirmed)
                    await TryFallbackDiskIntakeAsync(volume, pending.Samples, ct);
                return;
            }

            pending.Samples.RemoveAt(0);
            pending.CommitUnconfirmed = false;
            if (inserted.Count > 0)
            {
                var alerts = scope.ServiceProvider.GetRequiredService<AlertService>();
                foreach (var alert in inserted)
                    await alerts.PublishPersistedAsync(alert, ct);
            }
        }
    }

    private async Task TryFallbackDiskIntakeAsync(WorkspaceDiskAlertVolume volume,
        IReadOnlyList<WorkspaceDiskAlertObservation> observations, CancellationToken ct)
    {
        try
        {
            await using var scope = _scopes!.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IWorkspaceDiskAlertStore>();
            var states = await store.ReadProgressAsync(volume, ct);
            var progress = states.ToDictionary(state => state.Severity);
            var attempted = new HashSet<AlertSeverity>();
            foreach (var observation in observations)
            foreach (var level in observation.Levels)
            {
                var severity = level.Payload.Severity;
                var previous = progress.GetValueOrDefault(severity);
                if (previous.LastSampleAt >= observation.CapturedAt)
                    continue;
                progress[severity] = new(severity, observation.CapturedAt, level.Thresholds, previous.PendingAlertId);
                if (previous.PendingAlertId is not null || (level.Thresholds & ~previous.Thresholds) == 0
                    || !attempted.Add(severity) || level.FallbackAccepted)
                    continue;

                await using var intake = _scopes.CreateAsyncScope();
                var writer = intake.ServiceProvider.GetRequiredService<IWorkspaceDiskAlertStore>();
                var persisted = await writer.PersistFallbackAsync(level.Payload, ct);
                level.FallbackPersisted = true;
                var alerts = intake.ServiceProvider.GetRequiredService<AlertService>();
                if (persisted.Inserted)
                    await alerts.PublishPersistedAsync(level.Payload, ct);
                // The durable flusher owns Critical alerts, including those inserted by fallback.
                level.FallbackAccepted = !persisted.NeedsRouting || severity == AlertSeverity.Critical
                    || await intake.ServiceProvider.GetRequiredService<IAlertRouter>().TryRouteAsync(level.Payload.Id, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Workspace disk alert fallback failed for {RunnerId}; retaining observations", volume.RunnerId);
        }
    }

    private async Task RunDiskAlertPhaseAsync(string phase, Func<CancellationToken, Task> run, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try { await run(deadline.Token); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Workspace disk alert {Phase} failed; the next tick can retry", phase);
        }
    }

    private async Task PollHostAsync(string id, HostPollState state, CancellationToken ct)
    {
        long? epoch = null;
        try
        {
            var runner = _directory.TryResolveForPolling(id);
            if (runner is null)
            {
                state.Backoff.Reset();
                if (!state.DirectoryOffline)
                    _cache.RecordFailure(id, HostStatsFailureKind.Offline);
                state.DirectoryOffline = true;
                ObserveAvailability(id, state, unavailable: true);
                return;
            }
            state.DirectoryOffline = false;
            epoch = runner.ConnectionEpoch;
            state.Backoff.ObserveConnection(epoch);
            if (state.Backoff.IsWaiting)
                return;

            var started = _time.GetTimestamp();
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(_settings.RequestTimeoutMs), _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            RunnerHostPollResult<RunnerHostStatsDto> result;
            try
            {
                result = await runner.PollHostStatsAsync(linked.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                result = new(RunnerHostPollStatus.TimedOut);
            }

            var sample = result.Value is { At: not null, Current: not null } answer
                ? id == RunnerPlatformWire.DesktopId ? AddServerProcess(answer) : answer
                : null;
            var previouslyUnavailable = state.Unavailable;
            if (_directory.TryApplyHostPollResult(id, epoch, () =>
            {
                state.Backoff.Observe(result.Unavailable, started);
                state.Unavailable = result.Unavailable;
                if (sample is not null)
                    _cache.Record(id, sample);
                else
                    _cache.RecordFailure(id, result.Status switch
                    {
                        RunnerHostPollStatus.Unsupported => HostStatsFailureKind.Unsupported,
                        RunnerHostPollStatus.Offline => HostStatsFailureKind.Offline,
                        _ => HostStatsFailureKind.Transient,
                    });
            }) && previouslyUnavailable != result.Unavailable)
                LogAvailability(id, result.Unavailable);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _directory.TryApplyHostPollResult(id, epoch, () => _cache.RecordFailure(id, HostStatsFailureKind.Transient));
            _logger.LogWarning(ex, "Host stats poll fault for {HostId}", id);
        }
    }

    private void ObserveAvailability(string id, HostPollState state, bool unavailable)
    {
        if (state.Unavailable == unavailable)
            return;
        state.Unavailable = unavailable;
        LogAvailability(id, unavailable);
    }

    private void LogAvailability(string id, bool unavailable)
    {
        if (unavailable)
            _logger.LogWarning("Runner {HostId} became unavailable to the host stats poll", id);
        else
            _logger.LogInformation("Runner {HostId} recovered for the host stats poll", id);
    }

    private static RunnerHostStatsDto AddServerProcess(RunnerHostStatsDto answer)
    {
        if (answer.Current is null)
            return answer;
        using var process = Process.GetCurrentProcess();
        var server = new RunnerHostProcessDto("antiphon.server", null, null, process.WorkingSet64);
        return answer with { Current = answer.Current with { Processes = [.. answer.Current.Processes, server] } };
    }

    private async Task<SessionRunnerCatalogueEntryDto> DescribeAsync(string id, CancellationToken ct)
    {
        RunnerDescriptor? descriptor = null;
        try { descriptor = await _directory.DescribeForPollingAsync(id, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Host stats descriptor poll fault for {HostId}", id);
        }
        var desktop = id == RunnerPlatformWire.DesktopId;
        var eligible = desktop || descriptor?.DispatchEligible == true;
        // CARD-1663: an ineligible runner reads the directory state, so a retired runner is not stale.
        var state = eligible ? null : _directory.DrainState(id);
        return new SessionRunnerCatalogueEntryDto(id, descriptor?.DisplayName ?? id,
            descriptor?.Platform, descriptor?.PlatformObservedAt,
            desktop || descriptor?.Available == true, eligible,
            SessionRunnerCatalogue.IneligibleReason(descriptor?.Stale == true,
                state is { Draining: true }, state?.RetiredAt is not null),
            desktop ? _desktopCapacity : descriptor?.Capacity, null,
            desktop ? "delegatedTasks" : "sessions", null, descriptor?.Stale == true,
            descriptor?.Capabilities?.Features ?? []);
    }

    private sealed class HostPollState(TimeProvider time)
    {
        public RunnerHostPollBackoff Backoff { get; } = new(time);
        public bool Unavailable { get; set; }
        public bool DirectoryOffline { get; set; }
    }

    private sealed class PendingDiskObservations
    {
        public List<WorkspaceDiskAlertObservation> Samples { get; } = [];
        public bool CommitUnconfirmed { get; set; }

        public WorkspaceDiskAlertObservation? Add(WorkspaceDiskAlertObservation observation)
        {
            if (Samples.Count > 0 && Samples[^1].CapturedAt >= observation.CapturedAt)
                return null;
            Samples.Add(observation);

            // Preserve both ends of a run of equal readings. A peer watermark can make
            // the first sample stale while the last still establishes a transition.
            for (var i = Samples.Count - 2; i > 0; i--)
            {
                var sample = Samples[i];
                if (!sample.Levels.Any(level => level.FallbackPersisted)
                    && SameThresholds(Samples[i - 1], sample) && SameThresholds(sample, Samples[i + 1]))
                    Samples.RemoveAt(i);
            }
            if (Samples.Count <= MaxDiskSamplesPerVolume)
                return null;

            // Allow the oldest sample to retry an uncertain transaction, and preserve each
            // threshold's newest first-low sample and the preceding observation. Only older
            // intermediate evidence can be evicted. Any committed fallback ID lives in Alerts.
            var latestRises = new Dictionary<(AlertSeverity Severity, int ThresholdBit), int>();
            var previous = Samples[0].Levels.ToDictionary(level => level.Payload.Severity, level => level.Thresholds);
            for (var i = 1; i < Samples.Count; i++)
            {
                foreach (var level in Samples[i].Levels)
                {
                    var severity = level.Payload.Severity;
                    var risen = level.Thresholds & ~previous[severity];
                    previous[severity] = level.Thresholds;
                    while (risen != 0)
                    {
                        var bit = risen & -risen;
                        latestRises[(severity, bit)] = i;
                        risen &= ~bit;
                    }
                }
            }

            // There are five threshold bits across the three severities, so at most
            // ten interior indexes are protected and a 17th sample always has a victim.
            var evict = Enumerable.Range(1, Samples.Count - 2)
                .First(index => !latestRises.Values.Any(rise => index == rise || index == rise - 1));
            var evicted = Samples[evict];
            Samples.RemoveAt(evict);
            return evicted;
        }

        private static bool SameThresholds(WorkspaceDiskAlertObservation first, WorkspaceDiskAlertObservation second) =>
            first.Levels.Select(level => level.Thresholds)
                .SequenceEqual(second.Levels.Select(level => level.Thresholds));
    }
}
