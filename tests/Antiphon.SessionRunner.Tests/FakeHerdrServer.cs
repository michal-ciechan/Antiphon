using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Shouldly;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// Native endpoint fake for <see cref="Antiphon.SessionRunner.HerdrClient"/> — one NDJSON request per
/// normal connection (herdr's normal-request contract); <c>events.subscribe</c> keeps the pipe
/// open and pushes events (CARD-0162). Holds a small scripted state model so the typed wrappers
/// can round-trip without a live herdr. <see cref="Profile"/> picks the herdr it models (GitHub #250).
/// Under the default herdr 0.8.2 profile it emulates the historical <c>pane_closed</c> REPLAY
/// buffer (measured E5): every new subscription receives <see cref="ReplayBuffer"/> first, and
/// <c>pane.close</c> appends the closed pane's <c>pane_closed</c> to it, as real herdr 0.8.2 does (slice 17b);
/// under <see cref="FakeHerdrProfile.V095"/> subscriptions start live, as herdr 0.9 does.
/// An <c>events.subscribe</c> entry that names a pane the fake does not hold fails the call with
/// <c>pane_not_found</c> (measured E2).
/// </summary>
internal sealed class FakeHerdrServer : IAsyncDisposable
{
    private FakeHerdrProfile _profile = FakeHerdrProfile.V082;

    /// <summary>
    /// GitHub #250: the herdr the fake models; <see cref="FakeHerdrProfile.V082"/> by default. Setting it also sets
    /// <see cref="PingProtocol"/> to the profile's protocol.
    /// </summary>
    public FakeHerdrProfile Profile
    {
        get => _profile;
        set
        {
            _profile = value;
            PingProtocol = value.Protocol;
        }
    }

    /// <summary>The protocol <c>ping</c> reports; the profile's unless a test overrides it.</summary>
    public int PingProtocol { get; set; } = FakeHerdrProfile.V082.Protocol;
    private readonly FakeHerdrEndpoint _endpoint;
    private readonly FakeHerdrTransport _transport;
    private readonly bool _ownsEndpoint;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<JsonElement> _requests = new();
    private readonly ConcurrentQueue<string> _liveEvents = new();
    private int _openSubscriptions;
    private readonly List<string> _replayBuffer = [];
    private readonly List<IReadOnlyList<JsonElement>> _subscriptionRecords = [];
    private readonly TaskCompletionSource _firstSubscriptionRecorded = NewListeningTcs();
    private readonly object _listenGate = new();
    private readonly object _eventGate = new();
    private TaskCompletionSource _listening = NewListeningTcs();
    private Exception? _listenerFault;
    private readonly ConcurrentQueue<Exception> _connectionFaults = new();
    private bool _disposed;
    private readonly TimeProvider _timeProvider;
    internal Task? StartGate { get; set; }
    private TaskCompletionSource _eventAvailable = NewListeningTcs();
    private Task? _loop;
    private readonly ConcurrentBag<Task> _ownedHandlers = [];
    public Func<string, string, string>? TransformResult { get; set; }
    private int _workspaceSeq;
    private int _tabSeq;
    private int _paneSeq;
    private int _termSeq;
    private int _maxInstances = 4;

    /// <summary>
    /// When set, the next <c>events.subscribe</c> that names this pane_id on a status entry fails
    /// the WHOLE call with <c>pane_not_found</c> and a SUFFIXED error id (CARD-0162 E2 shape), even
    /// when the fake holds that pane. Cleared after one rejection. A pane the fake does not hold is
    /// rejected without this (slice 17b).
    /// </summary>
    public string? RejectSubscribePaneId { get; set; }

    /// <summary>
    /// CARD-0186 S4: when true, <c>pane.send_text</c> updates <see cref="PaneState.ScreenText"/> so
    /// a composer-evidence poll (ready probe, queue delivery) can see what was typed. Ctrl+U
    /// (<c>\\x15</c>) clears it. Default off — existing tests script the screen themselves.
    /// </summary>
    public bool EchoSendTextToScreen { get; set; }

    /// <summary>
    /// CARD-0574: opt-in Codex startup screen applied after launch-script echo so
    /// <c>agent:codex</c> is not treated as ready. Null keeps the generic default.
    /// </summary>
    public string? CodexStartupScreen { get; set; }

    /// <summary>
    /// CARD-1252: opt-in Grok startup screen, applied like <see cref="CodexStartupScreen"/>. Grok
    /// readiness requires a captured composer dashboard (GrokStartupScreen.Classify), so a Grok
    /// launch that must become ready needs one; <c>agent:grok</c> is never ready. Null keeps the
    /// generic default.
    /// </summary>
    public string? GrokStartupScreen { get; set; }

    /// <summary>
    /// CARD-0187: kind <c>pane.send_text</c> of <c>&amp; '&lt;x&gt;.launch.ps1'</c> stamps on the pane
    /// after <see cref="LaunchScriptDetectDelayMs"/>. Null = never detect (timeout seam). Default
    /// claude so existing CARD-0160/0164/0186 tests keep passing.
    /// </summary>
    public string? LaunchScriptAgentKind { get; set; } = HerdrAgentKinds.Claude;

    /// <summary>CARD-0323: last typed launch-script file contents, captured at <c>pane.send_text</c>.</summary>
    public string? LastLaunchScriptContent { get; private set; }
    public Action<string>? BeforeRequest { get; set; }

    /// <summary>CARD-0187: delay before the launch-script send_text is reflected in pane.agent.</summary>
    public int LaunchScriptDetectDelayMs { get; set; }

    /// <summary>
    /// CARD-0211: when set, <c>agent.rename</c> fails with this code (measured live collision is
    /// <c>agent_name_taken</c>). The launch itself must still succeed.
    /// </summary>
    public string? RejectAgentRename { get; set; }

