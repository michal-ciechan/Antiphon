using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading.Channels;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Infrastructure.Agents.SessionRunner;

public sealed class PhoneHomeLiveConnection : IAsyncDisposable, IPhoneHomeRecoveryConnection
{
    private readonly WebSocket _socket;
    private readonly ILogger? _closeLogger;
    private readonly PhoneHomeLimits _limits;
    private readonly int _maxCapacity;
    private readonly Func<string, int, int, CancellationToken, Task>? _capacityReconciled;
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly ConcurrentDictionary<Guid, Waiter> _waiters = new();
    private readonly Channel<PhoneHomeQueuedEvent> _events = Channel.CreateUnbounded<PhoneHomeQueuedEvent>();
    private int _inFlight;
    private int _pendingEvents;
    private int _pendingEventBytes;
    private long _receivedEvents;
    private long _receivedPayloadBytes;
    private long _releasedEvents;
    private long _releasedPayloadBytes;
    private readonly object _accountGate = new();
    private readonly LinkedList<PhoneHomeQueuedEvent> _pending = new();
    private HashSet<Guid>? _recoveringOutputs;
    private readonly Dictionary<Guid, ChannelWriter<Guid>?> _held = new();
    private readonly HashSet<Guid> _replayed = [];
    public PhoneHomeOverflowSnapshot? OverflowAt { get; private set; }
    public PhoneHomeEventDiagnostics Diagnostics { get; }
    private string? _disconnectReason;
    private DateTimeOffset? _disconnectAtUtc;
    private readonly object _disconnectGate = new();
    private bool _warnedHalf;
    private bool _warnedHigh;
    private string? _closedReason;
    private readonly CancellationTokenSource _creditStop = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly Channel<bool> _creditSignal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private Task? _creditWriter;
    private int _disposing;
    private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _socketAbortGate = new();
    private TaskCompletionSource? _abortingSocket;
    private int _intentionalAbort;
    private bool _socketDisposalStarted;
    private List<Exception>? _abortFailures;
    public PhoneHomeEventWindowOptions? EventWindow { get; }
    public PhoneHomeProducerPressure? ProducerPressure { get; private set; }
    internal CancellationToken Closed => _closed.Token;

    /// <summary>CARD-0716 repair: 1 while <see cref="ReceiveLoopAsync"/> has not returned.</summary>
    private int _receiveLoopRunning;

    // CARD-0679 D-1: released events per wall-clock second, the last ten seconds, for the
    // high-water line's pump rate.
    private readonly object _rateGate = new();
    private readonly long[] _releaseSecond = new long[RateWindowSeconds];
    private readonly int[] _releaseCount = new int[RateWindowSeconds];
    private const int RateWindowSeconds = 10;

    public PhoneHomeLiveConnection(
        string runnerId,
        Guid runnerStoreId,
        Guid processBootId,
        long epoch,
        WebSocket socket,
        PhoneHomeLimits limits,
        TimeProvider clock,
        int capacity = 1,
        string? platform = null,
        RunnerCapabilitiesDto? capabilities = null,
        int maxCapacity = int.MaxValue,
        Func<string, int, int, CancellationToken, Task>? capacityReconciled = null,
        Action<PhoneHomeLiveConnection, RunnerCodexCliVersionDto>? codexCliObserved = null,
        PhoneHomeEventWindowOptions? eventWindow = null,
        Action<PhoneHomeLiveConnection, RunnerRepositoryMaintenanceStatus>? repositoryMaintenanceObserved = null,
        ILogger? closeLogger = null,
        TimeSpan? heartbeatDeadline = null,
        Action<PhoneHomeLiveConnection, RunnerHostStatsDto>? hostStatsObserved = null)
    {
        eventWindow?.Validate();
        EventWindow = eventWindow;
        HeartbeatDeadline = heartbeatDeadline;
        _hostStatsObserved = hostStatsObserved;
        RunnerId = runnerId;
        RunnerStoreId = runnerStoreId;
        ProcessBootId = processBootId;
        Epoch = epoch;
        _socket = socket;
        _closeLogger = closeLogger;
        _limits = limits;
        _maxCapacity = maxCapacity;
        _capacityReconciled = capacityReconciled;
        Clock = clock;
        Diagnostics = new PhoneHomeEventDiagnostics(clock);
        _capacity = capacity;
        Platform = platform;
        Capabilities = capabilities;
        _herdr = capabilities?.Herdr;
        _codexCliObserved = codexCliObserved;
        _repositoryMaintenanceObserved = repositoryMaintenanceObserved;
        LastHeartbeatUtc = clock.GetUtcNow();
        StartedAtUtc = LastHeartbeatUtc;
    }

    /// <summary>CARD-0679 D-1: when the directory accepted this connection.</summary>
    public DateTimeOffset StartedAtUtc { get; }

    public string RunnerId { get; }
    public Guid RunnerStoreId { get; }
    public Guid ProcessBootId { get; }
    public long Epoch { get; }

    /// <summary>CARD-0604 D-14: how many concurrent sessions this runner declared it can hold.</summary>
    private int _capacity;
    public int Capacity => Volatile.Read(ref _capacity);
    internal void SetCapacity(int capacity) => Volatile.Write(ref _capacity, capacity);

    /// <summary>What the runner reported at registration ("linux"/"windows"), for diagnostics.</summary>
    public string? Platform { get; }

    /// <summary>The capabilities DTO the runner sent with its registration, or null.</summary>
    public RunnerCapabilitiesDto? Capabilities { get; }
    private volatile RunnerHerdrObservationDto? _herdr;
    internal RunnerHerdrObservationDto? Herdr => _herdr;
    private volatile WorkspaceSlotPoolSummary? _workspaceSlotPool;
    internal WorkspaceSlotPoolSummary? WorkspaceSlotPool => _workspaceSlotPool;
    private volatile IReadOnlyList<WorkspaceSlotTransition>? _workspaceSlotTransitions;
    internal IReadOnlyList<WorkspaceSlotTransition>? WorkspaceSlotTransitions => _workspaceSlotTransitions;

