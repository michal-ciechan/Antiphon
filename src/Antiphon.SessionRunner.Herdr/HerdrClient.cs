using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Diagnostics;
using Microsoft.Extensions.Options;

namespace Antiphon.SessionRunner;

/// <summary>
/// Minimal raw-socket client for an already-running Herdr instance. Herdr uses one NDJSON request
/// per normal named-pipe connection; subscriptions are the deliberate exception and retain their
/// connection for push events.
/// </summary>
public sealed class HerdrClient : IHerdrLabelReader
{
    private readonly HerdrSettings _settings;
    private readonly Func<HerdrSettings> _live;
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string? _socketOverride;
    private readonly ILogger? _logger;
    private readonly IHerdrProcessTable? _processTable;
    private readonly TimeProvider _clock;
    private DateTimeOffset _observedAtUtc;
    private readonly object _profileGate = new();
    private volatile HerdrServerProfile? _profile;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _warnedProcessPanes = new(StringComparer.Ordinal);

    public HerdrClient(IOptions<HerdrSettings> settings, ILogger<HerdrClient>? logger = null)
        : this(settings.Value, logger: logger)
    {
    }

    /// <summary>
    /// GitHub #263: the runner's client. The protocol policy (<see cref="HerdrSettings.MinProtocol"/>,
    /// <see cref="HerdrSettings.AllowUnverifiedProtocol"/>) is read from the monitor on every connect, so a configuration
    /// change applies live; the endpoint and timeouts are fixed at start.
    /// </summary>
    public HerdrClient(IOptionsMonitor<HerdrSettings> settings, ILogger<HerdrClient>? logger = null)
        : this(settings.CurrentValue, logger: logger, live: () => settings.CurrentValue)
    {
    }

    internal HerdrClient(HerdrSettings settings, string? socketOverride = null, ILogger? logger = null,
        Func<HerdrSettings>? live = null, IHerdrProcessTable? processTable = null, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _settings = settings;
        _live = live ?? (() => _settings);
        _socketOverride = socketOverride;
        _logger = logger;
        _processTable = processTable ?? (OperatingSystem.IsWindows() ? new WindowsHerdrProcessTable() : null);
    }

    internal (HerdrServerProfile? Profile, DateTimeOffset At) LastValidation
    {
        get { lock (_profileGate) return (_profile, _observedAtUtc); }
    }

    internal HerdrSettings Settings => _settings;
    internal TimeProvider Clock => _clock;

    /// <summary>Resolves the native Herdr endpoint for this runner instance.</summary>
    public string ResolveSocketPath() => HerdrEndpointResolver.Resolve(
        _settings, _socketOverride, Environment.GetEnvironmentVariable,
        Environment.GetFolderPath, OperatingSystem.IsWindows(), Path.GetTempPath);

