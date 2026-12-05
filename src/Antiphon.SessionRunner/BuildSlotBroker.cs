using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.SessionRunner;

/// <summary>The answer to one acquire: a grant, or why not yet.</summary>
public abstract record BuildSlotOutcome
{
    public sealed record Granted(BuildSlotGrant Grant) : BuildSlotOutcome;
    public sealed record Busy(BuildSlotBusy Refusal) : BuildSlotOutcome;
    public sealed record MemoryFloor(BuildSlotMemoryFloor Refusal) : BuildSlotOutcome;
    public sealed record DiskFloor(RunnerDiskFloor Refusal) : BuildSlotOutcome;
    public sealed record Invalid(string Reason) : BuildSlotOutcome;
}

/// <summary>
/// CARD-0589 D-3: the host's build/test driver budget. Leases and a FIFO waiter queue live in
/// memory under one lock. A grant goes only to a waiter within the free-slot window at the head of
/// the queue, so a long waiter is never overtaken; a waiter that stops re-polling is dropped. The
/// sweep (timer and every acquire) reaps a lease whose holder pid is gone or recycled, or that is
/// past its TTL. CARD-0851: in pid mode a lease past its TTL is kept while its holder pid still
/// answers with the start time recorded at grant (within <see cref="SameHolderStartTolerance"/>),
/// so a driver that runs longer than the TTL keeps its slot; renew mode keeps the TTL. CARD-1713:
/// every lease is reaped at LeaseMaxHoldHours from grant, even with a live matching holder.
/// The memory floor is checked at grant time only. Nothing is killed.
/// </summary>
public sealed class BuildSlotBroker
{
    /// <summary>CARD-0851: past the TTL the holder must be the process that took the lease, to the second.</summary>
    internal static readonly TimeSpan SameHolderStartTolerance = TimeSpan.FromSeconds(1);

    private readonly BuildSlotSettings _settings;
    private readonly IProcessLivenessProbe _liveness;
    private readonly IHostMemoryProbe _memory;
    private readonly IHostStatsProbe? _hostStats;
    private readonly HostStatsSettings? _hostStatsSettings;
    private readonly TimeProvider _time;
    private readonly ILogger<BuildSlotBroker> _logger;
    private readonly object _gate = new();
    private readonly List<Lease> _leases = [];
    private readonly List<Waiter> _waiters = [];
    private readonly Dictionary<(bool IsTask, string Id), DateTime> _recentOwners = [];
    private readonly BuildSlotMetricsRecorder _metrics;

    public BuildSlotBroker(
        IOptions<BuildSlotSettings> settings,
        IProcessLivenessProbe liveness,
        IHostMemoryProbe memory,
        TimeProvider time,
        ILogger<BuildSlotBroker> logger,
        IHostStatsProbe? hostStats = null,
        IOptions<HostStatsSettings>? hostStatsSettings = null)
    {
        _settings = settings.Value;
        _liveness = liveness;
        _memory = memory;
        _hostStats = hostStats;
        _hostStatsSettings = hostStatsSettings?.Value;
        _time = time;
        _logger = logger;
        _metrics = new BuildSlotMetricsRecorder(UtcNow);
    }

