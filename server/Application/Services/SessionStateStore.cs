using System.Diagnostics.Metrics;
using System.Runtime.ExceptionServices;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Process-local committed projection. Every read/append/reset takes the same session gate.
/// The directory lock only rents gates; it never spans I/O or callbacks. No subscriber runs here.
/// </summary>
public sealed class SessionStateStore : IDisposable
{
    private readonly object _directoryGate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    // Maintenance only: a pinned session whose load failed, and when a later pass may try it again.
    private readonly Dictionary<Guid, (int Failures, DateTimeOffset RetryAt)> _warmRetries = [];
    private const int WarmConcurrency = 4;
    // This many failures in one pass mean the database is in trouble, not one session: stop asking.
    private const int FailuresPerPass = 3;
    private readonly ISessionStateLoader _loader;
    private readonly TimeProvider _clock;
    private readonly SessionStateSettings _settings;
    private readonly ILogger<SessionStateStore>? _logger;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Meter _meter = new("Antiphon.SessionState");
    private readonly Counter<long> _hits, _misses, _faults, _evictions, _pressure, _ingests, _rows;
    private long _revision;
    private long _hitCount, _loadCount, _faultCount, _evictionCount, _pressureCount, _ingestCount, _rowCount, _duplicateCount;
    public Guid ServerEpoch { get; } = Guid.NewGuid();
    public bool Enabled => _settings.Enabled;

    public SessionStateStore(ISessionStateLoader loader, TimeProvider clock, IOptions<SessionStateSettings> settings,
        ILogger<SessionStateStore>? logger = null, SessionWorkingPublisher? working = null)
    {
        _logger = logger;
        _working = working;
        _loader = loader;
        _clock = clock;
        _settings = settings.Value;
        if (_settings.MaxSessions < 1 || _settings.WarmupBatchSize is < 1 or > 512
            || _settings.TerminalIdleMinutes < 0 || _settings.FailureRetrySeconds < 0)
            throw new ArgumentOutOfRangeException(nameof(settings));
        _hits = _meter.CreateCounter<long>("session_state.hits");
        _misses = _meter.CreateCounter<long>("session_state.loads");
        _faults = _meter.CreateCounter<long>("session_state.load_faults");
        _evictions = _meter.CreateCounter<long>("session_state.evictions");
        _pressure = _meter.CreateCounter<long>("session_state.capacity_fallbacks");
        _ingests = _meter.CreateCounter<long>("session_state.ingest_calls");
        _rows = _meter.CreateCounter<long>("session_state.committed_rows");
        _meter.CreateObservableGauge("session_state.entries", () => CachedCount);
    }

    internal int CachedCount { get { lock (_directoryGate) return _entries.Values.Count(e => e.Admitted); } }

    public async Task<SessionStateSnapshot> ReadAsync(Guid sessionId, CancellationToken ct) =>
        (await ReadBatchAsync([sessionId], ct))[sessionId];