    /// <summary>CARD-1763. Pty read validators for this connection. A reconnect is a new instance.</summary>
    internal PhoneHomePtyReads PtyReads { get; } = new();
    private readonly Action<PhoneHomeLiveConnection, RunnerCodexCliVersionDto>? _codexCliObserved;
    private readonly Action<PhoneHomeLiveConnection, RunnerRepositoryMaintenanceStatus>? _repositoryMaintenanceObserved;
    private readonly Action<PhoneHomeLiveConnection, RunnerHostStatsDto>? _hostStatsObserved;
    public TimeProvider Clock { get; }

    /// <summary>CARD-2398. Positive values arm the server watchdog and the heartbeat ack.</summary>
    internal TimeSpan? HeartbeatDeadline { get; }

    private int _heartbeatDeadlineWaits;

    /// <summary>Test seam. Incremented only after the deadline timer exists.</summary>
    internal int HeartbeatDeadlineWaits => Volatile.Read(ref _heartbeatDeadlineWaits);

    public DateTimeOffset LastHeartbeatUtc { get; private set; }
    public bool DispatchEligible { get; set; }

    /// <summary>CARD-0727 D-10. Non-exited sessions from the last List. Null before one.</summary>
    public int? ListedNonExited { get; private set; }

    internal void NoteListed(IReadOnlyList<RunnerSessionDto> sessions) =>
        ListedNonExited = sessions.Count(session =>
            !string.Equals(session.Status, "Exited", StringComparison.OrdinalIgnoreCase));
    public bool SocketOpen => _socket.State == WebSocketState.Open;
    internal WebSocketState SocketState => _socket.State;
    bool IPhoneHomeRecoveryConnection.EventsCompleted => Events.Completion.IsCompleted;
    CancellationToken IPhoneHomeRecoveryConnection.Closed => Closed;
    double IPhoneHomeRecoveryConnection.OldestPendingEventMs => AccountingSnapshot().OldestPendingMs;
    ISessionRunnerClient IPhoneHomeRecoveryConnection.RecoveryClient => new PhoneHomeRunnerClient(this);

    long IPhoneHomeRecoveryConnection.BeginInventoryRead() => BeginInventoryRead();

    void IPhoneHomeRecoveryConnection.ReplaceKnownLiveSessions(
        IEnumerable<(Guid SessionId, DateTime? Generation)> live, long readStamp) =>
        ReplaceKnownLiveSessions(live, readStamp);

    void IPhoneHomeRecoveryConnection.NoteSessionGone(Guid sessionId, DateTime? generation) =>
        NoteSessionGone(sessionId, generation);

    void IPhoneHomeRecoveryConnection.NoteSessionConfirmed(Guid sessionId) => NoteSessionConfirmed(sessionId);

    PhoneHomeActiveObserver? IPhoneHomeRecoveryConnection.TakeSlowWarning() => Diagnostics.TakeSlowWarning();

    string IPhoneHomeRecoveryConnection.DiagnosticsJson() =>
        System.Text.Json.JsonSerializer.Serialize(Diagnostics.Snapshot(), PhoneHomeFraming.Json);

    void IPhoneHomeRecoveryConnection.ObservePhase(int worker, Guid sessionId, string eventName, string phase) =>
        Diagnostics.Phase(worker, sessionId, eventName, phase);

    Task IPhoneHomeRecoveryConnection.ObserveEventsAsync(int concurrency,
        Func<int, string?, SessionRunnerEvent, CancellationToken, Task> observe,
        Action<string?, Exception> failed, CancellationToken ct) =>
        new PhoneHomeEventScheduler(this, concurrency,
            (worker, item, parsed, token) => observe(worker, item.Frame.EventName, parsed, token),
            (item, error) => failed(item.Frame.EventName, error)).RunAsync(ct);

    public ChannelReader<PhoneHomeQueuedEvent> Events => _events.Reader;

    // Hold the ready key, never a worker. Registration and release share the gate so
    // a live frame racing the last commit either schedules itself or gets one wake.
    void IPhoneHomeRecoveryConnection.BeginCatchUp()
    {
        lock (_accountGate) _recoveringOutputs ??= [];
    }

    void IPhoneHomeRecoveryConnection.HoldSession(Guid id)
    {
        lock (_accountGate) _held[id] = null;
    }

    internal void ScheduleWhenRecovered(Guid id, ChannelWriter<Guid> ready)
    {
        lock (_accountGate)
        {
            if (_held.ContainsKey(id)) _held[id] = ready;
            else ready.TryWrite(id);
        }
    }

    void IPhoneHomeRecoveryConnection.ReleaseSession(Guid id)
    {
        lock (_accountGate)
        {
            if (_recoveringOutputs is not null) _replayed.Add(id);
            if (_held.Remove(id, out var ready)) ready?.TryWrite(id);
        }
    }

    void IPhoneHomeRecoveryConnection.EndCatchUp()
    {
        lock (_accountGate)
        {
            // A whole-attempt budget can leave sessions unverified (CARD-1964).
            foreach (var (id, ready) in _held) ready?.TryWrite(id);
            _held.Clear();
            _replayed.Clear();
            _recoveringOutputs = null;
        }
    }
    public int InFlight => Volatile.Read(ref _inFlight);
    public int PendingEvents => Volatile.Read(ref _pendingEvents);
    public int PendingEventBytes => Volatile.Read(ref _pendingEventBytes);
    internal long ReceivedEvents => Interlocked.Read(ref _receivedEvents);
    internal long ReceivedPayloadBytes => Interlocked.Read(ref _receivedPayloadBytes);

    /// <summary>Requests still waiting for a reply; a dispose fails each of them.</summary>
    internal int PendingWaiters => _waiters.Count;

    /// <summary>CARD-0679 D-1: the first reason recorded for this connection's end, or null while it lives.</summary>
    public string? LastDisconnectReason => Volatile.Read(ref _disconnectReason);

    /// <summary>CARD-0679 D-1: when <see cref="LastDisconnectReason"/> was recorded.</summary>
    public DateTimeOffset? LastDisconnectAtUtc
    {
        get
        {
            lock (_disconnectGate)
                return _disconnectAtUtc;
        }
    }

    /// <summary>
    /// CARD-0679 D-1/D-10: how long the last recovery List took, in milliseconds; null until the
    /// recovery pump records one.
    /// </summary>
    public long? LastCatchUpMs { get; set; }