    /// <summary>
    /// Connects and proves that the operator-run backend answers a supported protocol. A missing,
    /// stopped, unreachable, or incompatible Herdr is always an explicit exception — never a
    /// fallback to an existing PTY backend. GitHub #250, #263: supported is at least
    /// <see cref="HerdrSettings.MinProtocol"/>, and verified is <see cref="HerdrProtocols.IsVerified"/> (20-22). Another
    /// protocol is tried with a warning on every connect while <see cref="HerdrSettings.AllowUnverifiedProtocol"/> is true
    /// (the default) and refused while it is false; both settings are read live. <see cref="HerdrServerInfo.Unverified"/>
    /// marks it. herdr 0.9's <c>ping.capabilities</c> is kept on the result.
    /// </summary>
    public async Task<HerdrServerInfo> ConnectAndValidateAsync(CancellationToken cancellationToken)
    {
        EnsureEnabled();
        var observed = await SendCoreAsync("ping", new { }, true, cancellationToken);
        var result = observed.Result;
        try
        {
            var type = result.GetProperty("type").GetString();
            var version = result.GetProperty("version").GetString();
            var protocol = result.GetProperty("protocol").GetInt32();
            if (!string.Equals(type, "pong", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(version))
                throw new HerdrProtocolException("Herdr returned a malformed ping response.");
            var policy = _live();
            if (protocol < policy.MinProtocol)
                throw HerdrProtocolMismatchException.TooOld(policy.MinProtocol, protocol, version);
            var unverified = !HerdrProtocols.IsVerified(protocol);
            if (unverified)
            {
                if (!policy.AllowUnverifiedProtocol)
                    throw HerdrProtocolMismatchException.Unverified(protocol, version);
                _logger?.LogWarning(
                    "Herdr {Version} reports protocol {Protocol}, outside the range the herdr contract suite has passed against "
                    + "({Verified}); trying it anyway because SessionRunner:Herdr:AllowUnverifiedProtocol is true. Behaviour the JSON "
                    + "schema does not show may differ; run the real Herdr contract rows against it.",
                    version, protocol, HerdrProtocols.VerifiedRange);
            }

            var info = new HerdrServerInfo(version, protocol, observed.InstanceId)
            {
                Unverified = unverified,
                Capabilities = HerdrServerCapabilities.From(result),
            };
            lock (_profileGate)
            {
                if (_profile?.CanReuse(observed.Endpoint, info) != true)
                    _profile = new HerdrServerProfile(observed.Endpoint, info);
                _observedAtUtc = _clock.GetUtcNow();
            }
            return info;
        }
        catch (KeyNotFoundException ex)
        {
            throw new HerdrProtocolException("Herdr returned a ping response without version or protocol.", ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new HerdrProtocolException("Herdr returned a malformed ping response.", ex);
        }
    }

    /// <summary>
    /// GitHub #250, #263: from an unverified protocol, a <c>pane.process_info</c> answer the census could not check that lists
    /// at most one process is the shape that hides busy panes (a nested shell or a build is not listed), so the first one per
    /// pane is logged as a warning.
    /// </summary>
    private void WarnIfProcessListMayBeShort(string paneId, HerdrPaneProcessInfo info)
    {
        if (_profile?.Info is not { Unverified: true } server)
            return;
        var listed = info.ForegroundProcesses?.Count ?? 0;
        if (listed > 1 || !_warnedProcessPanes.TryAdd(paneId, 0))
            return;
        _logger?.LogWarning(
            "Herdr {Version} (unverified protocol {Protocol}) lists {Listed} foreground process(es) for pane {PaneId}, and the "
            + "runner's own process census could not check it. A nested shell, an editor or a build may be missing, so the runner "
            + "may judge a busy pane idle; check the pane before trusting a placement or launch decision on it.",
            server.Version, server.Protocol, listed, paneId);
    }

    /// <summary>Sends one normal raw-socket request and returns its result object.</summary>
    public async Task<JsonElement> SendRequestAsync(
        string method,
        object? parameters,
        CancellationToken cancellationToken) =>
        (await SendCoreAsync(method, parameters, false, cancellationToken)).Result;

    private async Task<(JsonElement Result, string? InstanceId, string Endpoint)> SendCoreAsync(
        string method, object? parameters, bool identifyServer, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        EnsureEnabled();

        var endpoint = ResolveSocketPath();
        var request = new HerdrRequest(Guid.NewGuid().ToString("N"), method, parameters);
        var (connection, result) = await OpenRequestAsync(endpoint, request, false, cancellationToken);
        await using (connection)
            return (result, identifyServer ? connection.InstanceId : null, endpoint);
    }

    // --- typed wrappers (CARD-0160 B2 / plan §8). agent.prompt is deliberately not wrapped. ---

    public async Task<HerdrTabInfo> TabGetAsync(string tabId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);
        var result = await SendRequestAsync("tab.get", new HerdrTabTargetParams(tabId), cancellationToken);
        var payload = RequireGetterPayload(result, "tab_info", "tab", ["tab_id", "workspace_id", "label"], ["number", "pane_count"]);
        var tab = DeserializeRequired<HerdrTabInfo>(payload, "tab.get");
        if (!string.Equals(tab.TabId, tabId, StringComparison.Ordinal))
            throw new HerdrProtocolException("Herdr tab.get returned a different tab_id.");
        return tab;
    }

    public async Task<HerdrWorkspaceInfo> WorkspaceGetAsync(string workspaceId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        var result = await SendRequestAsync("workspace.get", new HerdrWorkspaceTargetParams(workspaceId), cancellationToken);
        var payload = RequireGetterPayload(result, "workspace_info", "workspace", ["workspace_id", "label", "active_tab_id"], ["number", "pane_count", "tab_count"]);
        var workspace = DeserializeRequired<HerdrWorkspaceInfo>(payload, "workspace.get");
        if (!string.Equals(workspace.WorkspaceId, workspaceId, StringComparison.Ordinal))
            throw new HerdrProtocolException("Herdr workspace.get returned a different workspace_id.");
        return workspace;
    }

    private static JsonElement RequireGetterPayload(JsonElement result, string type, string field, string[] strings, string[] integers)
    {
        if (result.ValueKind != JsonValueKind.Object
            || !result.TryGetProperty("type", out var discriminator) || discriminator.ValueKind != JsonValueKind.String || discriminator.GetString() != type
            || !result.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.Object
            || strings.Any(name => !value.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.String)
            || integers.Any(name => !value.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out _)))
            throw new HerdrProtocolException($"Herdr {field}.get returned an incomplete {type} envelope.");
        return value;
    }