    public FakeHerdrServer(string? session = null, FakeHerdrEndpoint? endpoint = null,
        TimeProvider? timeProvider = null,
        Func<FakeHerdrEndpoint, FakeHerdrTransport>? transportFactory = null)
    {
        _endpoint = endpoint ?? new FakeHerdrEndpoint(session);
        _ownsEndpoint = endpoint is null;
        _transport = transportFactory?.Invoke(_endpoint) ?? new FakeHerdrTransport(_endpoint);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string Session => _endpoint.Session;

    public string PipeName => _endpoint.Path;
    public string EndpointPath => _endpoint.Path;
    public Exception? ListenerFault => _listenerFault;
    internal IReadOnlyList<Exception> ConnectionFaults => _connectionFaults.ToArray();
    public Task LoopCompletion => _loop ?? Task.CompletedTask;

    public IReadOnlyList<JsonElement> Requests => _requests.ToArray();

    private readonly ConcurrentDictionary<string, string> _failOnce = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, GateHandle> _gates = new(StringComparer.Ordinal);

    /// <summary>CARD-0384: the next RPC for <paramref name="method"/> returns this error code once.</summary>
    public void FailMethod(string method, string code) =>
        _failOnce[method] = code;

    /// <summary>
    /// CARD-0384: the next matching request is recorded when it arrives and answered when
    /// <see cref="IFakeHerdrGate.Release"/> runs. Later requests of the same method proceed
    /// immediately after release (the wait handle is already completed).
    /// </summary>
    public IFakeHerdrGate GateMethod(string method)
    {
        var handle = new GateHandle(this, method);
        _gates[method] = handle;
        return handle;
    }

    public interface IFakeHerdrGate
    {
        void Release();
        void Drop();
    }

    private sealed class GateHandle : IFakeHerdrGate
    {
        private readonly FakeHerdrServer _owner;
        private readonly string _method;
        private readonly TaskCompletionSource _released =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GateHandle(FakeHerdrServer owner, string method)
        {
            _owner = owner;
            _method = method;
        }

        public bool Dropped { get; private set; }

        public void Release()
        {
            _owner._gates.TryRemove(_method, out _);
            _released.TrySetResult();
        }

        public void Drop()
        {
            Dropped = true;
            _owner._gates.TryRemove(_method, out _);
            _released.TrySetResult();
        }

        public Task WaitAsync(CancellationToken ct) => _released.Task.WaitAsync(ct);
    }

    /// <summary>Each subscribe call's subscriptions array, in order (CARD-0162).</summary>
    public IReadOnlyList<IReadOnlyList<JsonElement>> SubscriptionRecords => _subscriptionRecords.ToArray();
    internal Task FirstSubscriptionRecorded => _firstSubscriptionRecorded.Task;

    /// <summary>
    /// Historical events re-delivered to EVERY new subscription (emulates measured E5 replay).
    /// Each entry is a full NDJSON event line (<c>{"event":"...","data":{...}}</c>).
    /// </summary>
    public IList<string> ReplayBuffer => _replayBuffer;

    public List<WorkspaceState> Workspaces { get; } = [];

    /// <summary>Enqueue a live push event for the current (or next) open subscription stream.</summary>
    public void EnqueueEvent(string eventName, object data)
    {
        var json = JsonSerializer.Serialize(new { @event = eventName, data });
        lock (_eventGate)
        {
            _liveEvents.Enqueue(json);
            _eventAvailable.TrySetResult();
        }
    }

    /// <summary>Emit the dotted live status event measured from herdr 0.8.2 (CARD-0163 R9).</summary>
    public void EnqueuePaneAgentStatusChanged(string paneId, string workspaceId, string agentStatus) =>
        EnqueueEvent(HerdrEventTypes.PaneAgentStatusChangedWireDotted,
            new { pane_id = paneId, workspace_id = workspaceId, agent_status = agentStatus });

    /// <summary>
    /// GitHub #250 (herdr 0.9.2): the open subscription (or the next one) ends with an <c>events_lost</c> error line
    /// under its request id, as when a reader falls behind herdr's retained history.
    /// </summary>
    public void EndSubscriptionWithEventsLost() => EndSubscriptionWithError("events_lost");

    public void EndSubscriptionWithError(string code)
    {
        lock (_eventGate)
        {
            _liveEvents.Enqueue("\0" + code);
            _eventAvailable.TrySetResult();
        }
    }

    public string? ErrorIdOverride { get; set; }

    /// <summary>
    /// Record a historical <c>pane_closed</c> that every future subscriber will replay, when the profile replays
    /// (<see cref="FakeHerdrProfile.ReplaysClosedPanes"/>; herdr 0.9 does not).
    /// </summary>
    public void AddReplayPaneClosed(string paneId, string workspaceId)
    {
        var json = JsonSerializer.Serialize(new
        {
            @event = HerdrEventTypes.PaneClosedWire,
            data = new { pane_id = paneId, workspace_id = workspaceId }
        });
        lock (_replayBuffer)
            _replayBuffer.Add(json);
    }

    public void Start()
    {
        if (_loop is not null)
            throw new InvalidOperationException("FakeHerdrServer already started.");
        _loop = AcceptLoopAsync(_cts.Token);
        _ = _loop.ContinueWith(task => _ = task.Exception,
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    /// <summary>Waits until the fake is blocked in <c>WaitForConnection</c> (safe to dial).</summary>
    public async Task WaitUntilListeningAsync(CancellationToken cancellationToken = default)
    {
        Task listening;
        lock (_listenGate)
            listening = _listening.Task;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5), _timeProvider);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try { await listening.WaitAsync(timeout.Token); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"FakeHerdrServer did not listen at '{EndpointPath}' within five seconds.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _cts.CancelAsync();
        lock (_listenGate)
            _listening.TrySetCanceled();
        await _transport.DisposeAsync();
        if (_loop is not null)
        {
            try { await _loop; }
            catch (OperationCanceledException) { }
            catch when (_listenerFault is not null) { }
        }
        await _transport.DisposeAsync();

        await Task.WhenAll(_ownedHandlers);

        _cts.Dispose();
        if (_ownsEndpoint) await _endpoint.DisposeAsync();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            if (StartGate is { } gate) await gate.WaitAsync(ct);
            _transport.Bind();
        var busyRetries = 0;
        while (!ct.IsCancellationRequested)
        {
            Stream? pipe = null;
            try
            {
                pipe = await _transport.AcceptAsync(ct, SignalListening);
                busyRetries = 0;
                // Next Accept will re-signal; clear so WaitUntilListeningAsync after a call waits for
                // the subsequent listen rather than the one we just consumed.
                ResetListening();
                var reader = new StreamReader(
                    pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true)
                { AutoFlush = true };

                var line = await reader.ReadLineAsync(ct);
                if (line is null) throw new EndOfStreamException("Herdr test client disconnected before a request.");
                using var doc = JsonDocument.Parse(line);
                var request = doc.RootElement.Clone();
                _requests.Enqueue(request);

                var method = request.GetProperty("method").GetString()!;
                BeforeRequest?.Invoke(method);
                if (method == "events.subscribe")
                {
                    // Long-lived on a detached task so AcceptLoop can keep serving pane.get / etc.
                    // while the subscription stream is open (CARD-0162 pump needs both).
                    var subPipe = pipe;
                    pipe = null; // ownership transferred — do not dispose in finally
                    _ownedHandlers.Add(Task.Run(async () =>
                    {
                        try
                        {
                            await HandleSubscribeAsync(request, writer, ct);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                        catch (IOException) { }
                        finally
                        {
                            try { writer.Dispose(); } catch (IOException) { }
                            try { reader.Dispose(); } catch (IOException) { }
                            await subPipe.DisposeAsync();
                        }
                    }));
                    continue;
                }

                if (_gates.TryGetValue(method, out var parkedGate))
                {
                    var gatedPipe = pipe;
                    pipe = null;
                    _ownedHandlers.Add(Task.Run(async () =>
                    {
                        try
                        {
                            await parkedGate.WaitAsync(ct);
                            if (parkedGate.Dropped)
                                throw new IOException("gated herdr RPC dropped without applying");
                            await WriteLineAsync(writer, Handle(request), ct);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                        catch (IOException) { }
                        finally
                        {
                            try { writer.Dispose(); } catch (IOException) { }
                            try { reader.Dispose(); } catch (IOException) { }
                            await gatedPipe.DisposeAsync();
                        }
                    }));
                    continue;
                }

                try
                {
                    await WriteLineAsync(writer, await HandleAsync(request, ct), ct);
                }
                finally
                {
                    writer.Dispose();
                    reader.Dispose();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (IOException ex) when (pipe is null && FakeHerdrTransport.IsPipeInstancesBusy(ex)
                && busyRetries++ < 4 && !ct.IsCancellationRequested)
            {
                await Task.Delay(20, ct);
            }
            catch (Exception ex) when (pipe is not null &&
                ex is IOException or JsonException or InvalidOperationException or KeyNotFoundException)
            {
                _connectionFaults.Enqueue(ex);
            }
            finally
            {
                if (pipe is not null)
                    await pipe.DisposeAsync();
            }
        }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            FaultListening(ex);
            try { await _transport.DisposeAsync(); }
            catch (Exception cleanup) { System.Diagnostics.Trace.TraceWarning($"Herdr listener cleanup failed: {cleanup}"); }
            throw;
        }
    }

    private async Task HandleSubscribeAsync(JsonElement request, StreamWriter writer, CancellationToken ct)
    {
        var id = request.GetProperty("id").GetString()!;
        var parameters = request.TryGetProperty("params", out var p) ? p : default;
        var subs = new List<JsonElement>();
        if (parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("subscriptions", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in arr.EnumerateArray())
                subs.Add(entry.Clone());
        }

        _subscriptionRecords.Add(subs);
        _firstSubscriptionRecorded.TrySetResult();

        if (_gates.TryGetValue("events.subscribe", out var gate))
        {
            await gate.WaitAsync(ct);
            if (gate.Dropped) return;
        }
        if (_failOnce.TryRemove("events.subscribe", out var code))
        {
            var errorId = ErrorIdOverride ?? (Profile.SuffixesSubscribeErrorIds ? id + ":sub:1:probe" : id);
            await WriteLineAsync(writer, JsonSerializer.Serialize(new
            {
                id = errorId, error = new { code, message = "subscription rejected" }
            }), ct);
            return;
        }

        // E2: naming an unknown / rejected pane fails the WHOLE call with a SUFFIXED error id.
        var rejectPane = RejectSubscribePaneId;
        if (rejectPane is not null)
        {
            var hit = subs.Any(s =>
                s.TryGetProperty("pane_id", out var pid)
                && string.Equals(pid.GetString(), rejectPane, StringComparison.Ordinal));
            if (hit)
            {
                RejectSubscribePaneId = null;
                await WriteSubscribePaneNotFoundAsync(writer, id, rejectPane, ct);
                return;
            }
        }

        // Slice 17b: like real herdr, any entry naming a pane the fake does not hold is rejected.
        var knownPanes = Workspaces.ToArray()
            .SelectMany(w => w.Tabs.ToArray())
            .SelectMany(t => t.Panes.ToArray())
            .Select(p => p.PaneId)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var sub in subs)
        {
            if (sub.ValueKind == JsonValueKind.Object
                && sub.TryGetProperty("pane_id", out var named)
                && named.ValueKind == JsonValueKind.String
                && named.GetString() is { } namedPane
                && !knownPanes.Contains(namedPane))
            {
                await WriteSubscribePaneNotFoundAsync(writer, id, namedPane, ct);
                return;
            }
        }

        // Counted open before the acknowledgement, so a pane closed by a client reacting to it streams live (GitHub #250).
        Interlocked.Increment(ref _openSubscriptions);
        try
        {
            await StreamSubscriptionAsync(id, subs, writer, ct);
        }
        finally
        {
            Interlocked.Decrement(ref _openSubscriptions);
        }
    }

    private async Task StreamSubscriptionAsync(string id, List<JsonElement> subs, StreamWriter writer, CancellationToken ct)
    {
        await WriteLineAsync(writer,
            $"{{\"id\":\"{id}\",\"result\":{{\"type\":\"subscription_started\",\"subscriptions\":{subs.Count}}}}}",
            ct);

        // E5: herdr 0.8.2 replays historical pane_closed (and any other buffered events) to every new subscriber.
        // GitHub #250: herdr 0.9 starts subscriptions with live events only.
        string[] replays;
        lock (_replayBuffer)
            replays = Profile.ReplaysClosedPanes ? _replayBuffer.ToArray() : [];
        foreach (var replay in replays)
            await WriteLineAsync(writer, replay, ct);

        while (!ct.IsCancellationRequested)
        {
            string? next;
            Task? wait = null;
            lock (_eventGate)
            {
                if (!_liveEvents.TryDequeue(out next))
                {
                    _eventAvailable = NewListeningTcs();
                    wait = _eventAvailable.Task;
                }
            }

            if (next is not null)
            {
                if (next.StartsWith('\0'))
                {
                    // herdr 0.9.2 writes one error line under the subscription's request id, then ends the stream.
                    await WriteLineAsync(writer, JsonSerializer.Serialize(new
                    {
                        id, error = new { code = next[1..], message = "event subscription fell behind retained history; resubscribe and resync with session.snapshot" }
                    }), ct);
                    return;
                }

                await WriteLineAsync(writer, next, ct);
                continue;
            }

            try
            {
                await wait!.WaitAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private void SignalListening()
    {
        lock (_listenGate)
            _listening.TrySetResult();
    }

    private void ResetListening()
    {
        lock (_listenGate)
            if (_listenerFault is null) _listening = NewListeningTcs();
    }

    private void FaultListening(Exception ex)
    {
        lock (_listenGate)
        {
            _listenerFault = ex;
            if (_listening.Task.IsCompleted)
                _listening = NewListeningTcs();
            _listening.TrySetException(ex);
            _ = _listening.Task.Exception;
        }
    }

    private static TaskCompletionSource NewListeningTcs() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task<string> HandleAsync(JsonElement request, CancellationToken ct)
    {
        _ = ct;
        return Task.FromResult(Handle(request));
    }

    private string Handle(JsonElement request)
    {
        var id = request.GetProperty("id").GetString()!;
        var method = request.GetProperty("method").GetString()!;
        var parameters = request.TryGetProperty("params", out var p) ? p : default;

        try
        {
            if (_failOnce.TryRemove(method, out var failCode))
                throw new FakeHerdrApiException(failCode, $"{method} failed ({failCode})");

            var resultJson = method switch
            {
                "ping" => Profile.AdvertisesCapabilities
                    ? JsonSerializer.Serialize(new
                    {
                        type = "pong", version = Profile.Version, protocol = PingProtocol,
                        capabilities = new { live_handoff = true, detached_server_daemon = true, endpoint_protocol_generation = 1, surface_interest = true, health_check = true, ssh_agent_registration = true },
                    })
                    : JsonSerializer.Serialize(new { type = "pong", version = Profile.Version, protocol = PingProtocol }),
                "workspace.list" => WorkspaceListJson(),
                "workspace.get" => WorkspaceGetJson(parameters),
                "workspace.create" => WorkspaceCreateJson(parameters),
                "workspace.report_metadata" => ReportWorkspaceMetadata(parameters),
                "workspace.rename" => WorkspaceRenameJson(parameters),
                "workspace.close" => WorkspaceCloseJson(parameters),
                "tab.list" => TabListJson(parameters),
                "tab.get" => TabGetJson(parameters),
                "tab.create" => TabCreateJson(parameters),
                "tab.rename" => TabRenameJson(parameters),
                "tab.close" => TabCloseJson(parameters),
                "pane.split" => PaneSplitJson(parameters),
                "pane.rename" => PaneRenameJson(parameters),
                "pane.report_metadata" => ReportPaneMetadata(parameters),
                // CARD-0163 safety pin: no production route may claim lifecycle authority.
                "pane.report_agent" => throw new FakeHerdrApiException("forbidden_in_tests", "pane.report_agent is forbidden in tests"),
                "pane.report_agent_session" => ReportPaneAgentSession(parameters),
                "pane.get" => PaneGetJson(parameters),
                "pane.list" => PaneListJson(parameters),
                "pane.process_info" => PaneProcessInfoJson(parameters),
                "pane.read" => PaneReadJson(parameters),
                "pane.send_text" => PaneSendTextJson(parameters),
                "pane.send_keys" => OkJson(),
                "pane.close" => PaneCloseJson(parameters),
                "agent.start" => AgentStartJson(parameters),
                "agent.list" => AgentListJson(),
                "agent.rename" => AgentRenameJson(parameters),
                _ => throw new InvalidOperationException($"FakeHerdrServer has no handler for '{method}'.")
            };
            resultJson = TransformResult?.Invoke(method, resultJson) ?? resultJson;
            return $"{{\"id\":\"{id}\",\"result\":{resultJson}}}";
        }
        catch (FakeHerdrApiException ex)
        {
            id = ErrorIdOverride ?? id;
            return $"{{\"id\":\"{id}\",\"error\":{{\"code\":\"{ex.Code}\",\"message\":{JsonSerializer.Serialize(ex.Message)}}}}}";
        }
    }

    private string WorkspaceListJson()
    {
        var items = Workspaces.Select(w => WorkspaceJson(w));
        return $"{{\"type\":\"workspace_list\",\"workspaces\":[{string.Join(",", items)}]}}";
    }

    private string WorkspaceGetJson(JsonElement parameters)
    {
        var workspace = RequireWorkspace(parameters.GetProperty("workspace_id").GetString()!);
        return $"{{\"type\":\"workspace_info\",\"workspace\":{WorkspaceJson(workspace)}}}";
    }

    private string TabGetJson(JsonElement parameters)
    {
        var id = parameters.GetProperty("tab_id").GetString();
        var tab = Workspaces.SelectMany(w => w.Tabs).SingleOrDefault(t => t.TabId == id)
            ?? throw new FakeHerdrApiException("tab_not_found", "tab missing");
        return $"{{\"type\":\"tab_info\",\"tab\":{TabJson(tab)}}}";
    }

    private string WorkspaceCreateJson(JsonElement parameters)
    {
        var id = $"w{++_workspaceSeq}";
        var tabId = $"{id}:t{++_tabSeq}";
        var paneId = $"{id}:p{++_paneSeq}";
        var termId = $"term_{++_termSeq:x12}";
        var label = OptString(parameters, "label") ?? id;
        var cwd = OptString(parameters, "cwd");
        var env = ReadEnv(parameters);
        var pane = new PaneState(paneId, tabId, id, termId, cwd, null, null, null, env);
        var tab = new TabState(tabId, id, "1", 1, [pane]);
        var ws = new WorkspaceState(id, label, _workspaceSeq, tabId, [tab], new Dictionary<string, string>());
        Workspaces.Add(ws);
        return
            $"{{\"type\":\"workspace_created\",\"workspace\":{WorkspaceJson(ws)},\"tab\":{TabJson(tab)},\"root_pane\":{PaneJson(pane)}}}";
    }

    /// <summary>
    /// Herdr/Codex extraction slice 17b: the operator-fixture <c>workspace.rename</c> the Herdr contract suite
    /// (HerdrContractTests) drives on both the real and the fake target. No production route calls it.
    /// </summary>
    private string WorkspaceRenameJson(JsonElement parameters)
    {
        var ws = RequireWorkspace(parameters.GetProperty("workspace_id").GetString()!);
        if (OptString(parameters, "label") is { } label)
            ws.Label = label;
        return OkJson();
    }

    /// <summary>Slice 17b: <c>workspace.close</c> drops the workspace with its tabs and panes (contract-suite cleanup).</summary>
    private string WorkspaceCloseJson(JsonElement parameters)
    {
        var ws = RequireWorkspace(parameters.GetProperty("workspace_id").GetString()!);
        Workspaces.Remove(ws);
        return OkJson();
    }

    private string ReportWorkspaceMetadata(JsonElement parameters)
    {
        var ws = RequireWorkspace(parameters.GetProperty("workspace_id").GetString()!);
        RequireSourceAntiphon(parameters);
        if (parameters.TryGetProperty("tokens", out var tokens) && tokens.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in tokens.EnumerateObject())
                ws.Tokens[prop.Name] = prop.Value.ValueKind == JsonValueKind.Null ? "" : prop.Value.GetString() ?? "";
        }

        return OkJson();
    }

    private string TabListJson(JsonElement parameters)
    {
        var workspaceId = parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("workspace_id", out var wid)
            && wid.ValueKind == JsonValueKind.String
            ? wid.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(workspaceId))
            throw new FakeHerdrApiException("invalid_params", "tab.list requires workspace_id");

        var ws = RequireWorkspace(workspaceId);
        var items = ws.Tabs.Select(TabJson);
        return $"{{\"type\":\"tab_list\",\"tabs\":[{string.Join(",", items)}]}}";
    }

    private string TabCreateJson(JsonElement parameters)
    {
        var ws = RequireWorkspace(parameters.GetProperty("workspace_id").GetString()!);
        var tabId = $"{ws.WorkspaceId}:t{++_tabSeq}";
        var paneId = $"{ws.WorkspaceId}:p{++_paneSeq}";
        var termId = $"term_{++_termSeq:x12}";
        var label = OptString(parameters, "label") ?? $"tab-{_tabSeq}";
        var cwd = OptString(parameters, "cwd");
        var env = ReadEnv(parameters);
        var pane = new PaneState(paneId, tabId, ws.WorkspaceId, termId, cwd, null, null, null, env);
        var tab = new TabState(tabId, ws.WorkspaceId, label, ws.Tabs.Count + 1, [pane]);
        ws.Tabs.Add(tab);
        ws.ActiveTabId = tabId;
        return $"{{\"type\":\"tab_created\",\"tab\":{TabJson(tab)},\"root_pane\":{PaneJson(pane)}}}";
    }

    private string TabRenameJson(JsonElement parameters)
    {
        var tabId = parameters.GetProperty("tab_id").GetString()!;
        var label = OptString(parameters, "label");
        foreach (var ws in Workspaces)
        {
            var tab = ws.Tabs.FirstOrDefault(t => t.TabId == tabId);
            if (tab is null)
                continue;
            if (label is not null)
                tab.Label = label;
            return OkJson();
        }

        throw new FakeHerdrApiException("not_found", $"tab '{tabId}' not found");
    }

    private string TabCloseJson(JsonElement parameters)
    {
        var tabId = parameters.GetProperty("tab_id").GetString()!;
        foreach (var ws in Workspaces)
        {
            var idx = ws.Tabs.FindIndex(t => t.TabId == tabId);
            if (idx < 0)
                continue;
            ws.Tabs.RemoveAt(idx);
            if (ws.ActiveTabId == tabId)
                ws.ActiveTabId = ws.Tabs.FirstOrDefault()?.TabId ?? "";
            return OkJson();
        }

        throw new FakeHerdrApiException("not_found", $"tab '{tabId}' not found");
    }

    private string PaneSplitJson(JsonElement parameters)
    {
        var targetId = parameters.GetProperty("target_pane_id").GetString()!;
        var (ws, tab, _) = RequirePane(targetId);
        var paneId = $"{ws.WorkspaceId}:p{++_paneSeq}";
        var termId = $"term_{++_termSeq:x12}";
        var cwd = OptString(parameters, "cwd");
        var env = ReadEnv(parameters);
        var pane = new PaneState(paneId, tab.TabId, ws.WorkspaceId, termId, cwd, null, null, null, env);
        tab.Panes.Add(pane);
        return $"{{\"type\":\"pane_info\",\"pane\":{PaneJson(pane)}}}";
    }

    private string PaneRenameJson(JsonElement parameters)
    {
        var (_, _, pane) = RequirePane(parameters.GetProperty("pane_id").GetString()!);
        pane.Label = OptString(parameters, "label");
        return OkJson();
    }

    private string ReportPaneMetadata(JsonElement parameters)
    {
        var (_, _, pane) = RequirePane(parameters.GetProperty("pane_id").GetString()!);
        RequireSourceAntiphon(parameters);
        var seq = parameters.TryGetProperty("seq", out var suppliedSeq) && suppliedSeq.ValueKind == JsonValueKind.Number
            ? suppliedSeq.GetUInt64() : (ulong?)null;
        if (seq is ulong stale && stale <= pane.MetadataSeq)
            return OkJson();
        if (seq is ulong next)
            pane.MetadataSeq = next;
        pane.Title = OptString(parameters, "title");
        if (parameters.TryGetProperty("tokens", out var tokens) && tokens.ValueKind == JsonValueKind.Object)
        {
            pane.Tokens ??= new Dictionary<string, string>();
            foreach (var prop in tokens.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Null)
                    pane.Tokens.Remove(prop.Name);
                else
                    pane.Tokens[prop.Name] = prop.Value.GetString() ?? "";
            }
        }
        if (parameters.TryGetProperty("clear_state_labels", out var clear) && clear.GetBoolean())
            pane.StateLabels = null;
        if (parameters.TryGetProperty("state_labels", out var labels) && labels.ValueKind == JsonValueKind.Object)
            pane.StateLabels = labels.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");

        // R6: metadata reports emit a dotted status event but do not change the effective status.
        EnqueuePaneAgentStatusChanged(pane.PaneId, pane.WorkspaceId, "unknown");

        return OkJson();
    }

    private string ReportPaneAgentSession(JsonElement parameters)
    {
        var (_, _, pane) = RequirePane(parameters.GetProperty("pane_id").GetString()!);
        RequireSourceAntiphon(parameters);
        var agent = parameters.GetProperty("agent").GetString()!;
        var sessionId = OptString(parameters, "agent_session_id");
        var sessionPath = OptString(parameters, "agent_session_path");
        pane.Agent = agent;
        if (sessionId is not null)
            pane.AgentSession = new AgentSessionState("antiphon", agent, "id", sessionId);
        else if (sessionPath is not null)
            pane.AgentSession = new AgentSessionState("antiphon", agent, "path", sessionPath);
        return OkJson();
    }

    private string PaneGetJson(JsonElement parameters)
    {
        var (_, _, pane) = RequirePane(parameters.GetProperty("pane_id").GetString()!);
        ApplyLaunchDetection(pane);
        return $"{{\"type\":\"pane_info\",\"pane\":{PaneJson(pane)}}}";
    }

    private string PaneListJson(JsonElement parameters)
    {
        IEnumerable<PaneState> panes;
        if (parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("workspace_id", out var wid)
            && wid.ValueKind == JsonValueKind.String)
        {
            var ws = RequireWorkspace(wid.GetString()!);
            panes = ws.Tabs.SelectMany(t => t.Panes);
        }
        else
        {
            panes = Workspaces.SelectMany(w => w.Tabs.SelectMany(t => t.Panes));
        }

        return $"{{\"type\":\"pane_list\",\"panes\":[{string.Join(",", panes.Select(PaneJson))}]}}";
    }

    /// <summary>
    /// CARD-0186: script pane.process_info. Default (null override) is the historical
    /// shell 4242 / claude 4243 pair that <see cref="HerdrClientTests"/> pins.
    /// argv on this overload is <c>[name]</c> (historical).
    /// </summary>
    public void SetPaneProcessInfo(string paneId, int? shellPid, params (int Pid, string Name)[] foreground)
    {
        SetPaneProcessInfo(
            paneId,
            shellPid,
            (IReadOnlyList<(int Pid, string Name, string[] Argv, string? Cwd)>)
                foreground.Select(p => (p.Pid, p.Name, new[] { p.Name }, (string?)"C:\\src")).ToArray());
    }

    /// <summary>
    /// CARD-0213: stamp herdr's own <c>agent_session</c> (source != antiphon) so attach can
    /// take the native id from the pane when argv is silent.
    /// </summary>
    public void SetPaneAgentSession(string paneId, string source, string kind, string value, string agent = "grok")
    {
        var (_, _, pane) = RequirePane(paneId);
        pane.AgentSession = new AgentSessionState(source, agent, kind, value);
    }

    /// <summary>CARD-0224: script argv + cwd on each foreground process for identity checks.</summary>
    public void SetPaneProcessInfo(
        string paneId,
        int? shellPid,
        IReadOnlyList<(int Pid, string Name, string[] Argv, string? Cwd)> foreground)
    {
        var (_, _, pane) = RequirePane(paneId);
        pane.ShellPidOverride = shellPid;
        pane.ForegroundOverride = foreground
            .Select(p => new FakeForegroundProcess(p.Pid, p.Name, p.Argv, p.Cwd))
            .ToList();
    }

    /// <summary>
    /// CARD-0224: drop herdr's detected agent so an emptied pane no longer reads as occupied.
    /// Also clears launch-script detection so <see cref="ApplyLaunchDetection"/> cannot restamp it.
    /// </summary>
    public void ClearDetectedAgent(string paneId)
    {
        var (_, _, pane) = RequirePane(paneId);
        pane.Agent = null;
        pane.AgentName = null;
        pane.LaunchDetectKind = null;
        pane.LaunchDetectAtUtc = null;
        pane.AgentSession = null;
    }

    /// <summary>
    /// CARD-0384: seed a labelled tab in an existing workspace. <paramref name="paneCount"/>
    /// panes are created; reported <c>pane_count</c> follows enumeration unless overridden.
    /// </summary>
    public TabState SeedTab(string workspaceId, string label, int paneCount = 1, string? cwd = null)
    {
        var ws = RequireWorkspace(workspaceId);
        var tabId = $"{ws.WorkspaceId}:t{++_tabSeq}";
        var panes = new List<PaneState>();
        for (var i = 0; i < paneCount; i++)
        {
            var paneId = $"{ws.WorkspaceId}:p{++_paneSeq}";
            var termId = $"term_{++_termSeq:x12}";
            panes.Add(new PaneState(paneId, tabId, ws.WorkspaceId, termId, cwd, null, null, null, null));
        }

        var tab = new TabState(tabId, ws.WorkspaceId, label, ws.Tabs.Count + 1, panes);
        ws.Tabs.Add(tab);
        return tab;
    }

    /// <summary>CARD-0384: make tab.list's pane_count disagree with enumeration.</summary>
    public void SetTabReportedPaneCount(string tabId, int n)
    {
        foreach (var ws in Workspaces)
        {
            var tab = ws.Tabs.FirstOrDefault(t => t.TabId == tabId);
            if (tab is null)
                continue;
            tab.ReportedPaneCount = n;
            return;
        }

        throw new InvalidOperationException($"tab '{tabId}' not found");
    }

    /// <summary>CARD-0384: drop a tab (and its panes) from the fake.</summary>
    public void RemoveTab(string tabId)
    {
        foreach (var ws in Workspaces)
        {
            var idx = ws.Tabs.FindIndex(t => t.TabId == tabId);
            if (idx < 0)
                continue;
            ws.Tabs.RemoveAt(idx);
            if (ws.ActiveTabId == tabId)
                ws.ActiveTabId = ws.Tabs.FirstOrDefault()?.TabId ?? "";
            return;
        }

        throw new InvalidOperationException($"tab '{tabId}' not found");
    }

    /// <summary>Move the pane coherently: getters, lists and counts all see the new containment.</summary>
    public void MovePane(string paneId, string toTabId)
    {
        var (fromWorkspace, fromTab, pane) = RequirePane(paneId);
        var toTab = Workspaces.SelectMany(w => w.Tabs).Single(t => t.TabId == toTabId);
        fromTab.Panes.Remove(pane);
        toTab.Panes.Add(pane);
        pane.TabId = toTab.TabId;
        pane.WorkspaceId = toTab.WorkspaceId;
        // Herdr removes a tab when its final pane leaves.
        if (fromTab.Panes.Count == 0)
        {
            fromWorkspace.Tabs.Remove(fromTab);
            if (fromWorkspace.ActiveTabId == fromTab.TabId)
                fromWorkspace.ActiveTabId = fromWorkspace.Tabs.FirstOrDefault()?.TabId ?? "";
        }
    }

    /// <summary>CARD-0384: move a tab into another workspace (membership TOCTOU).</summary>
    public void MoveTab(string tabId, string toWorkspaceId)
    {
        TabState? found = null;
        foreach (var ws in Workspaces)
        {
            var idx = ws.Tabs.FindIndex(t => t.TabId == tabId);
            if (idx < 0)
                continue;
            found = ws.Tabs[idx];
            ws.Tabs.RemoveAt(idx);
            if (ws.ActiveTabId == tabId)
                ws.ActiveTabId = ws.Tabs.FirstOrDefault()?.TabId ?? "";
            break;
        }

        if (found is null)
            throw new InvalidOperationException($"tab '{tabId}' not found");

        var to = RequireWorkspace(toWorkspaceId);
        found.WorkspaceId = toWorkspaceId;
        foreach (var pane in found.Panes)
            pane.WorkspaceId = toWorkspaceId;
        found.Number = to.Tabs.Count + 1;
        to.Tabs.Add(found);
    }

    /// <summary>CARD-0224: remove a pane from the fake (herdr restart without layout restore).</summary>
    public void RemovePane(string paneId)
    {
        foreach (var ws in Workspaces)
        {
            foreach (var tab in ws.Tabs.ToList())
            {
                var idx = tab.Panes.FindIndex(p => p.PaneId == paneId);
                if (idx < 0)
                    continue;
                tab.Panes.RemoveAt(idx);
                if (tab.Panes.Count == 0)
                    ws.Tabs.Remove(tab);
                return;
            }
        }
    }

    private string PaneProcessInfoJson(JsonElement parameters)
    {
        var paneId = parameters.GetProperty("pane_id").GetString()!;
        var (_, _, pane) = RequirePane(paneId);
        ApplyLaunchDetection(pane);
        int? shellPid;
        string foregroundJson;
        if (pane.ForegroundOverride is { } fg)
        {
            shellPid = pane.ShellPidOverride;
            foregroundJson = string.Join(",", fg.Select(p =>
            {
                var argv = p.Argv is { Length: > 0 }
                    ? string.Join(",", p.Argv.Select(a => JsonSerializer.Serialize(a)))
                    : JsonSerializer.Serialize(p.Name);
                var cwd = JsonSerializer.Serialize(p.Cwd ?? "C:\\src");
                return $"{{\"pid\":{p.Pid},\"name\":{JsonSerializer.Serialize(p.Name)},\"argv\":[{argv}],\"cwd\":{cwd}}}";
            }));
        }
        else if (pane.Agent is not null)
        {
            // Probe K5/K6/K7: after detection the foreground list is the child (leaf under a
            // wrapper, cmd.exe for a .cmd launcher). Empty before detection (K8).
            shellPid = pane.ShellPidOverride ?? 4242;
            var childName = pane.Agent + ".exe";
            foregroundJson =
                $"{{\"pid\":4243,\"name\":{JsonSerializer.Serialize(childName)},\"argv\":[{JsonSerializer.Serialize(pane.Agent)}],\"cwd\":\"C:\\\\src\"}}";
        }
        else
        {
            shellPid = pane.ShellPidOverride ?? 4242;
            foregroundJson = "";
        }

        var shellJson = shellPid is int s ? s.ToString() : "null";
        return
            $"{{\"type\":\"pane_process_info\",\"process_info\":{{\"pane_id\":\"{paneId}\",\"shell_pid\":{shellJson},\"foreground_processes\":[{foregroundJson}],\"tty\":null}}}}";
    }

    private string PaneSendTextJson(JsonElement parameters)
    {
        var paneId = parameters.GetProperty("pane_id").GetString()!;
        var text = parameters.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        var (_, _, pane) = RequirePane(paneId);
        if (IsLaunchScriptInvocation(text))
        {
            LastLaunchScriptContent = TryReadTypedLaunchScript(text);
            pane.LaunchDetectKind = LaunchScriptAgentKind;
            pane.LaunchDetectAtUtc = DateTime.UtcNow.AddMilliseconds(Math.Max(0, LaunchScriptDetectDelayMs));
            ApplyLaunchDetection(pane);
        }

        if (EchoSendTextToScreen)
        {
            // Ctrl+U kill-line — ComposerInputProbe.KillLine. Anything else replaces the visible
            // composer the way a typed body does.
            pane.ScreenText = text == "\u0015" ? "" : text;
        }

        if (IsLaunchScriptInvocation(text)
            && pane.LaunchDetectKind is { } launchKind
            && StartupScreenFor(launchKind) is { } startupScreen)
        {
            pane.ScreenText = startupScreen;
        }

        return OkJson();
    }

    /// <summary>
    /// CARD-0323: seed an operator (or owned) workspace with a root tab/pane without going through
    /// <c>workspace.create</c>. Used to pin reuse matching independently of creation.
    /// </summary>
    public WorkspaceState SeedWorkspace(
        string workspaceId,
        string label,
        IReadOnlyDictionary<string, string>? tokens = null)
    {
        if (Workspaces.Any(w => w.WorkspaceId == workspaceId))
            throw new InvalidOperationException($"workspace '{workspaceId}' already exists");

        var tabId = $"{workspaceId}:t{++_tabSeq}";
        var paneId = $"{workspaceId}:p{++_paneSeq}";
        var termId = $"term_{++_termSeq:x12}";
        var pane = new PaneState(paneId, tabId, workspaceId, termId, cwd: null, null, null, null, null);
        var tab = new TabState(tabId, workspaceId, "1", 1, [pane]);
        var ws = new WorkspaceState(
            workspaceId,
            label,
            ++_workspaceSeq,
            tabId,
            [tab],
            tokens is null
                ? new Dictionary<string, string>()
                : new Dictionary<string, string>(tokens));
        Workspaces.Add(ws);
        return ws;
    }

    /// <summary>
    /// CARD-0187: detect the typed launch line without referencing internal
    /// <c>HerdrLaunchScript</c> (this file is also compiled into Antiphon.Tests).
    /// </summary>
    private static bool IsLaunchScriptInvocation(string text)
    {
        const string prefix = "& '";
        if (text.Length < prefix.Length + 1
            || !text.StartsWith(prefix, StringComparison.Ordinal)
            || text[^1] != '\'')
            return false;
        var inner = text[prefix.Length..^1].Replace("''", "'", StringComparison.Ordinal);
        return inner.EndsWith(".launch.ps1", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryReadTypedLaunchScript(string text)
    {
        const string prefix = "& '";
        if (text.Length < prefix.Length + 1
            || !text.StartsWith(prefix, StringComparison.Ordinal)
            || text[^1] != '\'')
            return null;

        var path = text[prefix.Length..^1].Replace("''", "'", StringComparison.Ordinal);
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private string? StartupScreenFor(string kind) =>
        CodexStartupScreen is not null
        && string.Equals(kind, HerdrAgentKinds.Codex, StringComparison.OrdinalIgnoreCase)
            ? CodexStartupScreen
            : GrokStartupScreen is not null
            && string.Equals(kind, HerdrAgentKinds.Grok, StringComparison.OrdinalIgnoreCase)
                ? GrokStartupScreen
                : null;

    private void ApplyLaunchDetection(PaneState pane)
    {
        if (pane.Agent is not null)
            return;
        if (pane.LaunchDetectAtUtc is not DateTime at)
            return;
        if (DateTime.UtcNow < at)
            return;
        if (pane.LaunchDetectKind is not { } kind)
            return;

        pane.Agent = kind;
        pane.ScreenText = StartupScreenFor(kind) ?? pane.ScreenText ?? $"agent:{kind} env={FormatEnv(pane.Env)}";
    }

    private string PaneReadJson(JsonElement parameters)
    {
        var paneId = parameters.GetProperty("pane_id").GetString()!;
        var (_, tab, pane) = RequirePane(paneId);
        var source = parameters.GetProperty("source").GetString()!;
        // CARD-0164: scripted text queue advances one step per read when present; otherwise the
        // sticky ScreenText. Identical consecutive reads must stay byte-identical (M1 pin).
        string text;
        if (pane.ScreenTextQueue is { Count: > 0 } queue)
        {
            text = queue[0];
            if (queue.Count > 1)
                queue.RemoveAt(0);
            pane.ScreenText = text;
        }
        else
        {
            text = pane.ScreenText ?? "";
        }

        return
            $"{{\"type\":\"pane_read\",\"read\":{{\"pane_id\":\"{paneId}\",\"workspace_id\":\"{pane.WorkspaceId}\",\"tab_id\":\"{tab.TabId}\",\"source\":\"{source}\",\"format\":\"text\",\"text\":{JsonSerializer.Serialize(text)},\"revision\":{pane.Revision},\"truncated\":false}}}}";
    }

    /// <summary>
    /// CARD-0164: set the sticky visible text for a pane (revision untouched — measured 0.8.2 truth).
    /// </summary>
    public void SetPaneScreenText(string paneId, string text)
    {
        var (_, _, pane) = RequirePane(paneId);
        pane.ScreenText = text;
        pane.ScreenTextQueue = null;
    }

    /// <summary>
    /// CARD-0164: script a per-read text sequence. Each <c>pane.read</c> consumes the next entry;
    /// the final entry sticks (repeated identical reads do not fabricate a delta).
    /// </summary>
    public void SetPaneScreenTextSequence(string paneId, params string[] texts)
    {
        if (texts is null || texts.Length == 0)
            throw new ArgumentException("At least one text entry is required.", nameof(texts));
        var (_, _, pane) = RequirePane(paneId);
        pane.ScreenTextQueue = texts.ToList();
        pane.ScreenText = texts[0];
    }

    /// <summary>
    /// CARD-0164: pin herdr revision explicitly. Default is sticky (never auto-bumps) — tests that
    /// need revision to move must call this. Fold-only path for "revision moves, text does not".
    /// </summary>
    public void SetPaneRevision(string paneId, long revision)
    {
        var (_, _, pane) = RequirePane(paneId);
        pane.Revision = revision;
    }

    /// <summary>
    /// CARD-0211: stamp a live detected agent (and optional name) onto an existing pane, or
    /// create a stub workspace/tab/pane with <paramref name="paneId"/>. Tests that seed a
    /// colliding holder must not call <see cref="RequireAgentPaneId"/>.
    /// </summary>
    public PaneState SeedDetectedAgent(string paneId, string kind, string? name = null)
    {
        foreach (var ws in Workspaces)
        {
            foreach (var tab in ws.Tabs)
            {
                var existing = tab.Panes.FirstOrDefault(p => p.PaneId == paneId);
                if (existing is not null)
                {
                    existing.Agent = kind;
                    existing.AgentName = name;
                    return existing;
                }
            }
        }

        var workspaceId = paneId.Contains(':') ? paneId.Split(':')[0] : paneId;
        var wsState = Workspaces.FirstOrDefault(w => w.WorkspaceId == workspaceId);
        if (wsState is null)
        {
            wsState = new WorkspaceState(
                workspaceId, "seeded", 99, $"{workspaceId}:t-seed", [], new Dictionary<string, string>());
            Workspaces.Add(wsState);
        }

        var tabId = $"{workspaceId}:t-seed";
        var tabState = wsState.Tabs.FirstOrDefault(t => t.TabId == tabId);
        if (tabState is null)
        {
            tabState = new TabState(tabId, workspaceId, "seed", wsState.Tabs.Count + 1, []);
            wsState.Tabs.Add(tabState);
            if (string.IsNullOrEmpty(wsState.ActiveTabId))
                wsState.ActiveTabId = tabId;
        }

        var pane = new PaneState(
            paneId, tabState.TabId, workspaceId, "term_seed", cwd: null, label: name, title: null,
            agent: kind, env: null)
        {
            AgentName = name,
        };
        tabState.Panes.Add(pane);
        return pane;
    }

    /// <summary>
    /// Resolve the pane that <c>agent.start</c> bound (workspace.create also leaves a root pane).
    /// </summary>
    public string RequireAgentPaneId()
    {
        var panes = Workspaces.SelectMany(w => w.Tabs.SelectMany(t => t.Panes))
            .Where(p => p.Agent is not null)
            .ToList();
        panes.Count.ShouldBe(1, "expected exactly one agent-started pane");
        return panes[0].PaneId;
    }

    private string PaneCloseJson(JsonElement parameters)
    {
        var paneId = parameters.GetProperty("pane_id").GetString()!;
        foreach (var ws in Workspaces)
        {
            foreach (var tab in ws.Tabs)
            {
                var idx = tab.Panes.FindIndex(p => p.PaneId == paneId);
                if (idx < 0)
                    continue;
                tab.Panes.RemoveAt(idx);
                // P3: tabs auto-remove when last pane closes.
                if (tab.Panes.Count == 0)
                    ws.Tabs.Remove(tab);
                // E5 (slice 17b): herdr keeps the close in its history and replays it to every new subscriber.
                AddReplayPaneClosed(paneId, ws.WorkspaceId);
                // GitHub #250: under the 0.9 profile (no replay) an open subscription sees the close live; with none open it
                // is gone. The 0.8.2 profile keeps its replay-only model.
                if (!Profile.ReplaysClosedPanes && Volatile.Read(ref _openSubscriptions) > 0)
                    EnqueueEvent(HerdrEventTypes.PaneClosedWire, new { pane_id = paneId, workspace_id = ws.WorkspaceId });
                return OkJson();
            }
        }

        throw new FakeHerdrApiException("not_found", $"pane '{paneId}' not found");
    }

    private string AgentStartJson(JsonElement parameters)
    {
        var paneId = parameters.GetProperty("pane_id").GetString()!;
        var name = parameters.GetProperty("name").GetString()!;
        var kind = parameters.GetProperty("kind").GetString()!;
        var (_, _, pane) = RequirePane(paneId);
        pane.Agent = kind;
        pane.Label = name;
        pane.AgentName = name;
        // CARD-0164: sticky revision is the fake's default (measured 0.8.2). Screen text may change
        // on agent.start; revision does NOT auto-bump — tests that need it call SetPaneRevision.
        pane.ScreenText = StartupScreenFor(kind) ?? $"agent:{kind} env={FormatEnv(pane.Env)}";
        return
            $"{{\"type\":\"agent_started\",\"agent\":{{\"pane_id\":\"{pane.PaneId}\",\"tab_id\":\"{pane.TabId}\",\"workspace_id\":\"{pane.WorkspaceId}\",\"terminal_id\":\"{pane.TerminalId}\",\"name\":{JsonSerializer.Serialize(name)},\"agent\":{JsonSerializer.Serialize(kind)},\"agent_status\":\"idle\",\"cwd\":{JsonSerializer.Serialize(pane.Cwd)},\"revision\":{pane.Revision},\"focused\":false,\"interactive_ready\":true,\"launch_pending\":false}},\"argv\":[]}}";
    }

    /// <summary>
    /// CARD-0211: live agents = panes with <see cref="PaneState.Agent"/> set. Name is omitted when
    /// null so the K5 nameless shape deserialises as <c>HerdrAgentInfo.Name == null</c>.
    /// </summary>
    private string AgentListJson()
    {
        var agents = Workspaces.SelectMany(w => w.Tabs.SelectMany(t => t.Panes)).ToList();
        foreach (var pane in agents)
            ApplyLaunchDetection(pane);

        var items = agents
            .Where(p => p.Agent is not null)
            .Select(AgentListItemJson);
        return $"{{\"type\":\"agent_list\",\"agents\":[{string.Join(",", items)}]}}";
    }

    private static string AgentListItemJson(PaneState p)
    {
        var nameJson = p.AgentName is null ? "" : $",\"name\":{JsonSerializer.Serialize(p.AgentName)}";
        return
            $"{{\"pane_id\":\"{p.PaneId}\",\"tab_id\":\"{p.TabId}\",\"workspace_id\":\"{p.WorkspaceId}\",\"terminal_id\":\"{p.TerminalId}\"{nameJson},\"agent\":{JsonSerializer.Serialize(p.Agent)},\"agent_status\":\"idle\",\"cwd\":{JsonSerializer.Serialize(p.Cwd)},\"revision\":{p.Revision},\"focused\":false,\"interactive_ready\":true,\"launch_pending\":false}}";
    }

    /// <summary>
    /// CARD-0211: target is pane id or unique live name. Collision code is the measured
    /// <c>agent_name_taken</c> (2026-08-28 scratch-pane probe). <c>name: null</c> clears.
    /// </summary>
    private string AgentRenameJson(JsonElement parameters)
    {
        var target = parameters.GetProperty("target").GetString()
                     ?? throw new FakeHerdrApiException("invalid_params", "agent.rename requires target");
        if (RejectAgentRename is { } rejectCode)
            throw new FakeHerdrApiException(rejectCode, $"agent.rename rejected ({rejectCode})");

        string? name;
        if (!parameters.TryGetProperty("name", out var nameEl) || nameEl.ValueKind == JsonValueKind.Null)
            name = null;
        else if (nameEl.ValueKind == JsonValueKind.String)
            name = nameEl.GetString();
        else
            throw new FakeHerdrApiException("invalid_params", "agent.rename name must be a string or null");

        var pane = ResolveAgentTarget(target);
        if (name is null)
        {
            pane.AgentName = null;
            return $"{{\"type\":\"agent_info\",\"agent\":{AgentListItemJson(pane)}}}";
        }

        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z][a-z0-9_-]{0,31}$"))
        {
            throw new FakeHerdrApiException(
                "invalid_agent_name",
                "agent name must start with a lowercase letter and contain only lowercase letters, digits, '-' or '_' (1-32 characters)");
        }

        var taken = Workspaces.SelectMany(w => w.Tabs.SelectMany(t => t.Panes))
            .FirstOrDefault(p =>
                p.PaneId != pane.PaneId
                && p.Agent is not null
                && string.Equals(p.AgentName, name, StringComparison.Ordinal));
        if (taken is not null)
        {
            throw new FakeHerdrApiException(
                "agent_name_taken",
                $"agent name {name} is already used; candidates: pane_id={taken.PaneId}");
        }

        pane.AgentName = name;
        return $"{{\"type\":\"agent_info\",\"agent\":{AgentListItemJson(pane)}}}";
    }

    private PaneState ResolveAgentTarget(string target)
    {
        foreach (var ws in Workspaces)
        {
            foreach (var tab in ws.Tabs)
            {
                var byId = tab.Panes.FirstOrDefault(p => p.PaneId == target);
                if (byId is not null)
                {
                    if (byId.Agent is null)
                        throw new FakeHerdrApiException("not_found", $"pane '{target}' has no live agent");
                    return byId;
                }
            }
        }

        var byName = Workspaces.SelectMany(w => w.Tabs.SelectMany(t => t.Panes))
            .Where(p => p.Agent is not null && string.Equals(p.AgentName, target, StringComparison.Ordinal))
            .ToList();
        if (byName.Count == 1)
            return byName[0];
        if (byName.Count > 1)
            throw new FakeHerdrApiException("agent_name_taken", $"agent name {target} is not unique");
        throw new FakeHerdrApiException("not_found", $"agent target '{target}' not found");
    }

    private static string OkJson() => """{"type":"ok"}""";

    private static void RequireSourceAntiphon(JsonElement parameters)
    {
        var source = parameters.GetProperty("source").GetString();
        if (!string.Equals(source, "antiphon", StringComparison.Ordinal))
            throw new FakeHerdrApiException("invalid_params", $"expected source 'antiphon', got '{source}'");
    }

    private WorkspaceState RequireWorkspace(string workspaceId)
    {
        var ws = Workspaces.FirstOrDefault(w => w.WorkspaceId == workspaceId);
        if (ws is null)
            throw new FakeHerdrApiException("not_found", $"workspace '{workspaceId}' not found");
        return ws;
    }

    private (WorkspaceState Ws, TabState Tab, PaneState Pane) RequirePane(string paneId)
    {
        foreach (var ws in Workspaces)
        {
            foreach (var tab in ws.Tabs)
            {
                var pane = tab.Panes.FirstOrDefault(p => p.PaneId == paneId);
                if (pane is not null)
                    return (ws, tab, pane);
            }
        }

        throw new FakeHerdrApiException("not_found", $"pane '{paneId}' not found");
    }

    private static string WorkspaceJson(WorkspaceState w)
    {
        var tokens = w.Tokens.Count == 0
            ? "null"
            : $"{{{string.Join(",", w.Tokens.Select(kv => $"{JsonSerializer.Serialize(kv.Key)}:{JsonSerializer.Serialize(kv.Value)}"))}}}";
        return
            $"{{\"workspace_id\":\"{w.WorkspaceId}\",\"label\":{JsonSerializer.Serialize(w.Label)},\"number\":{w.Number},\"active_tab_id\":\"{w.ActiveTabId}\",\"pane_count\":{w.Tabs.Sum(t => t.Panes.Count)},\"tab_count\":{w.Tabs.Count},\"focused\":false,\"agent_status\":\"unknown\",\"tokens\":{tokens}}}";
    }

    private static string TabJson(TabState t)
    {
        var paneCount = t.ReportedPaneCount ?? t.Panes.Count;
        return
            $"{{\"tab_id\":\"{t.TabId}\",\"workspace_id\":\"{t.WorkspaceId}\",\"label\":{JsonSerializer.Serialize(t.Label)},\"number\":{t.Number},\"pane_count\":{paneCount},\"focused\":false,\"agent_status\":\"unknown\"}}";
    }

    private static string PaneJson(PaneState p)
    {
        var tokens = p.Tokens is null || p.Tokens.Count == 0
            ? "null"
            : $"{{{string.Join(",", p.Tokens.Select(kv => $"{JsonSerializer.Serialize(kv.Key)}:{JsonSerializer.Serialize(kv.Value)}"))}}}";
        var agentSession = p.AgentSession is null
            ? "null"
            : $"{{\"source\":{JsonSerializer.Serialize(p.AgentSession.Source)},\"agent\":{JsonSerializer.Serialize(p.AgentSession.Agent)},\"kind\":{JsonSerializer.Serialize(p.AgentSession.Kind)},\"value\":{JsonSerializer.Serialize(p.AgentSession.Value)}}}";
        var labels = p.StateLabels is null || p.StateLabels.Count == 0
            ? "null"
            : $"{{{string.Join(",", p.StateLabels.Select(kv => $"{JsonSerializer.Serialize(kv.Key)}:{JsonSerializer.Serialize(kv.Value)}"))}}}";
        return
            $"{{\"pane_id\":\"{p.PaneId}\",\"tab_id\":\"{p.TabId}\",\"workspace_id\":\"{p.WorkspaceId}\",\"terminal_id\":\"{p.TerminalId}\",\"cwd\":{JsonSerializer.Serialize(p.Cwd)},\"revision\":{p.Revision},\"focused\":false,\"agent_status\":\"unknown\",\"label\":{JsonSerializer.Serialize(p.Label)},\"title\":{JsonSerializer.Serialize(p.Title)},\"agent\":{JsonSerializer.Serialize(p.Agent)},\"tokens\":{tokens},\"state_labels\":{labels},\"agent_session\":{agentSession}}}";
    }

    private static string? OptString(JsonElement parameters, string name)
    {
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty(name, out var v))
            return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Null => null,
            _ => v.ToString()
        };
    }

    private static Dictionary<string, string>? ReadEnv(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("env", out var env)
            || env.ValueKind != JsonValueKind.Object)
            return null;

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in env.EnumerateObject())
            map[prop.Name] = prop.Value.GetString() ?? "";
        return map;
    }

    private static string FormatEnv(Dictionary<string, string>? env) =>
        env is null || env.Count == 0
            ? ""
            : string.Join(";", env.Select(kv => $"{kv.Key}={kv.Value}"));

    private static Task WriteLineAsync(StreamWriter writer, string text, CancellationToken ct) =>
        writer.WriteLineAsync(text.AsMemory(), ct);

    /// <summary>
    /// CARD-0162 E2: the whole subscribe call fails with <c>pane_not_found</c>; herdr 0.8.2 under a SUFFIXED error id,
    /// herdr 0.9 under the request's own id (GitHub #250, upstream #4344).
    /// </summary>
    private Task WriteSubscribePaneNotFoundAsync(StreamWriter writer, string id, string paneId, CancellationToken ct) =>
        WriteLineAsync(writer,
            $"{{\"id\":\"{(Profile.SuffixesSubscribeErrorIds ? id + ":sub:1:probe" : id)}\",\"error\":{{\"code\":\"pane_not_found\",\"message\":{JsonSerializer.Serialize($"pane '{paneId}' not found")}}}}}",
            ct);

    internal sealed class WorkspaceState(
        string workspaceId,
        string label,
        int number,
        string activeTabId,
        List<TabState> tabs,
        Dictionary<string, string> tokens)
    {
        public string WorkspaceId { get; } = workspaceId;
        public string Label { get; set; } = label;
        public int Number { get; } = number;
        public string ActiveTabId { get; set; } = activeTabId;
        public List<TabState> Tabs { get; } = tabs;
        public Dictionary<string, string> Tokens { get; } = tokens;
    }

    internal sealed class TabState(
        string tabId,
        string workspaceId,
        string label,
        int number,
        List<PaneState> panes)
    {
        public string TabId { get; } = tabId;
        public string WorkspaceId { get; set; } = workspaceId;
        public string Label { get; set; } = label;
        public int Number { get; set; } = number;
        public List<PaneState> Panes { get; } = panes;
        /// <summary>CARD-0384: when set, tab.list reports this instead of <see cref="Panes"/>.Count.</summary>
        public int? ReportedPaneCount { get; set; }
    }

    internal sealed class PaneState(
        string paneId,
        string tabId,
        string workspaceId,
        string terminalId,
        string? cwd,
        string? label,
        string? title,
        string? agent,
        Dictionary<string, string>? env)
    {
        public string PaneId { get; } = paneId;
        public string TabId { get; set; } = tabId;
        public string WorkspaceId { get; set; } = workspaceId;
        public string TerminalId { get; } = terminalId;
        public string? Cwd { get; set; } = cwd;
        public string? Label { get; set; } = label;
        public string? Title { get; set; } = title;
        public string? Agent { get; set; } = agent;
        /// <summary>CARD-0211: herdr live agent name (null = unnamed, the K5 passively-detected shape).</summary>
        public string? AgentName { get; set; }
        public Dictionary<string, string>? Env { get; } = env;
        public Dictionary<string, string>? Tokens { get; set; }
        public Dictionary<string, string>? StateLabels { get; set; }
        public ulong MetadataSeq { get; set; }
        public AgentSessionState? AgentSession { get; set; }
        public string? ScreenText { get; set; }
        /// <summary>CARD-0164: optional per-read text script; last entry sticks.</summary>
        public List<string>? ScreenTextQueue { get; set; }
        /// <summary>Sticky by default (CARD-0164) — only moves via <c>SetPaneRevision</c>.</summary>
        public long Revision { get; set; }
        /// <summary>CARD-0186: null = default 4242 (+ child after agent detect); set via <c>SetPaneProcessInfo</c>.</summary>
        public int? ShellPidOverride { get; set; }
        public List<FakeForegroundProcess>? ForegroundOverride { get; set; }
        /// <summary>CARD-0187: kind the launch-script send_text will stamp, once due.</summary>
        public string? LaunchDetectKind { get; set; }
        public DateTime? LaunchDetectAtUtc { get; set; }
    }

    internal sealed record FakeForegroundProcess(int Pid, string Name, string[]? Argv = null, string? Cwd = null);

    internal sealed record AgentSessionState(string Source, string Agent, string Kind, string Value);

    private sealed class FakeHerdrApiException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }
}

/// <summary>
/// GitHub #250: the herdr a <see cref="FakeHerdrServer"/> models. <see cref="V082"/> (the default) replays retained
/// <c>pane_closed</c> history to every new subscriber and suffixes subscribe error ids (CARD-0162 E2/E5);
/// <see cref="V095"/> answers protocol 22 with <c>ping.capabilities</c>, starts subscriptions live and keeps the
/// request id on subscribe errors, as herdr 0.9.x does (upstream #1270, #4344).
/// </summary>
internal sealed record FakeHerdrProfile(string Version, int Protocol, bool ReplaysClosedPanes, bool SuffixesSubscribeErrorIds,
    bool AdvertisesCapabilities)
{
    public static readonly FakeHerdrProfile V082 = new("0.8.2", 20, ReplaysClosedPanes: true, SuffixesSubscribeErrorIds: true,
        AdvertisesCapabilities: false);

    public static readonly FakeHerdrProfile V095 = new("0.9.5", 22, ReplaysClosedPanes: false, SuffixesSubscribeErrorIds: false,
        AdvertisesCapabilities: true);
}
