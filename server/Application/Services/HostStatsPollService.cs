using System.Diagnostics;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;
using Antiphon.Server.Infrastructure.HostLoad;
using Antiphon.Server.Domain.Enums;
using System.Text.Json;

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
    private readonly string? _diskAlertStatePath;
    private bool _diskAlertStateLoaded;
    private bool _diskAlertStateDirty;
    private sealed record DiskThresholdState(AlertSeverity? Severity, bool AtWarningPercent);
    private sealed record DiskVolumeState(string Runner, string Volume, DiskThresholdState Threshold);
    private sealed record DiskAlertState(Dictionary<Guid, AlertRaise> Pending, DiskVolumeState[] Volumes, string[] Outages);

    private readonly Dictionary<(string Runner, string Volume), DiskThresholdState> _diskAlerts = [];
    private readonly Dictionary<Guid, AlertRaise> _pendingDiskAlerts = [];
    private readonly HashSet<string> _diskTelemetryOutages = new(StringComparer.Ordinal);

    public HostStatsPollService(ISessionRunnerDirectory directory, HostStatsCache cache,
        IHostStatsAntiphonCounters counters, IEventBus bus, IOptions<HostStatsSettings> settings,
        TimeProvider time, ILogger<HostStatsPollService> logger,
        IOptions<DelegationSettings>? delegation = null, HostLoadCounterCache? historyCounters = null,
        WorkspaceDiskPressure? diskPressure = null, IServiceScopeFactory? scopes = null,
        IOptions<AgentSessionSettings>? sessions = null)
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
        if (sessions is not null)
            _diskAlertStatePath = Path.Combine(sessions.Value.SessionLogPath, "workspace-disk-alerts.json");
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

    private async Task PublishDiskAlertsAsync(IEnumerable<string> ids, CancellationToken ct)
    {
        if (_diskPressure is null || _scopes is null || !await LoadDiskAlertStateAsync(ct))
            return;
        foreach (var id in ids)
        {
            ObserveDiskTelemetry(id, _diskPressure.AdmissionTelemetryWarning(id));
            foreach (var reading in _diskPressure.ReadAlertVolumes(id))
                ObserveDiskThresholds(id, reading);
        }

        // Preserve the crossing before sending it to alert storage, which may be down.
        await SaveDiskAlertStateAsync(ct);
        // Each pending crossing keeps its own payload and ID, even after recovery or a
        // new crossing of the same threshold. Intake can persist before acknowledging.
        foreach (var (crossing, alert) in _pendingDiskAlerts.OrderByDescending(entry => entry.Value.Severity).ToArray())
        {
            await using var scope = _scopes.CreateAsyncScope();
            if (await scope.ServiceProvider.GetRequiredService<IAlertService>().TryRaiseAsync(crossing, alert, ct))
            {
                _pendingDiskAlerts.Remove(crossing);
                _diskAlertStateDirty = true;
            }
        }
        await SaveDiskAlertStateAsync(ct);
    }

    private async Task<bool> LoadDiskAlertStateAsync(CancellationToken ct)
    {
        if (_diskAlertStateLoaded || _diskAlertStatePath is null)
            return true;
        try
        {
            await using var file = File.OpenRead(_diskAlertStatePath);
            var state = await JsonSerializer.DeserializeAsync<DiskAlertState>(file, cancellationToken: ct);
            if (state is not { Pending: not null, Volumes: not null, Outages: not null })
                throw new JsonException("Incomplete workspace disk alert state.");
            foreach (var (id, raise) in state.Pending)
                _pendingDiskAlerts.Add(id, raise);
            foreach (var volume in state.Volumes)
                _diskAlerts.Add((volume.Runner, volume.Volume), volume.Threshold);
            _diskTelemetryOutages.UnionWith(state.Outages);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Workspace disk alert state could not be read");
            return false;
        }
        _diskAlertStateLoaded = true;
        return true;
    }

    private async Task SaveDiskAlertStateAsync(CancellationToken ct)
    {
        if (!_diskAlertStateDirty || _diskAlertStatePath is null)
            return;
        var temporary = _diskAlertStatePath + ".tmp";
        try
        {
            var state = new DiskAlertState(_pendingDiskAlerts,
                _diskAlerts.Select(entry => new DiskVolumeState(entry.Key.Runner, entry.Key.Volume, entry.Value)).ToArray(),
                _diskTelemetryOutages.ToArray());
            Directory.CreateDirectory(Path.GetDirectoryName(_diskAlertStatePath)!);
            await using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(file, state, cancellationToken: ct);
                await file.FlushAsync(ct);
            }
            File.Move(temporary, _diskAlertStatePath, overwrite: true);
            _diskAlertStateDirty = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Workspace disk alert state could not be saved");
        }
    }

    private void ObserveDiskTelemetry(string id, string? warning)
    {
        if (warning is null)
        {
            _diskAlertStateDirty |= _diskTelemetryOutages.Remove(id);
            return;
        }
        if (!_diskTelemetryOutages.Add(id))
            return;
        _diskAlertStateDirty = true;
        _logger.LogWarning("Runner {RunnerId} disk telemetry unavailable for admission ({Reason})", id, warning);
        _pendingDiskAlerts.Add(Guid.NewGuid(), new AlertRaise(
            AlertSeverity.Warning, WorkspaceDiskPressure.AlertSource, $"Runner {id} disk telemetry is unavailable",
            $"Disk admission fails open for volumes without a fresh reading ({warning}).",
            $"workspace-disk-telemetry:{id}"));
    }

    private void ObserveDiskThresholds(string id, WorkspaceDiskPressure.Reading reading)
    {
        var disk = reading.Disk;
        var volume = (id, disk.Path);
        AlertSeverity? severity = reading.CriticalPercent ? AlertSeverity.Critical
            : reading.Emergency ? AlertSeverity.Error : reading.Warn ? AlertSeverity.Warning : null;
        _diskAlerts.TryGetValue(volume, out var previous);
        var current = severity is null ? null : new DiskThresholdState(severity, reading.WarningPercent);
        if (current == previous)
            return;
        _diskAlertStateDirty = true;
        if (current is null)
            _diskAlerts.Remove(volume);
        else
            _diskAlerts[volume] = current;

        var crossedWarning = reading.WarningPercent && previous?.AtWarningPercent != true;
        var escalated = severity > previous?.Severity || previous?.Severity is null && severity is not null;

        if (escalated && severity is { } raised)
            QueueAlert(raised);
        // The legacy absolute Error can already be active when the percentage crosses 15%.
        if (crossedWarning && (!escalated || severity != AlertSeverity.Warning))
            QueueAlert(AlertSeverity.Warning);

        void QueueAlert(AlertSeverity level)
        {
            var free = FormattableString.Invariant($"{disk.FreeBytes / (double)RunnerDiskFloor.BytesPerGiB:0.#} GiB");
            var percent = FormattableString.Invariant($"{100d * disk.FreeBytes / disk.TotalBytes:0.##}%");
            var holdDetail = _diskPressure?.AdmissionRefusal(id) is not null
                ? " Fresh launches were held on this runner at the time of this reading."
                : string.Empty;
            _pendingDiskAlerts.Add(Guid.NewGuid(), new AlertRaise(
                level, WorkspaceDiskPressure.AlertSource, $"Runner {id} disk space is low",
                $"{disk.Path} has {free} free ({percent}).{holdDetail}",
                $"{WorkspaceDiskPressure.AlertKeyPrefix}{id}:{disk.Path}:{level}"));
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
}