    public async Task<IReadOnlyList<HerdrWorkspaceInfo>> WorkspaceListAsync(CancellationToken cancellationToken)
    {
        var result = await SendRequestAsync("workspace.list", new { }, cancellationToken);
        return DeserializeRequired<HerdrWorkspaceListEnvelope>(result, "workspace.list").Workspaces;
    }

    public Task<HerdrWorkspaceCreateResult> WorkspaceCreateAsync(
        string? cwd,
        string? label,
        CancellationToken cancellationToken) =>
        WorkspaceCreateAsync(cwd, env: null, label, cancellationToken);

    public async Task<HerdrWorkspaceCreateResult> WorkspaceCreateAsync(
        string? cwd,
        IReadOnlyDictionary<string, string>? env,
        string? label,
        CancellationToken cancellationToken)
    {
        var result = await SendRequestAsync(
            "workspace.create",
            new HerdrWorkspaceCreateParams(Cwd: cwd, Label: label, Env: env),
            cancellationToken);
        var envelope = DeserializeRequired<HerdrWorkspaceCreateEnvelope>(result, "workspace.create");
        if (envelope.Tab is null
            || envelope.RootPane is null
            || string.IsNullOrWhiteSpace(envelope.Tab.TabId)
            || string.IsNullOrWhiteSpace(envelope.RootPane.PaneId))
        {
            throw new HerdrProtocolException(
                "Herdr returned a workspace.create result without tab and root_pane.");
        }

        return new HerdrWorkspaceCreateResult(envelope.Workspace, envelope.Tab, envelope.RootPane);
    }

    public async Task WorkspaceReportMetadataAsync(
        string workspaceId,
        IReadOnlyDictionary<string, string?> tokens,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentNullException.ThrowIfNull(tokens);
        await SendRequestAsync(
            "workspace.report_metadata",
            new HerdrWorkspaceReportMetadataParams(workspaceId, HerdrSources.Antiphon, tokens),
            cancellationToken);
    }

    public async Task<IReadOnlyList<HerdrTabInfo>> TabListAsync(
        string workspaceId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        var result = await SendRequestAsync(
            "tab.list",
            new HerdrTabListParams(workspaceId),
            cancellationToken);
        return DeserializeRequired<HerdrTabListEnvelope>(result, "tab.list").Tabs;
    }

    public async Task<HerdrTabCreateResult> TabCreateAsync(
        string workspaceId,
        string? cwd,
        IReadOnlyDictionary<string, string>? env,
        string? label,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        var result = await SendRequestAsync(
            "tab.create",
            new HerdrTabCreateParams(WorkspaceId: workspaceId, Cwd: cwd, Env: env, Label: label),
            cancellationToken);
        var envelope = DeserializeRequired<HerdrTabCreateEnvelope>(result, "tab.create");
        return new HerdrTabCreateResult(envelope.Tab, envelope.RootPane);
    }