    public async Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct) => (await ReadAsync(sessionId, ct)).Working;

    public async Task<IReadOnlyDictionary<Guid, bool>> IsWorkingBatchAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        (await ReadBatchAsync(ids, ct)).ToDictionary(p => p.Key, p => p.Value.Working);

    public Task<IReadOnlyDictionary<Guid, SessionStateSnapshot>> ReadBatchAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count != ids.Distinct().Count()) throw new ArgumentException("Duplicate session IDs.", nameof(ids));
        ct.ThrowIfCancellationRequested();
        // The caller only cancels its wait. A shared seed finishes under the host lifetime token.
        return ReadCoreAsync(ids.Order().ToArray()).WaitAsync(ct);
    }

    private async Task<IReadOnlyDictionary<Guid, SessionStateSnapshot>> ReadCoreAsync(Guid[] ids)
    {
        var result = new Dictionary<Guid, SessionStateSnapshot>();
        foreach (var batch in ids.Chunk(_settings.WarmupBatchSize))
        {
            // Only sessions that need a load keep their gate while the statement runs. One that failed
            // before is loaded alone, so a slow session never holds or faults its neighbours.
            var alone = new List<Guid>();
            var held = new List<Lease>();
            try
            {
                foreach (var id in batch)
                {
                    var lease = await AcquireAsync(id, _shutdown.Token);
                    var faulted = lease._entry.Fault is not null;
                    if (!faulted && NeedsLoad(lease._entry, _clock.GetUtcNow())) { held.Add(lease); continue; }
                    using (lease)
                    {
                        if (faulted) { alone.Add(id); continue; }
                        _hits.Add(1);
                        Interlocked.Increment(ref _hitCount);
                        result.Add(id, lease.Snapshot);
                    }
                }
                try
                {
                    if (held.Count > 0)
                        await LoadAsync(held.Select(l => l._entry).ToArray(), reset: false, _shutdown.Token, faultOnFailure: held.Count == 1);
                    foreach (var lease in held) result.Add(lease.SessionId, lease.Snapshot);
                }
                catch (Exception) when (held.Count > 1 && !_shutdown.IsCancellationRequested)
                {
                    // Nothing was faulted: ask one at a time and let the culprit fault itself.
                    alone.AddRange(held.Select(l => l.SessionId));
                }
            }
            finally { for (var i = held.Count - 1; i >= 0; i--) held[i].Dispose(); }

            ExceptionDispatchInfo? failure = null;
            var failures = 0;
            foreach (var id in alone)
            {
                try
                {
                    using var lease = await AcquireAsync(id, _shutdown.Token);
                    await EnsureLoadedAsync(lease._entry, _shutdown.Token);
                    result.Add(id, lease.Snapshot);
                }
                catch (Exception ex)
                {
                    failure ??= ExceptionDispatchInfo.Capture(ex);
                    if (++failures >= FailuresPerPass) break;
                }
            }
            failure?.Throw();
        }
        return result;
    }

    // Ingestion owns the lease through its transaction commit AND snapshot publication.
    /// <param name="ignoreThrottle">For a caller that will not ask again: query now, even right after a failed load.</param>
    internal async Task<Lease> BeginWriteAsync(Guid id, CancellationToken ct, bool ignoreThrottle = false)
    {
        var lease = await AcquireAsync(id, ct);
        try
        {
            if (lease._entry.State?.Readiness == SessionStateReadiness.Missing) lease._entry.State = null;
            await EnsureLoadedAsync(lease._entry, ct, ignoreThrottle);
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    // Tests set this to observe that a delete entered the gate without sleeping.
    // A null signal changes nothing. The signal fires as the wait starts, including when the gate is busy.
    internal TaskCompletionSource? NextGateWait;

    private async Task<Lease> AcquireAsync(Guid id, CancellationToken ct)
    {
        Entry entry;
        lock (_directoryGate)
        {
            EvictIdleLocked();
            if (!_entries.TryGetValue(id, out entry!))
            {
                var admitted = _entries.Values.Count(e => e.Admitted) < _settings.MaxSessions;
                entry = new Entry(id, admitted, _clock.GetUtcNow());
                _entries.Add(id, entry);
                if (!admitted) { _pressure.Add(1); Interlocked.Increment(ref _pressureCount); }
            }
            entry.Users++;
        }
        try
        {
            NextGateWait?.TrySetResult();
            await entry.Gate.WaitAsync(ct);
            return new Lease(this, entry);
        }
        catch { Return(entry, releaseGate: false); throw; }
    }

    /// <summary>
    /// Holds the named session gates, in id order, across a bulk delete and its commit.
    /// Dispose without <see cref="SessionStateMutation.PublishCommittedAsync"/> leaves cached snapshots untouched.
    /// </summary>
    internal async Task<SessionStateMutation> BeginMutationAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct)
    {
        var leases = new List<Lease>();
        try
        {
            foreach (var id in sessionIds.Distinct().Order())
            {
                ct.ThrowIfCancellationRequested();
                var lease = await AcquireAsync(id, ct);
                leases.Add(lease);
                // CARD-1888 rule 5: an in-process bulk delete invalidates the ingest prefix memo.
                lease._entry.IngestPrefix = null;
                lease.ReceiptCursor = null;
            }

            return new SessionStateMutation(this, leases);
        }
        catch
        {
            for (var i = leases.Count - 1; i >= 0; i--) leases[i].Dispose();
            throw;
        }
    }

    internal static SessionStateMutation InactiveMutation() => new(null, []);

    internal sealed class SessionStateMutation : IAsyncDisposable
    {
        private readonly SessionStateStore? _store;
        private readonly List<Lease> _leases;
        private bool _disposed;

        internal SessionStateMutation(SessionStateStore? store, List<Lease> leases)
        {
            _store = store;
            _leases = leases;
        }

        public async Task PublishCommittedAsync(CancellationToken ct)
        {
            if (_store is null || _leases.Count == 0) return;
            foreach (var batch in Entries().Chunk(_store._settings.WarmupBatchSize))
                await _store.LoadAsync(batch, reset: true, ct);
        }

        public async Task ReconcileAsync()
        {
            if (_store is null || _leases.Count == 0) return;
            foreach (var batch in Entries().Chunk(_store._settings.WarmupBatchSize))
                await _store.LoadAsync(batch, reset: false, CancellationToken.None);
        }

        public ValueTask DisposeAsync()
        {
            if (_disposed) return ValueTask.CompletedTask;
            _disposed = true;
            for (var i = _leases.Count - 1; i >= 0; i--) _leases[i].Dispose();
            return ValueTask.CompletedTask;
        }

        private Entry[] Entries() => _leases.Select(lease => lease._entry).ToArray();
    }

    private static bool NeedsLoad(Entry entry, DateTimeOffset now) => entry.State is null || entry.Fault is not null
        || (entry.State.Readiness == SessionStateReadiness.Missing && now >= entry.RetryAt);

    private static bool Throttled(Entry entry, DateTimeOffset now) => entry.Fault is not null && now < entry.RetryAt;

    private async Task EnsureLoadedAsync(Entry entry, CancellationToken ct, bool ignoreThrottle = false)
    {
        var now = _clock.GetUtcNow();
        if (!ignoreThrottle && Throttled(entry, now)) entry.Fault!.Throw();
        if (NeedsLoad(entry, now)) await LoadAsync([entry], reset: false, ct);
        else { _hits.Add(1); Interlocked.Increment(ref _hitCount); }
    }

    private async Task LoadAsync(Entry[] entries, bool reset, CancellationToken ct, bool faultOnFailure = true)
    {
        _misses.Add(1);
        Interlocked.Increment(ref _loadCount);
        // CARD-1888 rule 5: every reconcile or reset starts the ingest prefix memo cold.
        foreach (var entry in entries)
        {
            entry.IngestPrefix = null;
            entry.ReceiptCursor = null;
        }
        try
        {
            var loaded = await _loader.LoadAsync(entries.Select(e => e.Id).ToArray(), ct);
            foreach (var entry in entries)
            {
                var previous = entry.State;
                var next = loaded[entry.Id] with { ServerEpoch = ServerEpoch,
                    Revision = previous?.Revision ?? 0,
                    ResetEpoch = (previous?.ResetEpoch ?? 0) + (reset ? 1 : 0) };
                if (next != previous) next = next with { Revision = Interlocked.Increment(ref _revision) };
                entry.State = next;
                entry.Fault = null;
                entry.RetryAt = _clock.GetUtcNow().AddSeconds(_settings.FailureRetrySeconds);
                lock (_directoryGate) entry.Pinned = next.Pinned;
            }
        }
        catch (Exception ex)
        {
            _faults.Add(1);
            Interlocked.Increment(ref _faultCount);
            // Only a caller that loads each of these entries again, alone, may leave them unfaulted.
            if (faultOnFailure) foreach (var entry in entries)
            {
                entry.Fault = ExceptionDispatchInfo.Capture(ex);
                entry.RetryAt = _clock.GetUtcNow().AddSeconds(_settings.FailureRetrySeconds);
            }
            throw;
        }
    }

    /// <summary>
    /// Refreshes the pins and loads every pinned session that is not loaded yet, live ones first, each with its own
    /// statement and only its own gate. A session that cannot be loaded stays unavailable, is logged by
    /// id and is left out of the following passes for 2, 4, 8, 16, then 30 minutes; a reader who needs it
    /// still retries it after the ordinary throttle. Throws only when the pins cannot be read.
    /// </summary>
    public async Task WarmAsync(CancellationToken ct)
    {
        var pins = await _loader.LoadPinnedIdsAsync(ct);
        var pinned = pins.ToHashSet();
        Guid[] due;
        lock (_directoryGate)
        {
            var now = _clock.GetUtcNow();
            // A pinned session counts as used on every pass, so the idle grace starts when its pin ends.
            foreach (var entry in _entries.Values)
                if (entry.Pinned = pinned.Contains(entry.Id)) entry.LastUse = now;
            EvictIdleLocked();
            bool Cold(Guid id) => !_entries.TryGetValue(id, out var entry) || NeedsLoad(entry, now);
            foreach (var id in _warmRetries.Keys.Where(id => !pinned.Contains(id) || !Cold(id)).ToArray()) _warmRetries.Remove(id);
            due = pins.Where(id => Cold(id) && !(_warmRetries.TryGetValue(id, out var retry) && now < retry.RetryAt)).ToArray();
        }
        var failures = 0;
        await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = WarmConcurrency, CancellationToken = ct }, async (id, token) =>
        {
            if (Volatile.Read(ref failures) >= FailuresPerPass) return;
            try { await WarmOneAsync(id).WaitAsync(token); }
            catch (Exception ex) when (!token.IsCancellationRequested && !_shutdown.IsCancellationRequested)
            {
                Interlocked.Increment(ref failures);
                RecordWarmFailure(id, ex);
            }
        });
        if (failures >= FailuresPerPass)
            _logger?.LogWarning("Session state warmup stopped after {Failures} failed sessions; the rest load on first use or in the next pass", failures);
    }

    private async Task WarmOneAsync(Guid id)
    {
        using var lease = await AcquireAsync(id, _shutdown.Token);
        // A reader's recent failure is not one of ours: no query runs, and the next pass asks again.
        if (!Throttled(lease._entry, _clock.GetUtcNow())) await EnsureLoadedAsync(lease._entry, _shutdown.Token);
    }

    private void RecordWarmFailure(Guid id, Exception ex)
    {
        (int Failures, DateTimeOffset RetryAt) retry;
        lock (_directoryGate)
        {
            var failures = _warmRetries.GetValueOrDefault(id).Failures + 1;
            retry = (failures, _clock.GetUtcNow().AddMinutes(Math.Min(30, 1 << Math.Min(failures, 5))));
            _warmRetries[id] = retry;
        }
        _logger?.LogWarning(ex, "Session state for session {SessionId} could not be loaded ({Failures} in a row); it stays unavailable and maintenance retries it after {RetryAt:O}",
            id, retry.Failures, retry.RetryAt);
    }

    private void EvictIdleLocked()
    {
        var cutoff = _clock.GetUtcNow().AddMinutes(-_settings.TerminalIdleMinutes);
        foreach (var entry in _entries.Values.Where(e => e.Users == 0 && !e.Pinned && e.LastUse <= cutoff).ToArray())
        {
            _entries.Remove(entry.Id);
            entry.Gate.Dispose();
            _evictions.Add(1);
            Interlocked.Increment(ref _evictionCount);
        }
    }

    private void Return(Entry entry, bool releaseGate)
    {
        lock (_directoryGate)
        {
            if (releaseGate) entry.Gate.Release();
            entry.Users--;
            entry.LastUse = _clock.GetUtcNow();
            if (entry.Users == 0 && !entry.Admitted)
            {
                _entries.Remove(entry.Id);
                entry.Gate.Dispose();
            }
        }
    }

    internal sealed class Entry(Guid id, bool admitted, DateTimeOffset now)
    {
        public Guid Id { get; } = id;
        public bool Admitted { get; } = admitted;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Users;
        public bool Pinned;
        public DateTimeOffset LastUse = now, RetryAt;
        public SessionStateSnapshot? State;
        public ExceptionDispatchInfo? Fault;
        // CARD-1888: process-local, under the session gate; never part of the snapshot.
        public TranscriptIngestPrefix? IngestPrefix;
        public ReceiptTranscriptCursor? ReceiptCursor;
    }

    private readonly SessionWorkingPublisher? _working;

    internal sealed class Lease(SessionStateStore owner, Entry entry) : IDisposable
    {
        internal readonly Entry _entry = entry;
        private bool _disposed;

        /// <summary>CARD-2933: a committed publication under this lease flipped the session's Working state; the hint goes out
        /// when the lease releases the gate.</summary>
        internal bool WorkingChanged { get; set; }
        public Guid SessionId => entry.Id;
        public SessionStateSnapshot Snapshot => entry.Fault is null && entry.State is not null
            ? entry.State : throw new InvalidOperationException("Session state is unavailable.");

        public async Task PublishAsync(IReadOnlyList<TranscriptEntry> rows, DateTime? acceptedGeneration, CancellationToken ct)
        {
            try
            {
                var next = Snapshot.Append(rows) with { AcceptedGeneration = acceptedGeneration ?? Snapshot.AcceptedGeneration };
                if (next != entry.State) entry.State = next with { Revision = Interlocked.Increment(ref owner._revision) };
            }
            catch
            {
                // A committed non-append/failed publication must never leave Ready stale state.
                await ReconcileAsync(false, ct);
            }
        }

        public Task ReconcileAsync(bool reset, CancellationToken ct) => owner.LoadAsync([entry], reset, ct);

        /// <summary>CARD-1888: the session's ingest prefix memo, read and replaced only under this lease.</summary>
        internal TranscriptIngestPrefix? IngestPrefix { get => entry.IngestPrefix; set => entry.IngestPrefix = value; }
        /// <summary>The source sequence of a committed receipt page, scoped to the runner launch.</summary>
        internal ReceiptTranscriptCursor? ReceiptCursor { get => entry.ReceiptCursor; set => entry.ReceiptCursor = value; }
        public void RecordIngest(long previousCount, bool duplicate) =>
            owner.RecordIngest(Math.Max(0, Snapshot.Count - previousCount), duplicate);
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            owner.Return(entry, releaseGate: true);
            if (WorkingChanged) owner._working?.TryNotify(entry.Id);
        }
    }

    internal void RecordIngest(long committedRows, bool duplicate)
    {
        _ingests.Add(1); Interlocked.Increment(ref _ingestCount);
        _rows.Add(committedRows); Interlocked.Add(ref _rowCount, committedRows);
        if (duplicate) Interlocked.Increment(ref _duplicateCount);
    }

    public object GetMetrics() => new
    {
        serverEpoch = ServerEpoch, enabled = Enabled, cachedSessions = CachedCount,
        hits = Interlocked.Read(ref _hitCount), loads = Interlocked.Read(ref _loadCount),
        loadFaults = Interlocked.Read(ref _faultCount), evictions = Interlocked.Read(ref _evictionCount),
        capacityFallbacks = Interlocked.Read(ref _pressureCount), ingestCalls = Interlocked.Read(ref _ingestCount),
        committedRows = Interlocked.Read(ref _rowCount), duplicateBatches = Interlocked.Read(ref _duplicateCount)
    };

    public void Dispose() { _shutdown.Cancel(); _shutdown.Dispose(); _meter.Dispose(); }
}
