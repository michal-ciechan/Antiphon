using System.Diagnostics;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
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
    private readonly IOptions<DelegationSettings>? _delegation;

    /// <summary>CARD-2495: read per poll, so a Delegation:MaxConcurrentTasks override applies at once.</summary>
    private int _desktopCapacity => _delegation?.Value.MaxConcurrentTasks ?? new DelegationSettings().MaxConcurrentTasks;
    private readonly HostLoadCounterCache? _historyCounters;
    private readonly Dictionary<string, HostPollState> _polls = new(StringComparer.Ordinal);
    private readonly WorkspaceDiskPressure? _diskPressure;
    private readonly IServiceScopeFactory? _scopes;
    private sealed class DiskAlerts
    {
        public AlertSeverity? HighestObserved { get; set; }
        public Dictionary<AlertSeverity, (Guid Id, AlertRaise Raise)> Pending { get; } = [];
    }

    private readonly Dictionary<(string Runner, string Volume), DiskAlerts> _diskAlerts = [];
    private readonly HashSet<string> _unreadableDisks = new(StringComparer.Ordinal);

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
        _delegation = delegation;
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

    private async Task PublishDiskAlertsAsync(IEnumerable<string> ids, CancellationToken ct)
    {
        if (_diskPressure is null || _scopes is null)
            return;
        foreach (var id in ids)
            ObserveUnreadableDisk(id);
        foreach (var id in ids)
        foreach (var reading in _diskPressure.ReadVolumes(id, retainStaleHold: true))
        {
            var disk = reading.Disk;
            var volume = (id, disk.Path);
            if (!reading.Warn && !reading.Emergency && !reading.Hold)
            {
                if (_diskAlerts.TryGetValue(volume, out var recovered))
                    recovered.HighestObserved = null;
                continue;
            }

            if (!_diskAlerts.TryGetValue(volume, out var alerts))
                _diskAlerts.Add(volume, alerts = new DiskAlerts());
            var severity = reading.Hold ? AlertSeverity.Critical : reading.Emergency ? AlertSeverity.Error : AlertSeverity.Warning;
            if (alerts.HighestObserved is { } highest && highest >= severity)
                continue;
            alerts.HighestObserved = severity;
            if (alerts.Pending.ContainsKey(severity))
                continue;

            var free = FormattableString.Invariant($"{disk.FreeBytes / (double)(1L << 30):0.#} GiB");
            // CARD-2639 D-4: the desktop holds only Worktree tasks.
            var dispatch = !reading.Hold ? "open" : id == RunnerPlatformWire.DesktopId ? "held for Worktree tasks" : "held";
            alerts.Pending.Add(severity, (Guid.NewGuid(), new AlertRaise(
                severity, WorkspaceDiskPressure.AlertSource, $"Runner {id} disk space is low",
                $"{disk.Path} has {free} free. New task dispatch is {dispatch} on this runner.",
                $"{WorkspaceDiskPressure.AlertKeyPrefix}{id}:{disk.Path}:{severity}")));
        }

        foreach (var (volume, alerts) in _diskAlerts.ToArray())
        {
            // Intake can persist before acknowledging routing. Each observed escalation keeps
            // its own payload and identity until accepted, including after disk recovery.
            foreach (var (severity, pending) in alerts.Pending.OrderByDescending(entry => entry.Key).ToArray())
            {
                await using var scope = _scopes.CreateAsyncScope();
                if (await scope.ServiceProvider.GetRequiredService<IAlertService>()
                        .TryRaiseAsync(pending.Id, pending.Raise, ct))
                    alerts.Pending.Remove(severity);
            }
            if (alerts.HighestObserved is null && alerts.Pending.Count == 0)
                _diskAlerts.Remove(volume);
        }
    }

    /// <summary>
    /// CARD-2639: the desktop disk hold fails open on an unreadable value. One Warning when a listed drive
    /// root becomes unreadable and one Information when it reads again, never one line per tick.
    /// </summary>
    private void ObserveUnreadableDisk(string id)
    {
        if (_diskPressure!.IsUnreadable(id))
        {
            if (_unreadableDisks.Add(id))
                _logger.LogWarning(
                    "Runner {HostId} reported no fresh sample of its alarmed drive root; its disk alarm is blind and the disk hold is open",
                    id);
        }
        else if (_unreadableDisks.Remove(id))
            _logger.LogInformation("Runner {HostId} drive root is readable again for the disk alarm", id);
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