    public async Task<HerdrPaneInfo> PaneSplitAsync(
        string targetPaneId,
        string direction,
        double? ratio,
        string? cwd,
        IReadOnlyDictionary<string, string>? env,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPaneId);
        ArgumentException.ThrowIfNullOrWhiteSpace(direction);
        var result = await SendRequestAsync(
            "pane.split",
            new HerdrPaneSplitParams(
                Direction: direction,
                TargetPaneId: targetPaneId,
                Ratio: ratio,
                Cwd: cwd,
                Env: env),
            cancellationToken);
        return DeserializeRequired<HerdrPaneEnvelope>(result, "pane.split").Pane;
    }

    public async Task PaneRenameAsync(string paneId, string? label, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paneId);
        await SendRequestAsync(
            "pane.rename",
            new HerdrPaneRenameParams(paneId, label),
            cancellationToken);
    }

    public async Task TabRenameAsync(string tabId, string? label, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);
        await SendRequestAsync(
            "tab.rename",
            new HerdrTabRenameParams(tabId, label),
            cancellationToken);
    }

    public async Task PaneReportMetadataAsync(
        string paneId,
        IReadOnlyDictionary<string, string?>? tokens,
        string? title,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paneId);
        await SendRequestAsync(
            "pane.report_metadata",
            new HerdrPaneReportMetadataParams(paneId, HerdrSources.Antiphon, tokens, title),
            cancellationToken);
    }

    /// <summary>Send display-only pane metadata. This must never take agent lifecycle authority.</summary>
    public async Task PaneReportMetadataAsync(
        HerdrPaneReportMetadataParams parameters,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentException.ThrowIfNullOrWhiteSpace(parameters.PaneId);
        await SendRequestAsync("pane.report_metadata", parameters, cancellationToken);
    }

    public async Task PaneReportAgentSessionAsync(
        string paneId,
        string agent,
        string? agentSessionId,
        string? agentSessionPath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paneId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agent);
        await SendRequestAsync(
            "pane.report_agent_session",
            new HerdrPaneReportAgentSessionParams(
                paneId, HerdrSources.Antiphon, agent, agentSessionId, agentSessionPath),
            cancellationToken);
    }

    public async Task<HerdrAgentInfo> AgentStartAsync(
        string name,
        string kind,
        string paneId,
        IReadOnlyList<string>? args,
        long? timeoutMs,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(paneId);
        var result = await SendRequestAsync(
            "agent.start",
            new HerdrAgentStartParams(name, kind, paneId, args, timeoutMs),
            cancellationToken);
        return DeserializeRequired<HerdrAgentStartedEnvelope>(result, "agent.start").Agent;
    }

    /// <summary>CARD-0211: live agents only. A name-less (K5 passively-detected) agent deserialises with <c>Name = null</c>.</summary>
    public async Task<IReadOnlyList<HerdrAgentInfo>> AgentListAsync(CancellationToken cancellationToken)
    {
        var result = await SendRequestAsync("agent.list", new { }, cancellationToken);
        return DeserializeRequired<HerdrAgentListEnvelope>(result, "agent.list").Agents;
    }

    /// <summary>
    /// CARD-0211: rename (or clear with <paramref name="name"/> null) the live agent identified
    /// by pane id or unique live name. Result envelope is opaque.
    /// </summary>
    public async Task AgentRenameAsync(string target, string? name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        await SendRequestAsync(
            "agent.rename",
            new HerdrAgentRenameParams(target, name),
            cancellationToken);
    }

    public async Task<HerdrPaneInfo> PaneGetAsync(string paneId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paneId);
        var result = await SendRequestAsync("pane.get", new HerdrPaneTargetParams(paneId), cancellationToken);
        return DeserializeRequired<HerdrPaneEnvelope>(result, "pane.get").Pane;
    }

    public async Task<IReadOnlyList<HerdrPaneInfo>> PaneListAsync(
        string? workspaceId,
        CancellationToken cancellationToken)
    {
        var result = await SendRequestAsync(
            "pane.list",
            new HerdrPaneListParams(workspaceId),
            cancellationToken);
        return DeserializeRequired<HerdrPaneListEnvelope>(result, "pane.list").Panes;
    }

    public async Task<HerdrPaneProcessInfo> PaneProcessInfoAsync(
        string paneId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paneId);
        var observed = await SendCoreAsync(
            "pane.process_info",
            new HerdrPaneProcessInfoParams(paneId),
            identifyServer: _processTable is not null,
            cancellationToken);
        var info = DeserializeRequired<HerdrPaneProcessInfoEnvelope>(observed.Result, "pane.process_info").ProcessInfo;
        var counted = false;
        if (_processTable is not null
            && HerdrPaneProcessCensus.TryParseInstance(observed.InstanceId, out var herdrPid, out var herdrStarted))
            info = HerdrPaneProcessCensus.Augment(info, herdrPid, herdrStarted, _processTable, out counted);
        if (!counted)
            WarnIfProcessListMayBeShort(paneId, info);
        return info;
    }

    public async Task<HerdrPaneReadResult> PaneReadAsync(
        string paneId,
        string source,
        bool stripAnsi,
        int? lines,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paneId);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        var result = await SendRequestAsync(
            "pane.read",
            new HerdrPaneReadParams(paneId, source, stripAnsi, lines),
            cancellationToken);
        return DeserializeRequired<HerdrPaneReadEnvelope>(result, "pane.read").Read;
    }

    public async Task PaneSendTextAsync(string paneId, string text, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paneId);
        ArgumentNullException.ThrowIfNull(text);
        await SendRequestAsync(
            "pane.send_text",
            new HerdrPaneSendTextParams(paneId, text),
            cancellationToken);
    }

    public async Task PaneSendKeysAsync(
        string paneId,
        IReadOnlyList<string> keys,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paneId);
        ArgumentNullException.ThrowIfNull(keys);
        await SendRequestAsync(
            "pane.send_keys",
            new HerdrPaneSendKeysParams(paneId, keys),
            cancellationToken);
    }

    public async Task PaneCloseAsync(string paneId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paneId);
        await SendRequestAsync("pane.close", new HerdrPaneTargetParams(paneId), cancellationToken);
    }

    public async Task TabCloseAsync(string tabId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);
        await SendRequestAsync("tab.close", new HerdrTabTargetParams(tabId), cancellationToken);
    }

    private T DeserializeRequired<T>(JsonElement result, string method)
    {
        try
        {
            var value = result.Deserialize<T>(_jsonOptions);
            if (value is null)
                throw new HerdrProtocolException($"Herdr returned a null '{method}' result.");
            return value;
        }
        catch (JsonException ex)
        {
            throw new HerdrProtocolException($"Herdr returned a malformed '{method}' result.", ex);
        }
    }

    /// <summary>
    /// Opens Herdr's long-lived <c>events.subscribe</c> stream. The initial acknowledgement is
    /// consumed internally; each subsequent event envelope is yielded intact. <paramref name="afterSubscribed"/> runs
    /// once the acknowledgement arrives, before any event is read (GitHub #250: take a snapshot there). An error line
    /// on the stream (herdr 0.9's <c>events_lost</c>) throws <see cref="HerdrApiException"/>.
    /// </summary>
    public async IAsyncEnumerable<HerdrEvent> SubscribeEventsAsync(
        IReadOnlyCollection<HerdrSubscription> subscriptions,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        Func<CancellationToken, Task>? afterSubscribed = null)
    {
        ArgumentNullException.ThrowIfNull(subscriptions);
        EnsureEnabled();

        // A subscription has no ping response on its own pipe. Prove compatibility before opening
        // the long-lived stream, rather than accepting an arbitrary server that happens to speak NDJSON.
        await ConnectAndValidateAsync(cancellationToken);

        var request = new HerdrRequest(Guid.NewGuid().ToString("N"), "events.subscribe", new { subscriptions });
        var (subscription, _) = await OpenRequestAsync(ResolveSocketPath(), request, true, cancellationToken);
        await using var connection = subscription;
        // GitHub #250: herdr 0.9 subscriptions start with live events (no replayed history), so a caller's
        // initial snapshot runs here, after the acknowledgement: events from now on wait in the pipe.
        if (afterSubscribed is not null)
            await afterSubscribed(cancellationToken);

        while (true)
        {
            using var message = await ReadResponseAsync(connection.Reader, cancellationToken);
            var root = message.RootElement;
            // GitHub #250: herdr 0.9 ends a subscription with one error line under its request id: events_lost
            // when this reader fell behind retained history, server_unavailable when history is gone.
            if (root.TryGetProperty("error", out _) && !root.TryGetProperty("event", out _))
                _ = RequireResult(message, request.Id, allowSuffixedId: true);
            if (!root.TryGetProperty("event", out var eventName)
                || !root.TryGetProperty("data", out var data)
                || eventName.ValueKind != JsonValueKind.String)
            {
                throw new HerdrProtocolException("Herdr emitted a malformed subscription event.");
            }

            yield return new HerdrEvent(eventName.GetString()!, data.Clone());
        }
    }

    // Only these replies are safe to abandon as unavailable. A new method may change the pane.
    private static bool IsRead(string method) => method is
        "ping" or "workspace.get" or "workspace.list" or "tab.get" or "tab.list" or
        "pane.get" or "pane.list" or "pane.process_info" or "pane.read" or "agent.list";

    private async Task<(HerdrConnection Connection, JsonElement Result)> OpenRequestAsync(
        string endpoint, HerdrRequest request, bool subscribing, CancellationToken cancellationToken)
    {
        var boundedReply = IsRead(request.Method) || request.Method == "events.subscribe";
        var timeoutMs = Math.Max(1, _settings.ConnectTimeoutMs);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs), _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        HerdrConnection? connection = null;
        try
        {
            connection = await HerdrTransport.ConnectAsync(endpoint, linked.Token);
            // The caller owns a change from the first possible write. A canceled write can
            // already have reached Herdr, and an unreachable verdict refunds a queue attempt.
            var result = await RequestAsync(endpoint, connection, request, subscribing,
                boundedReply ? linked.Token : cancellationToken);
            return (connection, result);
        }
        catch (Exception ex)
        {
            if (connection is not null) await connection.DisposeAsync();
            if (connection is not null && !boundedReply &&
                ex is IOException or SocketException or HerdrBackendUnavailableException)
                throw new HerdrResultUnknownException($"Herdr '{request.Method}' lost its reply, result unknown.", ex);
            if (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
                throw new HerdrBackendUnavailableException(
                    $"Herdr is unavailable: '{request.Method}' at '{endpoint}' did not complete within {timeoutMs} ms.", ex);
            if (ex is IOException or SocketException or UnauthorizedAccessException || connection is null && ex is ArgumentException)
                throw new HerdrBackendUnavailableException($"Herdr is unavailable: could not reach endpoint '{endpoint}'.", ex);
            throw;
        }
    }

    private async Task<JsonElement> RequestAsync(string endpoint, HerdrConnection connection,
        HerdrRequest request, bool subscribing, CancellationToken cancellationToken)
    {
        var profile = _profile;
        if (profile?.Matches(endpoint, connection.InstanceId) != true)
            profile = null;
        profile?.RequireAvailable(request.Method);
        var json = JsonSerializer.Serialize(request, _jsonOptions);
        await connection.Stream.WriteAsync(Encoding.UTF8.GetBytes(json + "\n"), cancellationToken);
        using var response = await ReadResponseAsync(connection.Reader, cancellationToken);
        try
        {
            // Only the initial correlated response can describe method support.
            return RequireResult(response, request.Id, allowSuffixedId: subscribing);
        }
        catch (HerdrApiException ex)
        {
            ex.SubscriptionRejected = subscribing;
            if (ex.Code == "unknown_method")
                profile?.LearnUnsupported(request.Method);
            throw;
        }
    }

    private static async Task<JsonDocument> ReadResponseAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        try
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
                throw new HerdrBackendUnavailableException("Herdr closed its named-pipe connection without a response.");
            return JsonDocument.Parse(line);
        }
        catch (IOException ex)
        {
            throw new HerdrBackendUnavailableException("Herdr's named-pipe connection failed while waiting for a response.", ex);
        }
        catch (JsonException ex)
        {
            throw new HerdrProtocolException("Herdr returned invalid JSON over its named pipe.", ex);
        }
    }

    private static JsonElement RequireResult(
        JsonDocument response,
        string requestId,
        bool allowSuffixedId = false)
    {
        var root = response.RootElement;
        if (!root.TryGetProperty("id", out var idElement))
            throw new HerdrProtocolException("Herdr returned a response with a missing or mismatched request id.");

        var responseId = idElement.GetString();
        var idMatches = string.Equals(responseId, requestId, StringComparison.Ordinal)
            || (allowSuffixedId
                && responseId is not null
                && responseId.StartsWith(requestId + ":", StringComparison.Ordinal));
        if (!idMatches)
            throw new HerdrProtocolException("Herdr returned a response with a missing or mismatched request id.");

        if (root.TryGetProperty("error", out var error))
        {
            var code = error.TryGetProperty("code", out var codeElement) ? codeElement.GetString() : null;
            var message = error.TryGetProperty("message", out var messageElement) ? messageElement.GetString() : null;
            throw new HerdrApiException(code ?? "unknown", message ?? "Herdr returned an unspecified error.");
        }

        if (!root.TryGetProperty("result", out var result))
            throw new HerdrProtocolException("Herdr returned neither result nor error.");

        return result.Clone();
    }

    private void EnsureEnabled()
    {
        if (!_settings.Enabled)
            throw new HerdrBackendUnavailableException(
                "Herdr backend is disabled. Set SessionRunner:Herdr:Enabled=true before selecting it for a session.");
    }

    private sealed record HerdrRequest(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("method")] string Method,
        [property: JsonPropertyName("params")] object? Parameters);
}