    // CARD-0679 D-10: what this connection knows the runner holds live. Every change takes a stamp,
    // so a List sent before a launch ack or an exit does not undo them. An exit leaves a tombstone
    // for its generation, so neither a late ack nor a List brings that generation back (review
    // 57fa2e6a: the exit event can be pumped before the ack's continuation runs). Tombstones last
    // as long as this connection, the only inventory a reply on it can write, so no continuation is
    // late enough to outlive one (review 87af1bf6: a ten-minute tombstone could). Each live entry
    // keeps when the runner last confirmed it, so a cache no List refreshes ages out of "live" into
    // "unknown" instead of vouching for a lost session for as long as heartbeats hold the lease.
    private readonly object _inventoryGate = new();
    private readonly Dictionary<Guid, InventoryEntry> _inventory = new();
    private readonly Dictionary<Guid, Tombstone> _tombstones = new();
    private long _inventoryStamp;

    /// <summary>
    /// CARD-0679 D-10: the sessions the runner last reported Running/Starting, kept current by the
    /// recovery pump's List, launch acks, events, exits and kills. An entry no List, ack or event
    /// confirmed within <paramref name="maxAge"/> is left out; null is no age bound. Read without
    /// an RPC.
    /// </summary>
    public IReadOnlyCollection<Guid> KnownLiveSessions(TimeSpan? maxAge = null)
    {
        var now = Clock.GetUtcNow();
        lock (_inventoryGate)
        {
            return _inventory
                .Where(entry => maxAge is not { } age || now - entry.Value.ConfirmedAt <= age)
                .Select(entry => entry.Key)
                .ToArray();
        }
    }

    /// <summary>
    /// CARD-0679 (review 87af1bf6): the entries <see cref="KnownLiveSessions"/> leaves out for age
    /// (none when <paramref name="maxAge"/> is null). Not confirmed live, and not seen to end
    /// either: the directory reports them as unknown.
    /// </summary>
    public IReadOnlyCollection<Guid> UnconfirmedSessions(TimeSpan? maxAge)
    {
        var now = Clock.GetUtcNow();
        lock (_inventoryGate)
        {
            return _inventory
                .Where(entry => maxAge is { } age && now - entry.Value.ConfirmedAt > age)
                .Select(entry => entry.Key)
                .ToArray();
        }
    }

    /// <summary>
    /// CARD-0679 D-10: call before sending a request whose answer updates the inventory (the List,
    /// a Launch); pass the result with that answer, so changes seen after it outrank the answer.
    /// </summary>
    internal long BeginInventoryRead() => Interlocked.Increment(ref _inventoryStamp);

    /// <summary>
    /// CARD-0679 D-10: the runner's List is the inventory, except for sessions whose launch ack,
    /// exit or kill arrived after <paramref name="readStamp"/> (those are newer than the List) and
    /// generations an exit already ended. A listed session counts as confirmed now.
    /// </summary>
    internal void ReplaceKnownLiveSessions(IEnumerable<(Guid SessionId, DateTime? Generation)> live, long readStamp)
    {
        var now = Clock.GetUtcNow();
        List<Guid>? ended = null;
        lock (_inventoryGate)
        {
            var listed = new HashSet<Guid>();
            foreach (var (id, generation) in live)
            {
                if (Ended(id, generation, readStamp))
                    continue;
                listed.Add(id);
                if (_inventory.TryGetValue(id, out var current) && current.Stamp > readStamp)
                    continue;
                _inventory[id] = new InventoryEntry(generation, readStamp, now);
            }

            foreach (var (id, entry) in _inventory.ToArray())
            {
                // Absent from a List sent after this entry last changed: the List is the truth for it.
                if (entry.Stamp <= readStamp && !listed.Contains(id))
                {
                    _inventory.Remove(id);
                    (ended ??= new()).Add(id);
                }
            }
        }

        if (ended is not null)
        {
            foreach (var id in ended)
                PtyReads.Forget(id);
        }
    }

    /// <summary>
    /// CARD-0679 D-10: the runner acknowledged a launch of <paramref name="generation"/>;
    /// <paramref name="requestStamp"/> was taken before the Launch was sent. An ack for a
    /// generation whose exit was already seen changes nothing. Returns whether it was recorded.
    /// </summary>
    internal bool NoteSessionLive(Guid sessionId, DateTime? generation, long requestStamp)
    {
        lock (_inventoryGate)
        {
            if (Ended(sessionId, generation, requestStamp))
                return false;
            _inventory[sessionId] = new InventoryEntry(
                generation, Interlocked.Increment(ref _inventoryStamp), Clock.GetUtcNow());
            return true;
        }
    }

    /// <summary>
    /// CARD-0679 D-10: the runner reported <paramref name="sessionId"/>'s <paramref name="generation"/>
    /// exited or killed (null: an older runner that does not say which). A live entry of a newer
    /// generation stays; the tombstone is left either way.
    /// </summary>
    internal void NoteSessionGone(Guid sessionId, DateTime? generation)
    {
        var stillLive = false;
        lock (_inventoryGate)
        {
            var stamp = Interlocked.Increment(ref _inventoryStamp);
            var ended = generation;
            if (_tombstones.TryGetValue(sessionId, out var prior)
                && prior.Generation is { } priorGeneration && generation is { } exitGeneration
                && SessionGeneration.Compare(priorGeneration, exitGeneration) > 0)
                ended = priorGeneration;
            _tombstones[sessionId] = new Tombstone(ended, stamp);

            if (_inventory.TryGetValue(sessionId, out var entry)
                && !(entry.Generation is { } liveGeneration && generation is { } goneGeneration
                    && SessionGeneration.Compare(liveGeneration, goneGeneration) > 0))
                _inventory.Remove(sessionId);
            stillLive = _inventory.ContainsKey(sessionId);
        }

        // A newer generation that stayed keeps its body. Anything else has ended.
        if (!stillLive)
            PtyReads.Forget(sessionId);
    }

    /// <summary>CARD-0679 D-10: an event from <paramref name="sessionId"/> confirms it is still live.</summary>
    internal void NoteSessionConfirmed(Guid sessionId)
    {
        lock (_inventoryGate)
        {
            if (_inventory.TryGetValue(sessionId, out var entry))
                _inventory[sessionId] = entry with { ConfirmedAt = Clock.GetUtcNow() };
        }
    }