    /// <summary>True only for a grant; <paramref name="outcome"/> says what to tell the wrapper.</summary>
    public bool TryAcquire(BuildSlotRequest request, out BuildSlotOutcome outcome)
    {
        if (request.Pid <= 0)
        {
            outcome = new BuildSlotOutcome.Invalid("pid must be positive");
            return false;
        }
        if (string.IsNullOrWhiteSpace(request.Label))
        {
            outcome = new BuildSlotOutcome.Invalid("label must not be blank");
            return false;
        }
        if (!_settings.Enabled)
        {
            outcome = new BuildSlotOutcome.Granted(new BuildSlotGrant(null, _settings.MaxCpuCount, 0, _settings.MaxConcurrent, null, Unlimited: true));
            return true;
        }

        var start = request.ProcessStartUtc?.ToUniversalTime() ?? _liveness.TryGetStartTimeUtc(request.Pid);
        if (start is null)
        {
            outcome = new BuildSlotOutcome.Invalid($"holder pid {request.Pid} is not running and no processStartUtc was given");
            return false;
        }
        var label = request.Label.Trim();
        lock (_gate)
        {
            var now = UtcNow;
            SweepLocked(now);

            // A holder that asks again (a lost response, a retried call) gets its own lease back.
            var held = _leases.FirstOrDefault(l => l.Pid == request.Pid && l.ProcessStartUtc == start.Value);
            if (held is not null)
            {
                outcome = new BuildSlotOutcome.Granted(GrantOf(held));
                return true;
            }

            var waiter = _waiters.FirstOrDefault(w => w.Pid == request.Pid && w.ProcessStartUtc == start.Value);
            var owner = Owner(request.TaskId, request.SessionId);
            var admitted = request.ForLanding || owner is { } key && (_recentOwners.ContainsKey(key)
                || _leases.Any(lease => Owner(lease.TaskId, lease.SessionId) == key));
            if (DiskRefusal(admitted) is { } disk)
            {
                if (waiter is not null)
                    _waiters.Remove(waiter);
                outcome = new BuildSlotOutcome.DiskFloor(disk);
                return false;
            }
            if (waiter is null)
            {
                waiter = new Waiter(request.Pid, start.Value, label, now);
                _waiters.Add(waiter);
            }
            waiter.LastSeenUtc = now;
            var position = _waiters.IndexOf(waiter) + 1;
            var free = _settings.MaxConcurrent - _leases.Count;
            if (position > free)
            {
                _metrics.Refused(now, memoryFloor: false);
                outcome = new BuildSlotOutcome.Busy(new BuildSlotBusy(_leases.Count, _settings.MaxConcurrent, position, _settings.RetryAfterMs));
                return false;
            }

            if (_memory.AvailableBytes is { } available && _settings.MinAvailableMemoryMb > 0
                && available / (1024 * 1024) < _settings.MinAvailableMemoryMb)
            {
                _metrics.Refused(now, memoryFloor: true);
                outcome = new BuildSlotOutcome.MemoryFloor(new BuildSlotMemoryFloor(
                    available / (1024 * 1024), _settings.MinAvailableMemoryMb, position, _settings.RetryAfterMs));
                return false;
            }

            _waiters.Remove(waiter);
            var lease = new Lease(Guid.NewGuid(), request.Pid, start.Value, label, request.SessionId, request.TaskId,
                now, now.AddMinutes(_settings.LeaseTtlMinutes)) { LastRenewedAtUtc = now };
            _leases.Add(lease);
            _metrics.Granted(now, now - waiter.SinceUtc);
            _logger.LogInformation(
                "Build slot lease {LeaseId} granted to {Label} (pid {Pid}, session {SessionId}, task {TaskId}) after {WaitedSeconds:0}s; {Occupied}/{Budget} occupied",
                lease.Id, label, request.Pid, request.SessionId, request.TaskId, (now - waiter.SinceUtc).TotalSeconds,
                _leases.Count, _settings.MaxConcurrent);
            outcome = new BuildSlotOutcome.Granted(GrantOf(lease));
            return true;
        }
    }

    private RunnerDiskFloor? DiskRefusal(bool admitted)
    {
        if (_settings.MinFreeGiB == 0 || _hostStats is null || _hostStatsSettings is null)
            return null;
        var floor = admitted ? Math.Min(_settings.EmergencyFreeGiB, _settings.MinFreeGiB) : _settings.MinFreeGiB;
        var lowest = _hostStats.ReadDisks()
            .Where(disk => _hostStatsSettings.AdmissionVolumes.Contains(disk.Path, StringComparer.Ordinal)
                && RunnerDiskFloor.IsBelow(disk.FreeBytes, disk.TotalBytes, floor))
            .OrderBy(disk => disk.FreeBytes).FirstOrDefault();
        return lowest.Path is null ? null
            : new RunnerDiskFloor(
                _hostStatsSettings.RunnerId == PhoneHomeProtocol.LocalRunnerId
                    ? RunnerPlatformWire.DesktopId : _hostStatsSettings.RunnerId,
                lowest.FreeBytes, floor);
    }

    // A new task can reuse a standing session. Only use the session as the owner when
    // the driver has no task ID, and keep the two identity domains independent.
    private static (bool IsTask, string Id)? Owner(string? taskId, string? sessionId) =>
        !string.IsNullOrWhiteSpace(taskId) ? (true, taskId)
        : !string.IsNullOrWhiteSpace(sessionId) ? (false, sessionId)
        : null;

    private void RememberOwner(Lease lease, DateTime now)
    {
        if (_settings.MinFreeGiB > 0 && Owner(lease.TaskId, lease.SessionId) is { } owner)
            _recentOwners[owner] = now.AddMinutes(_settings.LeaseTtlMinutes);
    }

    /// <summary>False when the lease is unknown (already released, reaped, or never granted).</summary>
    public bool Release(Guid leaseId)
    {
        lock (_gate)
        {
            var lease = _leases.FirstOrDefault(l => l.Id == leaseId);
            if (lease is null)
                return false;
            var now = UtcNow;
            _leases.Remove(lease);
            RememberOwner(lease, now);
            _metrics.Released(now, now - lease.GrantedAtUtc);
            _logger.LogInformation("Build slot lease {LeaseId} released by {Label} (pid {Pid}) after {HeldSeconds:0}s",
                lease.Id, lease.Label, lease.Pid, (now - lease.GrantedAtUtc).TotalSeconds);
            return true;
        }
    }

    public bool Renew(Guid leaseId)
    {
        lock (_gate)
        {
            var now = UtcNow;
            SweepLocked(now);
            var lease = _leases.FirstOrDefault(l => l.Id == leaseId);
            if (lease is null)
                return false;
            lease.LastRenewedAtUtc = now;
            return true;
        }
    }

    /// <summary>Reaps dead, recycled and expired leases and drops silent waiters; returns the leases reaped.</summary>
    public int Sweep()
    {
        lock (_gate)
            return SweepLocked(UtcNow);
    }