public sealed record HerdrServerInfo(string Version, int Protocol, string? InstanceId = null)
{
    internal bool SupportsGuardedDisposal => InstanceId is not null && HerdrProtocols.DisposalVerified.Contains(Protocol);

    /// <summary>GitHub #263: the protocol is at or above the floor but outside <see cref="HerdrProtocols.IsVerified"/> (20-22).</summary>
    public bool Unverified { get; init; }

    /// <summary>GitHub #250: herdr 0.9's <c>ping.capabilities</c>; null from herdr 0.8.x, which sends none.</summary>
    public HerdrServerCapabilities? Capabilities { get; init; }
}

/// <summary>
/// GitHub #250: herdr 0.9's <c>ping.capabilities</c> (its <c>ServerCapabilities</c>): server lifecycle features, each
/// optional on the wire (a missing one reads false or null). New ones are added as optional fields upstream.
/// </summary>
public sealed record HerdrServerCapabilities(bool LiveHandoff, bool DetachedServerDaemon, int? EndpointProtocolGeneration,
    bool SurfaceInterest, bool HealthCheck, bool SshAgentRegistration)
{
    internal static HerdrServerCapabilities? From(JsonElement pong)
    {
        if (!pong.TryGetProperty("capabilities", out var caps) || caps.ValueKind != JsonValueKind.Object)
            return null;
        return new(Flag("live_handoff"), Flag("detached_server_daemon"),
            caps.TryGetProperty("endpoint_protocol_generation", out var generation) && generation.ValueKind == JsonValueKind.Number
                && generation.TryGetInt32(out var value) ? value : null,
            Flag("surface_interest"), Flag("health_check"), Flag("ssh_agent_registration"));

        bool Flag(string name) => caps.TryGetProperty(name, out var flag) && flag.ValueKind == JsonValueKind.True;
    }
}