    /// <summary>
    /// Whether an exit already ended this <paramref name="generation"/>. With both generations
    /// known it is the older-or-equal test; otherwise an exit seen after <paramref name="stamp"/>
    /// (after the request was sent) outranks the answer. Callers hold the gate.
    /// </summary>
    private bool Ended(Guid sessionId, DateTime? generation, long stamp)
    {
        if (!_tombstones.TryGetValue(sessionId, out var tombstone))
            return false;
        if (tombstone.Generation is { } ended && generation is { } answered)
            return SessionGeneration.Compare(answered, ended) <= 0;
        return tombstone.Stamp > stamp;
    }

    private readonly record struct InventoryEntry(DateTime? Generation, long Stamp, DateTimeOffset ConfirmedAt);

    private readonly record struct Tombstone(DateTime? Generation, long Stamp);

    /// <summary>
    /// CARD-0679 D-1: records why this connection ended. The first writer wins, so the route's
    /// classified reason is not overwritten by a later generic one. Returns false when a reason
    /// was already recorded.
    /// </summary>
    internal bool TryRecordDisconnect(string reason)
    {
        lock (_disconnectGate)
        {
            if (_disconnectReason is not null)
                return false;
            _disconnectAtUtc = Clock.GetUtcNow();
            Volatile.Write(ref _disconnectReason, reason);
            return true;
        }
    }

    public void NoteHeartbeat(DateTimeOffset at) => LastHeartbeatUtc = at;

    public bool IsLeaseExpired(TimeSpan lease) =>
        Clock.GetUtcNow() - LastHeartbeatUtc > lease;

    // A mirror fetches a branch from origin and adds a worktree on the runner, so it gets far more
    // room than a control request; everything else is an in-memory runner operation.
    internal static TimeSpan RequestTimeoutFor(PhoneHomeOperation operation) => operation switch
    {
        PhoneHomeOperation.WorkspaceMirror or PhoneHomeOperation.WorkspaceRemove => TimeSpan.FromMinutes(5),
        // CARD-0824 S1: a release or cold reset runs git under the runner's mutation lock.
        PhoneHomeOperation.WorkspaceSlotRelease or PhoneHomeOperation.WorkspaceSlotColdReset
            or PhoneHomeOperation.WorkspaceSlotQuarantineRelease or PhoneHomeOperation.WorkspaceSlotReleaseTerminal => TimeSpan.FromMinutes(5),
        // The runner bounds the push child at 60 s; allow transport and the mutation queue room
        // to return its receipt inside settlement's 120 s budget.
        PhoneHomeOperation.WorkspacePublish => TimeSpan.FromSeconds(90),
        PhoneHomeOperation.Launch or PhoneHomeOperation.LaunchPlatformConstrained => PhoneHomeProtocol.LaunchTimeout,
        // Workspace mutation can occupy the runner's command lock for five minutes.
        // Keep the waiter until that lock can release and the persisted value is confirmed.
        PhoneHomeOperation.SetCapacity => TimeSpan.FromMinutes(6),
        // CARD-0824 S2: a few git reads and two update-refs, queued behind the same command lock.
        PhoneHomeOperation.WorkspaceBranchRefsDelete => TimeSpan.FromMinutes(6),
        // CARD-1677: phase A waits for the runner's command lock, phase B removes a multi-GiB tree.
        PhoneHomeOperation.WorkspaceRetain => TimeSpan.FromMinutes(6),
        // CARD-1677 S2: the runner starts no removal past its 10-minute budget; allow the one in flight to finish.
        PhoneHomeOperation.TempSweep => TimeSpan.FromMinutes(15),
        _ => TimeSpan.FromSeconds(60),
    };

    public Task<PhoneHomeFrame> RequestAsync(PhoneHomeOperation operation, object? payload, CancellationToken ct)
        => RequestAsync(operation, payload, beforeWrite: null, ct);

    internal Task<PhoneHomeFrame> RequestReceiptTranscriptAsync(object payload, CancellationToken ct) =>
        RequestAsync(PhoneHomeOperation.Transcript, payload, beforeWrite: null, receiptTranscript: true, ct);

    /// <param name="beforeWrite">CARD-0824 S4a round 3 Review B-2: read once the send gate is held, last before the
    /// frame is written. A non-null answer writes nothing and throws <see cref="PhoneHomeRequestRefusedException"/>.</param>
    public Task<PhoneHomeFrame> RequestAsync(PhoneHomeOperation operation, object? payload,
        Func<CancellationToken, ValueTask<string?>>? beforeWrite, CancellationToken ct) =>
        RequestAsync(operation, payload, beforeWrite, receiptTranscript: false, ct);

