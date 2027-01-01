using Antiphon.Observability;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.SessionRunner;

public sealed class PhoneHomeConnectionService : BackgroundService
{
    private const int MaxReconnectDelayMs = 30_000;
    private const int RegistrationRetryFloorMs = 1_000;
    private static readonly TimeSpan MaxVolumeWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan HeartbeatDeliveryMargin = TimeSpan.FromMilliseconds(500);

    private readonly PhoneHomeSettings _settings;
    private readonly RunnerCapacityState _capacity;
    private readonly IPhoneHomeAdoptionGate _adoption;
    private readonly PhoneHomeCommandDispatcher _dispatcher;
    private readonly SessionRunnerRuntime _runtime;
    private readonly IHttpClientFactory _httpFactory;
    private readonly TimeProvider _clock;
    private readonly ILogger<PhoneHomeConnectionService> _logger;
    private readonly Guid _bootId;
    private readonly LiveTiming? _timing;
    private readonly RunnerRepositoryMaintenance? _maintenance;
    private int _retiring;
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<PhoneHomeFrame>> _waiters = new();
    private long _epoch;
    private int _inFlight;

    public PhoneHomeConnectionService(
        IOptions<PhoneHomeSettings> settings,
        IPhoneHomeAdoptionGate adoption,
        PhoneHomeCommandDispatcher dispatcher,
        SessionRunnerRuntime runtime,
        IHttpClientFactory httpFactory,
        TimeProvider clock,
        ILogger<PhoneHomeConnectionService> logger,
        PhoneHomeProcessIdentity? identity = null,
        RunnerCapacityState? capacity = null,
        LiveTiming? timing = null,
        RunnerRepositoryMaintenance? maintenance = null)
    {
        _timing = timing;
        _maintenance = maintenance;
        _settings = settings.Value;
        _capacity = capacity ?? new RunnerCapacityState(_settings);
        _adoption = adoption;
        _dispatcher = dispatcher;
        _runtime = runtime;
        _httpFactory = httpFactory;
        _clock = clock;
        _logger = logger;
        _bootId = identity?.BootId ?? Guid.NewGuid();
    }

    internal int RegistrationAttempts { get; private set; }
    internal Random ReconnectRandom { get; init; } = Random.Shared;
    private readonly object _creditGate = new();
    private DateTimeOffset _creditUtc;
    private int _livenessEnded;
    private int _deadlineWaits;
    private int _acceptedFrames;

    internal DateTimeOffset HeartbeatCreditUtc
    {
        get { lock (_creditGate) return _creditUtc; }
    }

    /// <summary>Test seam. Incremented only after the deadline timer exists.</summary>
    internal int DeadlineWaitsStarted => Volatile.Read(ref _deadlineWaits);

    /// <summary>Test seam. Incremented after a frame has updated credit or been ignored.</summary>
    internal int AcceptedFrames => Volatile.Read(ref _acceptedFrames);
    public long Epoch => Interlocked.Read(ref _epoch);
    public int InFlight => Volatile.Read(ref _inFlight);
    private PhoneHomeEventWindow? _eventWindow;
    private ISessionRunnerEventLease? _subscription;
    public bool WaitingForEventCredit => _eventWindow?.Waiting == true;
    public PhoneHomeProducerPressure EventPressure => new(WaitingForEventCredit,
        _subscription?.PendingEvents ?? 0, _subscription?.PendingBytes ?? 0);

    /// <summary>
    /// Test seam. The socket is accepted before this connection subscribes, and a publish in
    /// that gap is delivered to nobody. <see cref="RunConnectedAsync"/> awaits this first.
    /// </summary>
    internal Task? BeforeEventSubscriptionForTest { get; set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_settings.Enabled)
            return;