/// <summary>
/// One <c>events.subscribe</c> entry. Subscribe types are dotted (<c>pane.closed</c>); the wire
/// event name on the stream is underscored (<c>pane_closed</c>) — both measured (CARD-0162).
/// <see cref="PaneId"/> is required by schema for <c>pane.agent_status_changed</c> and omitted
/// when null for type-only global entries.
/// </summary>
public sealed record HerdrSubscription(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("pane_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? PaneId = null);

public sealed record HerdrEvent(string Name, JsonElement Data);

/// <summary>
/// Subscribe TYPE (dotted) ↔ wire EVENT name pairs measured against herdr 0.8.2.
/// Status events are also dotted on the live stream (CARD-0163 R9, 2026-08-26), despite the
/// schema's underscored event type. Consumers must use these constants — never ad-hoc string matches.
/// </summary>
public static class HerdrEventTypes
{
    public const string PaneClosedSubscribe = "pane.closed";
    public const string PaneClosedWire = "pane_closed";

    public const string PaneExitedSubscribe = "pane.exited";
    public const string PaneExitedWire = "pane_exited";

    public const string PaneAgentStatusChangedSubscribe = "pane.agent_status_changed";
    /// <summary>Schema spelling retained for compatibility with older herdr implementations.</summary>
    public const string PaneAgentStatusChangedWire = "pane_agent_status_changed";
    /// <summary>Measured live-stream spelling (herdr 0.8.2, CARD-0163 R9).</summary>
    public const string PaneAgentStatusChangedWireDotted = "pane.agent_status_changed";
}

public class HerdrProtocolException : Exception
{
    public HerdrProtocolException(string message, Exception? innerException = null) : base(message, innerException) { }
}

public sealed class HerdrProtocolMismatchException : HerdrProtocolException
{
    private HerdrProtocolMismatchException(string message) : base(message) { }

    /// <summary>GitHub #250: herdr is older than <see cref="HerdrSettings.MinProtocol"/>.</summary>
    public static HerdrProtocolMismatchException TooOld(int minimum, int actual, string version) =>
        new($"Herdr protocol mismatch: this runner requires protocol {minimum} or newer, but Herdr {version} reports {actual}. Upgrade herdr, "
            + $"or lower SessionRunner:Herdr:MinProtocol to {actual} to try it (with warnings while SessionRunner:Herdr:AllowUnverifiedProtocol is true).");

    /// <summary>GitHub #263: a protocol outside the verified range while <see cref="HerdrSettings.AllowUnverifiedProtocol"/> is false.</summary>
    public static HerdrProtocolMismatchException Unverified(int actual, string version) =>
        new($"Herdr protocol mismatch: Herdr {version} reports protocol {actual}, outside the range this runner is verified against "
            + $"({HerdrProtocols.VerifiedRange}). Use a verified herdr, or set SessionRunner:Herdr:AllowUnverifiedProtocol to true to try it, with warnings.");
}

public sealed class HerdrApiException : Exception
{
    public HerdrApiException(string code, string message) : base($"Herdr API error '{code}': {message}")
    {
        Code = code;
    }

    public string Code { get; }
    internal bool SubscriptionRejected { get; set; }
}

public sealed class HerdrBackendUnavailableException : Exception
{
    public HerdrBackendUnavailableException(string message, Exception? innerException = null) : base(message, innerException) { }
}

/// <summary>CARD-0187 / CARD-0224: herdr-lane launch failed (wrong kind, detection timeout, non-PowerShell shell, occupied pane).</summary>
public sealed class HerdrLaunchException : Exception
{
    public const string CodePaneOccupied = "pane_occupied";
    public const string CodePaneShell = "pane_shell";
    public const string CodeDetectTimeout = "detect_timeout";

    public HerdrLaunchException(string message, string? code = null) : base(message)
    {
        Code = code;
    }

    public string? Code { get; }
}