    private async Task<PhoneHomeFrame> RequestAsync(PhoneHomeOperation operation, object? payload,
        Func<CancellationToken, ValueTask<string?>>? beforeWrite, bool receiptTranscript, CancellationToken ct)
    {
        // CARD-0679 D-5: a request on a connection that already closed is a typed transport loss,
        // not a raw WebSocketException from the send. Every throw before the frame is written is
        // the never-sent code; only a waiter the close finds after its write is in flight.
        if (Volatile.Read(ref _closedReason) is not null || _socket.State != WebSocketState.Open)
            throw ClosedBeforeSend(operation, Volatile.Read(ref _closedReason) ?? $"socket {_socket.State}");
        if (!DispatchEligible && operation is PhoneHomeOperation.Launch or PhoneHomeOperation.LaunchPlatformConstrained or PhoneHomeOperation.Input
            or PhoneHomeOperation.ConditionalInput or PhoneHomeOperation.KillGeneration
            or PhoneHomeOperation.ClearBuffer or PhoneHomeOperation.Resize)
            throw new InvalidOperationException(Antiphon.Server.Application.Services.PhoneHomeTransportLoss.NotDispatchEligibleMessage);
        // CARD-2786: never a kill. It ends the requests that wait for a stuck session.
        if (Volatile.Read(ref _inFlight) >= _limits.MaxInFlightRequests && operation != PhoneHomeOperation.KillGeneration)
            throw new PhoneHomeTransportException(PhoneHomeProblemTypes.RequestLimit, "In-flight request limit reached.");

        var id = Guid.NewGuid();
        var waiter = new Waiter(operation,
            new TaskCompletionSource<PhoneHomeFrame>(TaskCreationOptions.RunContinuationsAsynchronously), receiptTranscript);
        _waiters[id] = waiter;
        // A dispose that ran between the check above and the registration never saw this waiter.
        if (Volatile.Read(ref _closedReason) is { } raced && _waiters.TryRemove(id, out _))
            throw ClosedBeforeSend(operation, raced);
        Interlocked.Increment(ref _inFlight);
        var frame = new PhoneHomeFrame(
            PhoneHomeFrameKind.Request, Epoch, id, operation,
            payload is null ? null : JsonSerializer.SerializeToElement(payload, PhoneHomeFraming.Json));
        try
        {
            var written = false;
            try
            {
                await _send.WaitAsync(ct);
                try
                {
                    if (beforeWrite is not null && await beforeWrite(ct) is { } refused)
                        throw new PhoneHomeRequestRefusedException(operation, refused);
                    await PhoneHomeFraming.WriteFrameAsync(_socket, frame, _limits.MaxMessageUtf8Bytes, ct);
                    written = true;
                }
                finally
                {
                    _send.Release();
                }
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
            {
                // A close can dispose the send gate between a completed write and its Release: that
                // frame left, so it is in flight, never the never-sent code the queue refunds.
                var closedReason = Volatile.Read(ref _closedReason) ?? $"send failed: {ex.GetType().Name}";
                throw written ? ClosedInFlight(operation, closedReason) : ClosedBeforeSend(operation, closedReason);
            }

            // CARD-0629: this used to wait on Timeout.Infinite. A runner that never answers one
            // request (seen live on 2026-09-23: a WorkspaceMirror to server2) then froze the caller
            // forever — and the dispatcher's tick is serial, so one silent reply stopped dispatch
            // fleet-wide for hours while holding a claim transaction open. Bound every request.
            var timeout = RequestTimeoutFor(operation);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var completed = await Task.WhenAny(waiter.Reply.Task, Task.Delay(timeout, Clock, linked.Token));
            linked.Cancel(); // release the delay timer on the success path
            if (completed != waiter.Reply.Task)
            {
                _waiters.TryRemove(id, out _);
                ct.ThrowIfCancellationRequested();
                throw new PhoneHomeTransportException(
                    PhoneHomeProblemTypes.RequestTimeout,
                    $"Runner did not reply to {operation} within {timeout.TotalSeconds:0}s.");
            }

            var result = await waiter.Reply.Task;
            if (result.Epoch != Epoch)
                throw new PhoneHomeTransportException(PhoneHomeProblemTypes.StaleEpoch, "Stale epoch reply.");
            return result;
        }
        catch
        {
            _waiters.TryRemove(id, out _);
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    public async Task ReceiveLoopAsync(CancellationToken ct, ILogger? logger = null)
    {
        Interlocked.Exchange(ref _receiveLoopRunning, 1);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _creditStop.Token);
        Task? receiving = null;
        Task? watchdog = null;
        try
        {
            if (HeartbeatDeadline is { } deadline && deadline > TimeSpan.Zero)
                watchdog = HeartbeatDeadlineLoopAsync(deadline, stop.Token);
            if (EventWindow is null)
            {
                await ReceiveLoopCoreAsync(ct, logger);
                return;
            }
            _creditWriter = Task.Run(() => CreditWriterAsync(stop.Token), CancellationToken.None);
            receiving = ReceiveLoopCoreAsync(ct, logger);
            var racers = new List<Task> { receiving, _creditWriter };
            if (watchdog is not null)
                racers.Add(watchdog);
            if (await Task.WhenAny(racers) == _creditWriter)
            {
                if (!receiving.IsCompleted)
                    TryAbortSocket(IsIntentionalWriterStop());
                await _creditWriter;
            }
            await receiving;
        }
        finally
        {
            stop.Cancel();
            if (watchdog is not null)
                try { await watchdog; }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch { /* the receive path owns the socket fault */ }
            if (_creditWriter is not null)
                try { await _creditWriter; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch { /* the owning receive path classifies the writer fault */ }
            if (receiving is { IsCompleted: false })
            {
                var aborted = TryAbortSocket(IsIntentionalWriterStop());
                var observed = ObserveReceiveCompletionAsync(receiving);
                // If Abort failed, let retirement dispose the socket and release the read.
                if (aborted)
                    await observed;
            }
            Interlocked.Exchange(ref _receiveLoopRunning, 0);
        }
    }

    private bool IsIntentionalWriterStop() =>
        _creditWriter?.IsCanceled == true && _creditStop.IsCancellationRequested
        && IsIntentionalRetirement(Volatile.Read(ref _closedReason));

    private static async Task ObserveReceiveCompletionAsync(Task receiving) =>
        await receiving.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    /// <summary>
    /// CARD-2398. Silence since the last heartbeat aborts the socket. The wait counter moves
    /// only after the delay timer exists. The disconnect reason is written before the abort.
    /// </summary>
    private async Task HeartbeatDeadlineLoopAsync(TimeSpan deadline, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _socket.State == WebSocketState.Open)
        {
            var elapsed = Clock.GetUtcNow() - LastHeartbeatUtc;
            if (elapsed >= deadline)
            {
                TryRecordDisconnect("heartbeat_deadline");
                TryAbortSocket(intentional: false);
                return;
            }

            var wait = Task.Delay(deadline - elapsed, Clock, ct);
            Interlocked.Increment(ref _heartbeatDeadlineWaits);
            try
            {
                await wait;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task WriteHeartbeatAckAsync(PhoneHomeFrame heartbeat, CancellationToken ct)
    {
        await _send.WaitAsync(ct);
        try
        {
            await PhoneHomeFraming.WriteFrameAsync(_socket,
                new PhoneHomeFrame(PhoneHomeFrameKind.HeartbeatAck, heartbeat.Epoch, heartbeat.RequestId),
                _limits.MaxMessageUtf8Bytes, ct);
        }
        finally
        {
            _send.Release();
        }
    }

    private async Task ReceiveLoopCoreAsync(CancellationToken ct, ILogger? logger)
    {
        // A stale Result can be drained from its header without ever reaching the decoded frame check.
        var warnedWrongEpoch = false;
        bool WrongEpoch(long received, PhoneHomeFrameKind kind)
        {
            if (received == Epoch)
                return false;
            if (!warnedWrongEpoch)
            {
                warnedWrongEpoch = true;
                logger?.LogWarning(
                    "Phone-home {RunnerId} dropped runner-to-server frame with wrong epoch expected={ExpectedEpoch} received={ReceivedEpoch} kind={Kind}",
                    RunnerId, Epoch, received, kind);
            }
            return true;
        }

        PhoneHomeResultDisposition ClassifyResult(long epoch, Guid requestId)
        {
            // Cancellation can still win after admission. Only final delivery removes a live waiter here.
            if (WrongEpoch(epoch, PhoneHomeFrameKind.Result) || !_waiters.TryGetValue(requestId, out var waiter))
                return PhoneHomeResultDisposition.Drain;
            return waiter.ReceiptTranscript ? PhoneHomeResultDisposition.Receipt : PhoneHomeResultDisposition.Decode;
        }

        Func<long, Guid, PhoneHomeResultDisposition> classifyResult = ClassifyResult;
        while (!ct.IsCancellationRequested && _socket.State == WebSocketState.Open)
        {
            var frame = await PhoneHomeFraming.ReadFrameAsync(_socket, _limits.MaxMessageUtf8Bytes, classifyResult, ct);
            if (frame is null)
                break;
            if (WrongEpoch(frame.Epoch, frame.Kind))
                continue;
            if (frame.Kind == PhoneHomeFrameKind.Heartbeat)
            {
                NoteHeartbeat(Clock.GetUtcNow());
                if (HeartbeatDeadline is { } active && active > TimeSpan.Zero)
                    await WriteHeartbeatAckAsync(frame, ct);
                var reported = frame.Payload?.Deserialize<PhoneHomeCapacityHeartbeat>(PhoneHomeFraming.Json);
                _workspaceSlotPool = reported?.WorkspaceSlotPool;
                _workspaceSlotTransitions = reported?.WorkspaceSlotTransitions;
                // Omission clears this epoch's observation. A learned method keeps the ping time.
                var sample = reported?.Herdr;
                if (sample is null || _herdr is not { } prior || sample.ObservedAtUtc >= prior.ObservedAtUtc)
                    _herdr = sample;
                // A timed-out capacity reply can arrive after the runner persisted its new value.
                // Its next heartbeat is the runner's durable authority, bounded by this entry.
                if (frame.Payload is not null)
                {
                    ProducerPressure = reported?.EventPressure;
                    if (reported?.CodexCli is { } cli) _codexCliObserved?.Invoke(this, cli);
                    if (reported?.RepositoryMaintenance is { } maintenance)
                        _repositoryMaintenanceObserved?.Invoke(this, maintenance);
                    if (reported?.HostStats is { } stats)
                        _hostStatsObserved?.Invoke(this, stats);
                    if (reported is { Capacity: >= 1 } && reported.Capacity <= _maxCapacity
                        && reported.Capacity != Capacity)
                    {
                        var oldCapacity = Capacity;
                        SetCapacity(reported.Capacity);
                        if (_capacityReconciled is not null)
                            _ = Task.Run(() => RecordCapacityReconciliationAsync(
                                oldCapacity, reported.Capacity, logger, ct), CancellationToken.None);
                    }
                }
                continue;
            }

            if (frame.Kind is PhoneHomeFrameKind.Result or PhoneHomeFrameKind.Error)
            {
                if (_waiters.TryRemove(frame.RequestId, out var waiter))
                    waiter.Reply.TrySetResult(frame);
                continue;
            }

            if (frame.Kind == PhoneHomeFrameKind.Event)
            {
                if (frame.EventName == SessionRunnerEventNames.SessionTranscript
                    && frame.Payload is { ValueKind: JsonValueKind.Array } batch)
                {
                    if (_socket.SubProtocol != PhoneHomeEventPayload.TranscriptProtocol
                        || batch.GetArrayLength() is < 2 or > PhoneHomeEventPayload.MaxBatchRecords
                        || PhoneHomeEventPayload.Measure(batch) > PhoneHomeEventPayload.MaxBatchBytes)
                        throw new JsonException("Invalid phone-home transcript batch.");
                    foreach (var row in batch.EnumerateArray())
                        AdmitEvent(frame with { Payload = row }, logger);
                }
                else
                    AdmitEvent(frame, logger);
            }
        }
    }

    private void AdmitEvent(PhoneHomeFrame frame, ILogger? logger)
    {
        var size = PhoneHomeEventPayload.Measure(frame.Payload);
        PhoneHomeQueuedEvent item;
        lock (_accountGate)
        {
            var countFull = _pendingEvents >= _limits.MaxPendingEvents;
            var bytesFull = (long)_pendingEventBytes + size > _limits.MaxPendingEventBytes;
            // Screen paints are replaceable from Snapshot. Until a session is replayed
            // reserve at most one, and leave room for durable frames. A discarded
            // paint is consumed at ingress, including both negotiated credits.
            // A replayed session is observed at once, and its output carries agent mentions.
            Guid? paint = null;
            if (_recoveringOutputs is { } outputs && frame.EventName == SessionRunnerEventNames.SessionOutput
                && frame.Payload is { ValueKind: JsonValueKind.Object } payload
                && payload.TryGetProperty("sessionId", out var value) && value.ValueKind == JsonValueKind.String
                && value.TryGetGuid(out var id))
            {
                var replayed = _replayed.Contains(id);
                if (_pendingEvents >= _limits.MaxPendingEvents / 2 || bytesFull
                    || _pendingEventBytes >= _limits.MaxPendingEventBytes / 2 || !replayed && !outputs.Add(id))
                {
                    RecordReceived(frame, size);
                    RecordReleased(frame, size);
                    OnEventReleased(true);
                    return;
                }
                paint = replayed ? null : id;
            }
            if (countFull || bytesFull)
            {
                OverflowAt = new(SnapshotUnderLock(), size, countFull && bytesFull ? "count+bytes" : countFull ? "count" : "bytes");
                throw new PhoneHomeTransportException(PhoneHomeProblemTypes.EventOverflow, "Pending live events overflowed.");
            }
            _pendingEvents++;
            _pendingEventBytes += size;
            RecordReceived(frame, size);
            item = new(frame, size, Clock.GetTimestamp(), ReleaseEvent) { RecoveryOutput = paint };
            item.Node = _pending.AddLast(item);
        }
        if (logger is not null) WarnHighWater(logger);
        if (!_events.Writer.TryWrite(item)) item.Abandon();
    }

    private async Task RecordCapacityReconciliationAsync(
        int oldCapacity, int capacity, ILogger? logger, CancellationToken ct)
    {
        try
        {
            await _capacityReconciled!(RunnerId, oldCapacity, capacity, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The connection ended before its audit write completed.
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex,
                "Runner {RunnerId} capacity {OldCapacity} -> {Capacity} heartbeat audit failed",
                RunnerId, oldCapacity, capacity);
        }
    }

    /// <summary>
    /// CARD-0679 D-1: the backlog is visible before the overflow closes the socket. Warned once
    /// per connection at 50% and once at 90% of the event or byte cap, whichever is fuller.
    /// </summary>
    private void WarnHighWater(ILogger logger)
    {
        var snapshot = AccountingSnapshot();
        var events = snapshot.PendingEvents;
        var bytes = snapshot.PendingEventBytes;
        var fill = Math.Max(
            (double)events / _limits.MaxPendingEvents,
            (double)bytes / _limits.MaxPendingEventBytes);
        int percent;
        if (fill >= 0.9 && !_warnedHigh)
        {
            _warnedHigh = _warnedHalf = true;
            percent = 90;
        }
        else if (fill >= 0.5 && !_warnedHalf)
        {
            _warnedHalf = true;
            percent = 50;
        }
        else
        {
            return;
        }

        logger.LogWarning(
            "Phone-home connection {RunnerId} epoch {Epoch} pending live events passed {Percent}% of the cap: "
            + "{PendingEvents}/{MaxPendingEvents} events, {PendingEventBytes}/{MaxPendingEventBytes} bytes; "
            + "pump released {EventsPerSecond:0.0} events/s over the last 10s; oldestMs={OldestPendingMs} diagnostics={Diagnostics}",
            RunnerId, Epoch, percent, events, _limits.MaxPendingEvents, bytes, _limits.MaxPendingEventBytes,
            ReleasedEventsPerSecond(), snapshot.OldestPendingMs, JsonSerializer.Serialize(Diagnostics.Snapshot(), PhoneHomeFraming.Json));
    }

    /// <summary>CARD-0679 D-1: the pump's release rate over the last ten seconds.</summary>
    internal double ReleasedEventsPerSecond()
    {
        var now = Clock.GetUtcNow().ToUnixTimeSeconds();
        var total = 0;
        lock (_rateGate)
        {
            for (var i = 0; i < RateWindowSeconds; i++)
            {
                if (now - _releaseSecond[i] < RateWindowSeconds)
                    total += _releaseCount[i];
            }
        }

        return total / (double)RateWindowSeconds;
    }

    public PhoneHomeAccountingSnapshot AccountingSnapshot()
    {
        lock (_accountGate) return SnapshotUnderLock();
    }

    private PhoneHomeAccountingSnapshot SnapshotUnderLock() => new(
        _pendingEvents, _pendingEventBytes, _receivedEvents, _receivedPayloadBytes,
        _releasedEvents, _releasedPayloadBytes,
        _pending.First is { } oldest ? Clock.GetElapsedTime(oldest.Value.EnqueuedAt).TotalMilliseconds : 0);

    private void RecordReceived(PhoneHomeFrame frame, int size)
    {
        _receivedEvents = checked(_receivedEvents + 1);
        _receivedPayloadBytes = checked(_receivedPayloadBytes + size);
        Diagnostics.Admitted(frame.EventName, size);
    }

    private void RecordReleased(PhoneHomeFrame frame, int size)
    {
        _releasedEvents = checked(_releasedEvents + 1);
        _releasedPayloadBytes = checked(_releasedPayloadBytes + size);
        Diagnostics.Released(frame.EventName, size);
    }

    private void ReleaseEvent(PhoneHomeQueuedEvent item, bool observed)
    {
        lock (_accountGate)
        {
            _pending.Remove(item.Node!);
            _pendingEvents--;
            _pendingEventBytes -= item.PayloadBytes;
            if (item.RecoveryOutput is { } id) _recoveringOutputs?.Remove(id);
            if (observed) RecordReleased(item.Frame, item.PayloadBytes);
            else Diagnostics.Released(item.Frame.EventName, item.PayloadBytes);
        }
        OnEventReleased(observed);
        var second = Clock.GetUtcNow().ToUnixTimeSeconds();
        var slot = (int)(second % RateWindowSeconds);
        lock (_rateGate)
        {
            if (_releaseSecond[slot] != second)
            {
                _releaseSecond[slot] = second;
                _releaseCount[slot] = 0;
            }

            _releaseCount[slot]++;
        }
    }

    private void OnEventReleased(bool observed)
    {
        if (observed && EventWindow is not null && !_creditStop.IsCancellationRequested)
            _creditSignal.Writer.TryWrite(true);
    }

    private async Task CreditWriterAsync(CancellationToken ct)
    {
        await foreach (var signal in _creditSignal.Reader.ReadAllAsync(ct))
        {
            while (_creditSignal.Reader.TryRead(out _)) { }
            var snapshot = AccountingSnapshot();
            var frame = new PhoneHomeFrame(PhoneHomeFrameKind.EventWindow, Epoch, Guid.Empty,
                Payload: JsonSerializer.SerializeToElement(new PhoneHomeEventWindowUpdate(
                    snapshot.ReleasedEvents, snapshot.ReleasedPayloadBytes), PhoneHomeFraming.Json));
            await _send.WaitAsync(ct);
            try { await PhoneHomeFraming.WriteFrameAsync(_socket, frame, _limits.MaxMessageUtf8Bytes, ct); }
            finally { _send.Release(); }
            // A release during this send leaves a signal in the single pending slot.
        }
    }

    public ValueTask DisposeAsync() => DisposeAsync("dispose");

    /// <summary>
    /// CARD-0679 D-5: closing fails every request still waiting with a typed
    /// <see cref="PhoneHomeProblemTypes.ConnectionClosedInFlight"/> naming the runner, epoch, operation
    /// and <paramref name="reason"/>. It used to cancel them, and a cancellation reads as the caller's
    /// own token to every <c>catch (OperationCanceledException)</c> on the way up. A waiter is only
    /// ever awaited after its frame was written; a request whose write never happened throws
    /// <see cref="PhoneHomeProblemTypes.ConnectionClosedBeforeSend"/> itself, so the in-flight code
    /// is the conservative one (review 914a96fd D1: the runner may have acted).
    /// </summary>
    public async ValueTask DisposeAsync(string reason)
    {
        if (Interlocked.Exchange(ref _disposing, 1) != 0) { await _disposed.Task; return; }
        try
        {
            Interlocked.CompareExchange(ref _closedReason, reason, null);
            _closed.Cancel();
            _creditStop.Cancel();
            if (_creditWriter is not null) try { await _creditWriter; } catch { /* receive owns its failure */ }
            var closedReason = Volatile.Read(ref _closedReason) ?? reason;
            _events.Writer.TryComplete();
            while (_events.Reader.TryRead(out var unread)) unread.Abandon();
            foreach (var (id, waiter) in _waiters)
            {
                if (_waiters.TryRemove(id, out _))
                    waiter.Reply.TrySetException(ClosedInFlight(waiter.Operation, closedReason));
            }
            await CloseSocketAsync(reason);
            // A failed request continuation may still release its semaphore; no WaitHandle was allocated.
        }
        finally { _disposed.TrySetResult(); }
    }

    private async Task CloseSocketAsync(string reason)
    {
        var stopping = string.Equals(reason, "request_aborted", StringComparison.Ordinal);
        List<Exception>? failures = null;
        var level = LogLevel.Debug;
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var handshake = new CancellationTokenSource(
                    TimeSpan.FromSeconds(PhoneHomeProtocol.CloseHandshakeSeconds));
                try
                {
                    // CARD-0716: close output can send 1001 beside the endpoint's active receive.
                    // Once that receive has returned, CloseAsync reads the acknowledgement.
                    var status = stopping ? WebSocketCloseStatus.EndpointUnavailable : WebSocketCloseStatus.NormalClosure;
                    var description = stopping ? PhoneHomeCloseReasons.ServerStopping : "dispose";
                    if (Volatile.Read(ref _receiveLoopRunning) == 0)
                    {
                        await _socket.CloseAsync(status, description, handshake.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await _socket.CloseOutputAsync(status, description, handshake.Token).ConfigureAwait(false);
                        var deadline = DateTime.UtcNow.AddSeconds(PhoneHomeProtocol.CloseHandshakeSeconds);
                        while (DateTime.UtcNow < deadline
                            && _socket.State is WebSocketState.Open or WebSocketState.CloseSent
                            && !handshake.IsCancellationRequested)
                        {
                            await Task.Delay(50, handshake.Token).ConfigureAwait(false);
                        }
                    }
                }
                catch (Exception ex)
                {
                    RecordFailure(ex);
                }

                if (_socket.State is WebSocketState.Open or WebSocketState.CloseSent)
                    TryAbortSocket(IsIntentionalRetirement(reason));
            }
        }
        catch (Exception ex)
        {
            RecordFailure(ex);
        }

        // Abort can resume the close await inline. Join it asynchronously before reading
        // its faults and prevent later receive continuations from starting another Abort.
        Task? aborting;
        lock (_socketAbortGate)
        {
            _socketDisposalStarted = true;
            aborting = _abortingSocket?.Task;
        }
        if (aborting is not null)
            await aborting.ConfigureAwait(false);
        if (_abortFailures is { } abortFailures)
        {
            level = LogLevel.Warning;
            (failures ??= []).AddRange(abortFailures);
            _abortFailures = null;
        }

        try { _socket.Dispose(); }
        catch (Exception ex) { RecordFailure(ex); }

        if (failures is null)
            return;
        var failure = failures.Count == 1 ? failures[0] : new AggregateException(failures);
        if (_closeLogger is null)
            ExceptionDispatchInfo.Throw(failure);

        // The endpoint and the directory can race to dispose. Only the owner logs,
        // and it does so before waking the other caller.
        _closeLogger.Log(level, failure,
            "Failed to close phone-home runner {RunnerId} epoch {Epoch} ({Reason}): {ExceptionType}",
            RunnerId, Epoch, reason, string.Join(", ", failures.Select(ex => ex.GetType().Name)));

        void RecordFailure(Exception ex)
        {
            // Capture intent here: the fallback Abort may set it after a handshake fault.
            if (Volatile.Read(ref _intentionalAbort) == 0
                || ex is not (WebSocketException { WebSocketErrorCode: WebSocketError.InvalidState }
                    or OperationCanceledException or ObjectDisposedException))
                level = LogLevel.Warning;
            (failures ??= []).Add(ex);
        }
    }

    private static bool IsIntentionalRetirement(string? reason) =>
        reason is "superseded" or "request_aborted" or "dispose";

    private bool TryAbortSocket(bool intentional)
    {
        TaskCompletionSource completion;
        lock (_socketAbortGate)
        {
            if (_socketDisposalStarted || _abortingSocket is not null)
                return false;
            completion = _abortingSocket = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        Exception? failure = null;
        try
        {
            if (intentional)
                Interlocked.Exchange(ref _intentionalAbort, 1);
            _socket.Abort();
            return true;
        }
        catch (Exception ex)
        {
            failure = ex;
            return false;
        }
        finally
        {
            lock (_socketAbortGate)
            {
                if (failure is not null)
                    (_abortFailures ??= []).Add(failure);
                _abortingSocket = null;
            }
            completion.SetResult();
        }
    }

    private PhoneHomeTransportException ClosedBeforeSend(PhoneHomeOperation operation, string reason) =>
        new(PhoneHomeProblemTypes.ConnectionClosedBeforeSend,
            $"Phone-home connection to {RunnerId} (epoch {Epoch}) closed before {operation} was sent: {reason}");

    private PhoneHomeTransportException ClosedInFlight(PhoneHomeOperation operation, string reason) =>
        new(PhoneHomeProblemTypes.ConnectionClosedInFlight,
            $"Phone-home connection to {RunnerId} (epoch {Epoch}) closed while {operation} was in flight: {reason}");

    private sealed record Waiter(PhoneHomeOperation Operation,
        TaskCompletionSource<PhoneHomeFrame> Reply, bool ReceiptTranscript);
}