    public BuildSlotListing List()
    {
        lock (_gate)
        {
            var available = _memory.AvailableBytes;
            return new BuildSlotListing(
                _settings.Enabled,
                _settings.MaxConcurrent,
                _settings.MaxCpuCount,
                _leases.Count,
                new BuildSlotMemory(available is { } bytes ? bytes / (1024 * 1024) : null, _settings.MinAvailableMemoryMb),
                _leases.Select(l => new BuildSlotLease(l.Id, l.Pid, l.Label, l.SessionId, l.TaskId, l.GrantedAtUtc,
                    l.ExpiresAtUtc, HolderAlive(l, UtcNow))).ToList(),
                _waiters.Select((w, i) => new BuildSlotWaiter(w.Pid, w.Label, w.SinceUtc, i + 1)).ToList());
        }
    }

    /// <summary>CARD-1489: the lifecycle metrics. A read: it neither sweeps nor prunes, so admission state is unchanged.</summary>
    public BuildSlotMetrics Metrics()
    {
        lock (_gate)
            return _metrics.Snapshot(UtcNow);
    }

    private int SweepLocked(DateTime now)
    {
        var reaped = 0;
        foreach (var lease in _leases.ToList())
        {
            string? reason = null;
            if ((now - lease.GrantedAtUtc).TotalHours >= _settings.LeaseMaxHoldHours)
                reason = $"absolute max hold {_settings.LeaseMaxHoldHours}h exceeded";
            else if (now >= lease.ExpiresAtUtc)
            {
                if (!SameHolderStillRunning(lease))
                    reason = $"ttl {_settings.LeaseTtlMinutes}m expired";
                else if (!lease.KeptPastTtl)
                {
                    lease.KeptPastTtl = true;
                    _logger.LogInformation(
                        "Build slot lease {LeaseId} held by {Label} (pid {Pid}) kept past its ttl {TtlMinutes}m: the holder still runs with its recorded start",
                        lease.Id, lease.Label, lease.Pid, _settings.LeaseTtlMinutes);
                }
            }
            else if (!HolderAlive(lease, now))
                reason = _settings.HolderLiveness == "renew"
                    ? $"renew silent for {_settings.RenewGraceSeconds}s"
                    : "holder pid exited or was recycled";
            if (reason is null)
                continue;
            _leases.Remove(lease);
            RememberOwner(lease, now);
            reaped++;
            _metrics.Reaped(now, now - lease.GrantedAtUtc);
            _logger.LogWarning("Build slot lease {LeaseId} held by {Label} (pid {Pid}) reaped: {Reason}; held {HeldSeconds:0}s",
                lease.Id, lease.Label, lease.Pid, reason, (now - lease.GrantedAtUtc).TotalSeconds);
        }

        foreach (var owner in _recentOwners.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToArray())
            _recentOwners.Remove(owner);

        var silence = TimeSpan.FromMilliseconds(_settings.WaiterSilenceMs);
        foreach (var waiter in _waiters.Where(w => now - w.LastSeenUtc > silence).ToList())
        {
            _waiters.Remove(waiter);
            _metrics.WaiterDropped(now);
            _logger.LogInformation("Build slot waiter {Label} (pid {Pid}) dropped: silent for {SilentSeconds:0}s",
                waiter.Label, waiter.Pid, (now - waiter.LastSeenUtc).TotalSeconds);
        }
        return reaped;
    }

    private BuildSlotGrant GrantOf(Lease lease) =>
        new(lease.Id, _settings.MaxCpuCount, _leases.Count, _settings.MaxConcurrent, lease.ExpiresAtUtc,
            RenewEverySeconds: _settings.HolderLiveness == "renew" ? _settings.RenewEverySeconds : null);

    private bool HolderAlive(Lease lease, DateTime now) =>
        _settings.HolderLiveness == "renew"
            ? now - lease.LastRenewedAtUtc < TimeSpan.FromSeconds(_settings.RenewGraceSeconds)
            : _liveness.IsAlive(lease.Pid, lease.ProcessStartUtc);

    // CARD-0851: pid mode only. An unreadable start time (gone, or access denied) is not the same holder.
    private bool SameHolderStillRunning(Lease lease) =>
        _settings.HolderLiveness == "pid"
        && _liveness.TryGetStartTimeUtc(lease.Pid) is { } started
        && (started.ToUniversalTime() - lease.ProcessStartUtc).Duration() <= SameHolderStartTolerance;

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    private sealed record Lease(Guid Id, int Pid, DateTime ProcessStartUtc, string Label, string? SessionId, string? TaskId,
        DateTime GrantedAtUtc, DateTime ExpiresAtUtc)
    {
        public DateTime LastRenewedAtUtc { get; set; }
        public bool KeptPastTtl { get; set; }
    }

    private sealed class Waiter(int pid, DateTime processStartUtc, string label, DateTime sinceUtc)
    {
        public int Pid { get; } = pid;
        public DateTime ProcessStartUtc { get; } = processStartUtc;
        public string Label { get; } = label;
        public DateTime SinceUtc { get; } = sinceUtc;
        public DateTime LastSeenUtc { get; set; } = sinceUtc;
    }
}