        _settings.Validate();
        await _adoption.WaitAsync(stoppingToken);
        _dispatcher.SeedWorkspaceSlotTransitions();
        // CARD-0683: no connection's end stops a launch, so the runner's own stop must. At once, because
        // the last connection joins its requests; and again at the end, for a launch accepted meanwhile.
        using var stopping = stoppingToken.Register(() => _ = _dispatcher.EndLaunchesAsync());
        try { await RunConnectionsAsync(stoppingToken); }
        finally { await _dispatcher.EndLaunchesAsync(); }
    }

    private async Task RunConnectionsAsync(CancellationToken stoppingToken)
    {
        var backoff = _settings.ReconnectBackoffMs;
        while (!stoppingToken.IsCancellationRequested)
        {
            Exception? failure = null;
            try
            {
                var connectedFor = await RunConnectionAsync(stoppingToken);
                if (connectedFor.TotalMilliseconds >= _settings.ReconnectBackoffMaxMs)
                    backoff = _settings.ReconnectBackoffMs;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            // Equal jitter keeps consecutive short connections and failures from retrying in lockstep.
            // Reserve room for the server's busy hint and keep jitter even when a long hint is capped.
            var retryAfter = (failure as RegistrationDeferredException)?.RetryAfter;
            var maxJitterMs = Math.Min(backoff, MaxReconnectDelayMs - (retryAfter is null ? 0 : RegistrationRetryFloorMs));
            var delayMs = ReconnectRandom.NextInt64(Math.Max(1, maxJitterMs / 2), maxJitterMs + 1L);
            if (retryAfter is { } wait)
                delayMs += (long)Math.Min(Math.Ceiling(wait.TotalMilliseconds), MaxReconnectDelayMs - maxJitterMs);
            if (failure is not null)
            {
                var reason = PhoneHomeReconnectReason.Classify(failure, stoppingToken);
                if (reason.StartsWith("other:", StringComparison.Ordinal))
                {
                    _logger.LogWarning(
                        failure,
                        "Phone-home registration failed: reason={Reason} attempt={Attempt} backoffMs={Backoff}",
                        reason, RegistrationAttempts, delayMs);
                }
                else
                {
                    _logger.LogWarning(
                        "Phone-home registration failed: reason={Reason} attempt={Attempt} backoffMs={Backoff}",
                        reason, RegistrationAttempts, delayMs);
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(delayMs), _clock, stoppingToken);
            backoff = (int)Math.Min((long)backoff * 2, _settings.ReconnectBackoffMaxMs);
        }
    }

    private sealed class RegistrationDeferredException(TimeSpan retryAfter)
        : HttpRequestException("The server deferred runner registration.", null, HttpStatusCode.ServiceUnavailable)
    {
        public TimeSpan RetryAfter { get; } = retryAfter;
    }

    internal async Task<TimeSpan> RunConnectionAsync(CancellationToken ct)
    {
        using var registrationTiming = _timing?.BeginStartup(StartupOperation.RunnerRegistration);
        var storeId = PhoneHomeStoreIdentity.LoadOrCreate(_settings.StoreIdPath);
        var secret = await File.ReadAllTextAsync(_settings.SecretPath, ct);
        secret = secret.Trim();
        RegistrationAttempts++;
        using var http = _httpFactory.CreateClient(nameof(PhoneHomeConnectionService));
        http.Timeout = TimeSpan.FromSeconds(_settings.RegistrationTimeoutSeconds);
        http.BaseAddress = new Uri(_settings.ServerOrigin.TrimEnd('/') + "/");
        using var register = new HttpRequestMessage(HttpMethod.Post, PhoneHomeProtocol.RegisterPath.TrimStart('/'));
        register.Headers.TryAddWithoutValidation(PhoneHomeProtocol.SecretHeader, secret);
        register.Content = JsonContent.Create(new PhoneHomeRegistrationRequest(
            PhoneHomeProtocol.Version,
            _settings.RunnerId,
            _bootId,
            storeId,
            OperatingSystem.IsLinux() ? "linux" : "windows",
            _capacity.Capacity,
            // CARD-0604: the registration carries the capabilities DTO, so the server can report
            // the runner's platform, build and custody backend from its own registration rather
            // than from a separate Capabilities round trip the deploy row cannot make.
            _dispatcher.Capabilities()), options: PhoneHomeFraming.Json);
        using var registered = await http.SendAsync(register, ct);
        if (registered.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            var hint = registered.Headers.RetryAfter;
            var retryAfter = hint?.Delta ?? hint?.Date - _clock.GetUtcNow();
            if (retryAfter is { } wait && wait > TimeSpan.Zero)
                throw new RegistrationDeferredException(wait);
        }
        registered.EnsureSuccessStatusCode();
        var ticket = await registered.Content.ReadFromJsonAsync<PhoneHomeRegistrationResponse>(PhoneHomeFraming.Json, ct)
            ?? throw new InvalidOperationException("Empty registration response.");

        ticket.EventWindow?.Validate();
        PhoneHomeWireStream? wire = null;
        using var transport = new HttpMessageInvoker(new SocketsHttpHandler
        {
            UseCookies = false,
            PlaintextStreamFilter = (context, _) =>
                ValueTask.FromResult<Stream>(wire = new PhoneHomeWireStream(context.PlaintextStream)),
        });
        var ws = new ClientWebSocket();
        try
        {
            ws.Options.SetRequestHeader(PhoneHomeProtocol.TicketHeader, ticket.Ticket);
            ws.Options.CollectHttpResponseDetails = true;
            ws.Options.AddSubProtocol(PhoneHomeEventPayload.TranscriptProtocol);
            ws.Options.DangerousDeflateOptions = new WebSocketDeflateOptions
            {
                ClientContextTakeover = false,
                ServerContextTakeover = false,
            };
            var origin = new Uri(_settings.ServerOrigin);
            var wsScheme = origin.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";
            var connect = new Uri($"{wsScheme}://{origin.Authority}/api/session-runners/{Uri.EscapeDataString(_settings.RunnerId)}/connect");
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(_settings.ConnectTimeoutSeconds));
            await ws.ConnectAsync(connect, transport, connectCts.Token);
        }
        catch
        {
            ws.Dispose();
            throw;
        }
        // CARD-0604 CP-6a: the SERVER owns the epoch and handed it to us in the registration
        // response. Numbering our own connections here desynchronised the two counters the moment
        // either process restarted alone, and both receive loops silently dropped every frame that
        // did not match - the socket stayed open while heartbeats, requests and replies vanished.
        registrationTiming?.Complete();
        registrationTiming?.Dispose();
        var connectedAt = _clock.GetTimestamp();
        await RunConnectedAsync(ws, ticket, ct, wire);
        return _clock.GetElapsedTime(connectedAt);
    }

    internal Task RunConnectedAsync(WebSocket ws, PhoneHomeRegistrationResponse ticket, CancellationToken ct,
        PhoneHomeWireStream? wire = null)
    {
        var deadline = ticket.HeartbeatDeadlineSeconds is int seconds && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : (TimeSpan?)null;
        return RunConnectedAsync(ws, ticket.Epoch, ticket.EventWindow, deadline, ticket.MaxMessageUtf8Bytes, ct, wire);
    }

    /// <summary>
    /// One connected socket, from the server-owned epoch until the first of its receive,
    /// heartbeat, event, or armed-deadline loops ends. Split from <see cref="RunConnectionAsync"/>
    /// so a scripted socket can drive a connection's end without a registration round trip.
    /// </summary>
    internal Task RunConnectedAsync(WebSocket ws, long epoch, CancellationToken ct) =>
        RunConnectedAsync(ws, epoch, null, ct);

    internal Task RunConnectedAsync(WebSocket ws, long epoch, PhoneHomeEventWindowOptions? options, CancellationToken ct) =>
        RunConnectedAsync(ws, epoch, options, heartbeatDeadline: null, ct);

    // Scripted sockets without registration use symmetric limits.
    internal Task RunConnectedAsync(
        WebSocket ws, long epoch, PhoneHomeEventWindowOptions? options, TimeSpan? heartbeatDeadline, CancellationToken ct) =>
        RunConnectedAsync(ws, epoch, options, heartbeatDeadline, _settings.Limits.MaxMessageUtf8Bytes, ct);

    private async Task RunConnectedAsync(WebSocket ws, long epoch, PhoneHomeEventWindowOptions? options,
        TimeSpan? heartbeatDeadline, int? peerLimit, CancellationToken ct, PhoneHomeWireStream? wire = null)
    {
        if (BeforeEventSubscriptionForTest is { } subscriptionGate)
            await subscriptionGate.WaitAsync(ct);
        var window = options is null ? null : new PhoneHomeEventWindow(options);
        _eventWindow = window;
        Interlocked.Exchange(ref _epoch, epoch);
        var connectedAt = _clock.GetTimestamp();
        var deflate = ws is ClientWebSocket client
            && client.HttpResponseHeaders?.TryGetValue("Sec-WebSocket-Extensions", out var extensions) == true
            && extensions.Any(value => value.Contains("permessage-deflate", StringComparison.OrdinalIgnoreCase));
        _logger.LogInformation("Phone-home connection epoch={Epoch} connected (capacity {Capacity}) protocol={Protocol} deflate={Deflate}",
            epoch, _capacity.Capacity, ws.SubProtocol ?? "single", deflate);
        using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var overflow = false;
        var reader = _runtime.SubscribeBounded(
            _settings.Limits.MaxPendingEvents,
            _settings.Limits.MaxPendingEventBytes,
            () =>
            {
                overflow = true;
                connectionCts.Cancel();
            },
            connectionCts.Token);

        _subscription = reader as ISessionRunnerEventLease;
        var requests = new ConcurrentDictionary<Guid, Task>();
        var limit = _settings.Limits.MaxMessageUtf8Bytes;
        if (peerLimit is > 0) limit = Math.Min(limit, peerLimit.Value);
        var traffic = wire is null ? null : new PhoneHomeTraffic(wire, epoch, _clock, _logger);
        var writer = new PhoneHomeConnectionWriter(ws, limit, traffic) { CountOnlyPool = peerLimit is not > 0 };
        Interlocked.Exchange(ref _livenessEnded, 0);
        Interlocked.Exchange(ref _deadlineWaits, 0);
        Interlocked.Exchange(ref _acceptedFrames, 0);
        Task? liveness = null;
        if (heartbeatDeadline is { } deadline && deadline > TimeSpan.Zero)
        {
            lock (_creditGate)
                _creditUtc = _clock.GetUtcNow();
            liveness = LivenessLoopAsync(writer, deadline, connectionCts.Token);
        }

        var receive = ReceiveLoopAsync(writer, epoch, window, requests, connectionCts.Token);
        var heartbeat = HeartbeatLoopAsync(writer, epoch, heartbeatDeadline, connectionCts.Token);
        var events = EventLoopAsync(writer, epoch, reader, window, connectionCts.Token);
        var participants = new List<Task> { receive, heartbeat, events };
        if (liveness is not null)
            participants.Add(liveness);
        Task? ended = null;
        var pendingEvents = 0;
        var pendingBytes = 0;
        var inFlight = 0;
        WebSocketCloseStatus? peerClose = null;
        string? peerCloseDescription = null;
        try
        {
            ended = await Task.WhenAny(participants);
            // CARD-0679 D-4: measured before the cancel below closes the subscription, which
            // releases every event it still held.
            if (reader is ISessionRunnerEventLease lease)
            {
                pendingEvents = lease.PendingEvents;
                pendingBytes = lease.PendingBytes;
            }
            inFlight = InFlight;
            // CARD-0716 D-4: a close frame is the receive loop returning. Read the status before
            // dispose; a faulted loop has no close frame.
            if (ended == receive && receive.IsCompletedSuccessfully)
            {
                peerClose = ws.CloseStatus;
                peerCloseDescription = ws.CloseStatusDescription;
            }
        }
        finally
        {
            connectionCts.Cancel();
            CancelWaiters(epoch);
            // Cancellation releases a credit waiter before any socket disposal. The receive loop
            // stops adding request tasks before the request join is taken.
            try { await Task.WhenAll(participants); } catch { /* classified below */ }
            try { await Task.WhenAll(requests.Values); } catch { /* each dispatch logs its own fault */ }
            // CARD-0631 D-4: the close handshake goes through the writer's gate, so it never
            // overlaps a reply or heartbeat that is still being written.
            try { await writer.CloseAsync(WebSocketCloseStatus.NormalClosure,
                Volatile.Read(ref _retiring) != 0 ? PhoneHomeCloseReasons.Retiring
                : overflow ? PhoneHomeProblemTypes.EventOverflow : "disconnect"); }
            catch { /* closing a dropped socket */ }
            ws.Dispose();
            _eventWindow = null;
            _subscription = null;
        }

        // CARD-0679 D-4: one line per connection end, naming the loop that ended it. An overflow
        // cancels all three loops at once, so whichever finished first is incidental: the
        // subscription the events loop drains is what failed. CARD-2398: an armed abort does the
        // same to the other loops, so the flag, not which task won WhenAny, names liveness.
        var livenessEnded = Volatile.Read(ref _livenessEnded) != 0;
        var loop = livenessEnded ? "liveness"
            : overflow ? "events"
            : ended == receive ? "receive"
            : ended == heartbeat ? "heartbeat"
            : "events";
        var fault = ended switch
        {
            { IsFaulted: true, Exception: { } faulted } => $"{faulted.GetBaseException().GetType().Name}: {faulted.GetBaseException().Message}",
            { IsCanceled: true } => "cancelled",
            _ => "none",
        };
        var close = peerClose is { } status ? $"{status}:{peerCloseDescription}" : "none";
        var transport = ended is { IsFaulted: true, Exception: { } endedFault } ? FindWebSocket(endedFault) : null;
        if (transport is null)
        {
            _logger.LogInformation(
                "Phone-home connection ended: epoch={Epoch} loop={Loop} fault={Fault} overflow={Overflow} pending={PendingEvents} pendingBytes={PendingBytes} inFlight={InFlight} lifetimeMs={LifetimeMs} close={Close}",
                epoch, loop, fault, overflow ? "true" : "false", pendingEvents, pendingBytes, inFlight,
                (long)_clock.GetElapsedTime(connectedAt).TotalMilliseconds, close);
        }
        else
        {
            var described = PhoneHomeTransportFault.Describe(transport);
            _logger.LogInformation(
                "Phone-home connection ended: epoch={Epoch} loop={Loop} fault={Fault} overflow={Overflow} pending={PendingEvents} pendingBytes={PendingBytes} inFlight={InFlight} lifetimeMs={LifetimeMs} close={Close} wsError={WsError} socketError={SocketError}",
                epoch, loop, fault, overflow ? "true" : "false", pendingEvents, pendingBytes, inFlight,
                (long)_clock.GetElapsedTime(connectedAt).TotalMilliseconds, close, described.WsError, described.SocketError);
        }

        if (ended?.Exception?.GetBaseException() is PhoneHomeTransportException protocolFault) throw protocolFault;
        if (overflow)
            throw new PhoneHomeTransportException(PhoneHomeProblemTypes.EventOverflow, "Event hub overflow.");
    }

    /// <summary>
    /// CARD-0631: the receive pump for one connection. Reads frames from the writer's socket and
    /// hands each accepted request to <see cref="DispatchAndReplyAsync"/> off the read loop.
    /// </summary>
    internal Task ReceiveLoopAsync(PhoneHomeConnectionWriter writer, long epoch, CancellationToken ct) =>
        ReceiveLoopAsync(writer, epoch, null, new ConcurrentDictionary<Guid, Task>(), ct);

    private async Task ReceiveLoopAsync(PhoneHomeConnectionWriter writer, long epoch,
        PhoneHomeEventWindow? window, ConcurrentDictionary<Guid, Task> requests, CancellationToken ct)
    {
        var ws = writer.Socket;
        var warnedWrongEpoch = false;
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            var frame = await PhoneHomeFraming.ReadFrameAsync(ws, _settings.Limits.MaxMessageUtf8Bytes, ct);
            if (frame is null)
                break;
            if (frame.Kind == PhoneHomeFrameKind.HeartbeatAck && frame.Epoch == epoch)
            {
                lock (_creditGate)
                    _creditUtc = _clock.GetUtcNow();
            }

            Interlocked.Increment(ref _acceptedFrames);
            if (frame.Epoch != epoch)
            {
                if (!warnedWrongEpoch)
                {
                    warnedWrongEpoch = true;
                    _logger.LogWarning(
                        "Phone-home {RunnerId} dropped server-to-runner frame with wrong epoch expected={ExpectedEpoch} received={ReceivedEpoch} kind={Kind}",
                        _settings.RunnerId, epoch, frame.Epoch, frame.Kind);
                }
                continue;
            }
            if (frame.Kind == PhoneHomeFrameKind.HeartbeatAck)
                continue;
            if (frame.Kind == PhoneHomeFrameKind.EventWindow)
            {
                // An unsolicited kind never negotiates a window for a legacy connection.
                if (window is not null)
                {
                    if (frame.Payload is not { ValueKind: JsonValueKind.Object } payload
                        || !payload.TryGetProperty("releasedEvents", out var eventsValue)
                        || eventsValue.ValueKind != JsonValueKind.Number || !eventsValue.TryGetInt64(out var releasedEvents)
                        || !payload.TryGetProperty("releasedPayloadBytes", out var bytesValue)
                        || bytesValue.ValueKind != JsonValueKind.Number || !bytesValue.TryGetInt64(out var releasedBytes))
                        throw new PhoneHomeTransportException(PhoneHomeProblemTypes.EventWindowInvalid, "Malformed event-window update.");
                    window.Update(new(releasedEvents, releasedBytes));
                }
                continue;
            }
            if (frame.Kind is PhoneHomeFrameKind.Result or PhoneHomeFrameKind.Error)
            {
                if (_waiters.TryRemove(frame.RequestId, out var waiter))
                    waiter.TrySetResult(frame);
                Interlocked.Decrement(ref _inFlight);
                continue;
            }

            if (frame.Kind != PhoneHomeFrameKind.Request)
                continue;

            // CARD-2786: never a stop. It frees the requests that wait for a stuck session.
            if (Volatile.Read(ref _inFlight) >= _settings.Limits.MaxInFlightRequests
                && frame.Operation is PhoneHomeOperation.Launch or PhoneHomeOperation.LaunchPlatformConstrained or PhoneHomeOperation.Input
                    or PhoneHomeOperation.ConditionalInput or PhoneHomeOperation.ClearBuffer
                    or PhoneHomeOperation.Resize)
            {
                await SendRequestLimitAsync(writer, epoch, frame, ct);
                continue;
            }

            Interlocked.Increment(ref _inFlight);
            // CARD-0631 D-3: no scheduling token. A task cancelled before it starts would never
            // run its finally, and the increment above would leak for the life of the process.
            async Task RunAsync()
            {
                try
                {
                    await DispatchAndReplyAsync(writer, frame, epoch, ct);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Phone-home request {RequestId} ({Operation}) ended without a reply", frame.RequestId, frame.Operation);
                }
                finally
                {
                    Interlocked.Decrement(ref _inFlight);
                }
            }
            // CARD-2786: a resize starts here, in the order of the frames, because a later one replaces it.
            var task = frame.Operation == PhoneHomeOperation.Resize ? RunAsync() : Task.Run(RunAsync, CancellationToken.None);
            requests[frame.RequestId] = task;
            // Register removal after insertion, including synchronously completed work.
            _ = task.ContinueWith(_ => requests.TryRemove(frame.RequestId, out var removed),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// CARD-0631 D-2/D-3: dispatch one request and send exactly one reply through the
    /// connection's writer. A dispatch that throws - including a cancellation the connection did
    /// not ask for - is answered with the shared internal Error. Cancellation of the connection
    /// itself sends nothing: there is no one left to answer. A reply that cannot be sent is never
    /// followed by a second Error on the same transport; the connection is aborted instead, so
    /// the server observes the failure rather than a healthy socket that lost a reply.
    /// </summary>
    internal async Task DispatchAndReplyAsync(PhoneHomeConnectionWriter writer, PhoneHomeFrame frame, long epoch, CancellationToken ct)
    {
        var request = frame with { Epoch = epoch };
        PhoneHomeFrame reply;
        try
        {
            reply = await _dispatcher.DispatchAsync(request, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogDebug("Phone-home request {RequestId} ({Operation}) cancelled with its connection", frame.RequestId, frame.Operation);
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Phone-home request {RequestId} ({Operation}) failed in dispatch; replying with an error", frame.RequestId, frame.Operation);
            reply = PhoneHomeErrorFrames.Internal(request, ex, writer.MaxUtf8Bytes);
        }

        try
        {
            await writer.SendAsync(reply, ct);
            if (frame.Operation == PhoneHomeOperation.Retire && reply.Kind == PhoneHomeFrameKind.Result)
            {
                Volatile.Write(ref _retiring, 1);
                _dispatcher.NotifyRetireReplyWritten();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogDebug("Phone-home reply for {RequestId} ({Operation}) dropped: its connection ended", frame.RequestId, frame.Operation);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Phone-home reply for {RequestId} ({Operation}) could not be sent; aborting the connection", frame.RequestId, frame.Operation);
            writer.Abort();
        }
    }

    internal Task SendRequestLimitAsync(PhoneHomeConnectionWriter writer, long epoch, PhoneHomeFrame request, CancellationToken ct) =>
        writer.SendAsync(new PhoneHomeFrame(
            PhoneHomeFrameKind.Error, epoch, request.RequestId, request.Operation,
            ErrorCode: PhoneHomeProblemTypes.RequestLimit,
            ErrorDetail: "In-flight request limit reached.",
            StatusCode: 429), ct);

    internal Task SendHeartbeatAsync(PhoneHomeConnectionWriter writer, long epoch, CancellationToken ct) =>
        SendHeartbeatAsync(writer, epoch, MaxVolumeWait, ct);

    private async Task SendHeartbeatAsync(PhoneHomeConnectionWriter writer, long epoch, TimeSpan volumeWait, CancellationToken ct)
    {
        var pool = writer.CountOnlyPool
            ? _dispatcher.CommittedWorkspaceSlotPool
            : await _dispatcher.ObserveWorkspaceSlotPoolAsync(volumeWait, ct);
        await writer.SendAsync(new PhoneHomeFrame(PhoneHomeFrameKind.Heartbeat, epoch, Guid.NewGuid(),
            Payload: JsonSerializer.SerializeToElement(
                new PhoneHomeCapacityHeartbeat(_capacity.Capacity, _runtime.Codex.CliSnapshot, EventPressure,
                    _maintenance?.Last, _dispatcher.HeartbeatHostStats())
                {
                    Herdr = _runtime.Herdr.Observation,
                    WorkspaceSlotPool = pool,
                    WorkspaceSlotTransitions = _dispatcher.HeartbeatWorkspaceSlotTransitions(),
                }, PhoneHomeFraming.Json)), ct);
    }

    /// <summary>
    /// CARD-2398 D-3. A positive deadline arms one credit at connect. A same-epoch ack moves it.
    /// Silence through the deadline aborts and returns, so reconnect stays on the normal path.
    /// The wait counter moves only after the delay timer has been created.
    /// </summary>
    private async Task LivenessLoopAsync(PhoneHomeConnectionWriter writer, TimeSpan deadline, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && writer.Socket.State == WebSocketState.Open)
        {
            DateTimeOffset credit;
            lock (_creditGate)
                credit = _creditUtc;
            var elapsed = _clock.GetUtcNow() - credit;
            if (elapsed >= deadline)
            {
                Interlocked.Exchange(ref _livenessEnded, 1);
                writer.Abort();
                return;
            }

            var wait = Task.Delay(deadline - elapsed, _clock, ct);
            Interlocked.Increment(ref _deadlineWaits);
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

    private async Task HeartbeatLoopAsync(PhoneHomeConnectionWriter writer, long epoch, TimeSpan? deadline, CancellationToken ct)
    {
        var period = TimeSpan.FromSeconds(_settings.HeartbeatSeconds);
        while (!ct.IsCancellationRequested && writer.Socket.State == WebSocketState.Open)
        {
            var volumeWait = MaxVolumeWait;
            if (deadline is { } active && active > TimeSpan.Zero)
            {
                // Reserve delivery time even at the shortest cadence. A late wake or
                // missing ack can leave less time than the nominal period allows.
                var elapsed = _clock.GetUtcNow() - HeartbeatCreditUtc;
                var remaining = active - (elapsed > period ? elapsed : period) - HeartbeatDeliveryMargin;
                if (remaining < volumeWait) volumeWait = remaining;
            }
            await SendHeartbeatAsync(writer, epoch, volumeWait, ct);
            await Task.Delay(period, _clock, ct);
        }
    }

    internal Task EventLoopAsync(
        PhoneHomeConnectionWriter writer, long epoch, System.Threading.Channels.ChannelReader<RunnerServerSentEvent> reader, CancellationToken ct) =>
        EventLoopAsync(writer, epoch, reader, null, ct);

    private async Task EventLoopAsync(
        PhoneHomeConnectionWriter writer, long epoch, System.Threading.Channels.ChannelReader<RunnerServerSentEvent> reader,
        PhoneHomeEventWindow? window, CancellationToken ct)
    {
        var batch = new List<RunnerServerSentEvent>(PhoneHomeEventPayload.MaxBatchRecords);
        var negotiated = writer.Socket.SubProtocol == PhoneHomeEventPayload.TranscriptProtocol;
        // Include room for the fixed event envelope, epoch, brackets and final brace.
        var payloadLimit = Math.Min(writer.MaxUtf8Bytes, PhoneHomeEventPayload.MaxBatchBytes) - 160;
        try
        {
            await foreach (var evt in reader.ReadAllAsync(ct))
            {
                try
                {
                    batch.Add(evt);
                    var bytes = evt.Utf8Json.Length;
                    if (window is not null) await window.ReserveAsync(bytes, ct);
                    if (negotiated && evt.EventName == SessionRunnerEventNames.SessionTranscript)
                    {
                        // Take only the consecutive prefix already ready. Never wait for a second line.
                        var start = _clock.GetTimestamp();
                        while (batch.Count < PhoneHomeEventPayload.MaxBatchRecords && bytes < payloadLimit
                            && _clock.GetElapsedTime(start) < TimeSpan.FromMilliseconds(10)
                            && reader.TryPeek(out var next) && next.EventName == evt.EventName
                            && next.Utf8Json.Length < payloadLimit - bytes
                            && (window is null || window.TryReserve(next.Utf8Json.Length))
                            && reader.TryRead(out var taken))
                        {
                            batch.Add(taken);
                            bytes += 1 + taken.Utf8Json.Length;
                        }
                    }
                    await writer.SendEventsAsync(epoch, batch, ct);
                }
                finally
                {
                    // After the send, so a socket held inside SendAsync still occupies queue depth.
                    if (reader is ISessionRunnerEventLease lease)
                        foreach (var sent in batch)
                            lease.Release(sent);
                    batch.Clear();
                }
            }
        }
        finally
        {
            // Cancellation stops ReadAllAsync before it sees the rest of the queue. Releasing
            // those reservations is idempotent with the subscription close, which drains the same channel.
            if (reader is ISessionRunnerEventLease unread)
                unread.ReleaseUnread();
        }
    }

    private static WebSocketException? FindWebSocket(Exception exception)
    {
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                var found = FindWebSocket(inner);
                if (found is not null)
                    return found;
            }

            return null;
        }

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is WebSocketException webSocket)
                return webSocket;
        }

        return null;
    }

    private void CancelWaiters(long epoch)
    {
        foreach (var (id, waiter) in _waiters)
        {
            waiter.TrySetCanceled();
            _waiters.TryRemove(id, out _);
        }
    }
}
