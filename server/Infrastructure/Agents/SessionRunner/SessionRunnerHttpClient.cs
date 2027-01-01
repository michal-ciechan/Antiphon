using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Antiphon.Resilience;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Resilience;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Agents.SessionRunner;

public sealed class SessionRunnerHttpClient : ISessionRunnerClient, IDirectWorkspaceSlotClient, IDirectRepoCommandClient
{
    public const string WorkspaceSlotClientName = "session-runner-workspace-slots";

    public async Task<PhoneHomeWorkspaceMirrorResponse> LeaseWorkspaceSlotAsync(
        PhoneHomeWorkspaceMirrorRequest request, CancellationToken ct)
    {
        var lease = await SendWorkspaceSlotAsync<PhoneHomeWorkspaceMirrorResponse>("lease", request, ct);
        if (!WorkspaceSlotCodes.IsSlotPath(lease.Path) || string.IsNullOrWhiteSpace(lease.SlotId) || lease.Generation is null or <= 0)
            throw new JsonException("Invalid workspace slot lease receipt.");
        return lease;
    }

    public Task<WorkspaceSlotLedgerView> GetWorkspaceSlotLedgerAsync(CancellationToken ct) =>
        SendWorkspaceSlotAsync<WorkspaceSlotLedgerView>("ledger", null, ct);

    public Task<PhoneHomeWorkspacePublishResponse> PublishWorkspaceSlotAsync(DirectWorkspaceSlotPublish request, CancellationToken ct) =>
        SendWorkspaceSlotAsync<PhoneHomeWorkspacePublishResponse>("publish", request, ct);

    public Task<PhoneHomeWorkspaceSlotReleaseResponse> ReleaseWorkspaceSlotAsync(
        DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotReleaseRequest> request, CancellationToken ct) =>
        SendWorkspaceSlotAsync<PhoneHomeWorkspaceSlotReleaseResponse>("release", request, ct);

    public Task<PhoneHomeWorkspaceSlotColdResetResponse> ColdResetWorkspaceSlotsAsync(
        DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotColdResetRequest> request, string? operatorToken, CancellationToken ct) =>
        SendWorkspaceSlotAsync<PhoneHomeWorkspaceSlotColdResetResponse>("cold-reset", request, ct, operatorToken);

    public Task<PhoneHomeWorkspaceSlotQuarantineReleaseResponse> ReleaseWorkspaceSlotQuarantineAsync(
        DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotQuarantineReleaseRequest> request, string? operatorToken, CancellationToken ct) =>
        SendWorkspaceSlotAsync<PhoneHomeWorkspaceSlotQuarantineReleaseResponse>("quarantine-release", request, ct, operatorToken);

    private async Task<T> SendWorkspaceSlotAsync<T>(string operation, object? request, CancellationToken ct, string? operatorToken = null)
    {
        var address = _httpClient.BaseAddress!;
        if (!address.IsLoopback)
            throw new InvalidOperationException("Direct workspace operations require the loopback runner.");
        using var client = _httpClientFactory.CreateClient(WorkspaceSlotClientName);
        // A null request is the ledger read (GET); every other operation posts its body.
        using var message = new HttpRequestMessage(request is null ? HttpMethod.Get : HttpMethod.Post,
            new Uri(address, DirectWorkspaceSlotWire.Route + "/" + operation))
            { Content = request is null ? null : JsonContent.Create(request, options: JsonOptions) };
        if (RunnerHttpCredentials.Read(_settings.WorkspaceSlotSecretPath) is { } secret)
            message.Headers.Add(PhoneHomeProtocol.SecretHeader, secret);
        if (operatorToken is not null)
            message.Headers.Add(RunnerHttpCredentials.OperatorHeader, operatorToken);
        using var response = await client.SendAsync(message, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new RunnerProblemException(401, "Direct workspace slot authentication failed.", "workspace_slot_unauthorized");
        // Review ac67d67a A-3: the server forwards only a token it already accepted, so the runner refusing it means the
        // runner reads a different operator token file, not that the operator's token is wrong.
        if (response.StatusCode == HttpStatusCode.Forbidden)
            throw operatorToken is null
                ? new RunnerProblemException(403, "An operator credential is required.", "workspace_slot_operator_required")
                : new RunnerProblemException(502, "The desktop runner refused the operator token this server accepted: the runner's operator token file (Operator:TokenPath) does not hold the server's token.",
                    "workspace_slot_runner_operator_mismatch");
        await ThrowForRunnerProblemAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct)
            ?? throw new JsonException("Missing workspace slot receipt.");
    }

    /// <summary>GitHub #256: starts a Command schedule's run on the direct runner (<see cref="DirectRepoCommandWire"/>).</summary>
    public Task<PhoneHomeRepoCommandStatus?> RunRepoCommandAsync(PhoneHomeRunRepoCommandRequest request, CancellationToken ct) =>
        SendRepoCommandAsync(HttpMethod.Post, DirectRepoCommandWire.Route, request, request.RunId, ct);

    /// <summary>GitHub #256: how a run on the direct runner is doing.</summary>
    public Task<PhoneHomeRepoCommandStatus?> RepoCommandStatusAsync(PhoneHomeRepoCommandStatusRequest request, CancellationToken ct) =>
        SendRepoCommandAsync(HttpMethod.Get, DirectRepoCommandWire.Route + "/" + request.RunId.ToString("D"), null, request.RunId, ct);

    /// <summary>
    /// GitHub #256: one repo-command request to the loopback runner, with the transport secret the direct workspace slots use, on the
    /// no-redirect, no-proxy client. A missing secret, a non-loopback runner or a refused secret ends the run with that reason (nothing
    /// ran, and asking again would not help); a runner that is not listening, not opted in or did not answer is null.
    /// </summary>
    private async Task<PhoneHomeRepoCommandStatus?> SendRepoCommandAsync(HttpMethod method, string relative, object? body, Guid runId, CancellationToken ct)
    {
        var address = _httpClient.BaseAddress!;
        if (!address.IsLoopback)
            return RepoCommandRefused(runId, "Commands on the desktop runner need a loopback SessionRunner:BaseUrl.");
        if (RunnerHttpCredentials.Read(_settings.WorkspaceSlotSecretPath) is not { } secret)
            return RepoCommandRefused(runId, "This server has no readable transport secret (SessionRunner:WorkspaceSlotSecretPath); the desktop runner's commands need it.");
        try
        {
            using var client = _httpClientFactory.CreateClient(WorkspaceSlotClientName);
            using var message = new HttpRequestMessage(method, new Uri(address, relative));
            if (body is not null)
                message.Content = JsonContent.Create(body, options: JsonOptions);
            message.Headers.Add(PhoneHomeProtocol.SecretHeader, secret);
            using var response = await client.SendAsync(message, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return RepoCommandRefused(runId, "The desktop runner refused this server's transport secret (SessionRunner:WorkspaceSlotSecretPath must name the same secret on both).");
            if (!response.IsSuccessStatusCode)
                return null;
            var status = await response.Content.ReadFromJsonAsync<PhoneHomeRepoCommandStatus>(JsonOptions, ct);
            return status?.RunId == runId ? status : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            return null;
        }
    }

    private static PhoneHomeRepoCommandStatus RepoCommandRefused(Guid runId, string why) =>
        new(runId, PhoneHomeRepoCommandStatus.Done, Error: why);

    public async Task<WorkspaceRepositoryIdentityResult> ReadWorkspaceRepositoryIdentityAsync(WorkspaceRepositoryIdentityRequest request, CancellationToken ct)
    {
        if (request.Version != 1 || !WorkspaceRepositoryIdentityRequest.Supported(await GetCapabilitiesAsync(ct)))
            return new(WorkspaceRepositoryIdentityOutcome.Held, "identity_unsupported");
        using var response = await _httpClient.PostAsJsonAsync(
            $"sessions/{request.SessionId}/workspace-repository-identity", request, JsonOptions, ct);
        if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.NotImplemented)
            return new(WorkspaceRepositoryIdentityOutcome.Held, "identity_unsupported");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<WorkspaceRepositoryIdentityResult>(JsonOptions, ct)
            ?? new(WorkspaceRepositoryIdentityOutcome.Unknown, "identity_inspection_unavailable");
    }
    public async Task<WorkspaceParkResult> ParkWorkspaceAsync(WorkspaceParkCommand request, CancellationToken ct)
    {
        if (request.Version != 1 || !WorkspaceParkCommand.Supported(await GetCapabilitiesAsync(ct)))
            return new(WorkspaceParkOutcome.Held, "park_unsupported");
        using var response = await _httpClient.PostAsJsonAsync(
            $"sessions/{request.SessionId}/workspace-park", request, JsonOptions, ct);
        if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.NotImplemented)
            return new(WorkspaceParkOutcome.Held, "park_unsupported");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<WorkspaceParkResult>(JsonOptions, ct)
            ?? new(WorkspaceParkOutcome.Unknown, "park_inspection_unavailable");
    }
    public async Task<TerminalSeatObservation> ObserveTerminalSeatAsync(
        Guid sessionId, TerminalSeatObservationRequest request, CancellationToken ct)
    {
        using var response = await _httpClient.PostAsJsonAsync(
            $"sessions/{sessionId}/terminal-seat-observation", request, JsonOptions, ct);
        if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.NotImplemented)
            throw new NotSupportedException("Terminal seat observation is unsupported.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TerminalSeatObservation>(JsonOptions, ct)
            ?? throw new JsonException("Missing terminal seat observation.");
    }

    public async Task<TerminalSeatReleaseResult> ReleaseTerminalSeatAsync(
        Guid sessionId, TerminalSeatReleaseRequest request, CancellationToken ct)
    {
        if ((request.ParkVersion != 1 || request.Publication is not null)
            && !request.Supported(await GetCapabilitiesAsync(ct)))
            return new(sessionId, request.ActionId, TerminalSeatReleaseOutcome.Unsupported, null);
        using var response = await _httpClient.PostAsJsonAsync(
            $"sessions/{sessionId}/release-terminal-seat", request, JsonOptions, ct);
        if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.NotImplemented)
            return new(sessionId, request.ActionId, TerminalSeatReleaseOutcome.Unsupported, null);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TerminalSeatReleaseResult>(JsonOptions, ct)
            ?? new(sessionId, request.ActionId, TerminalSeatReleaseOutcome.Unresolved, null);
    }

    private static readonly TimeSpan CapabilityProbeTtl = TimeSpan.FromMinutes(5);
    // CARD-2407: after a failed probe the next one may start this soon, not a whole TTL later.
    private static readonly TimeSpan CapabilityProbeFailureTtl = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CapabilityProbeTimeout = TimeSpan.FromSeconds(5);
    /// <summary>
    /// CARD-2407: the problem code when no capability snapshot exists and the probe failed with a
    /// definite transport answer (nothing listening, an HTTP error other than 404, a bad body).
    /// </summary>
    public const string CapabilitiesUnavailableCode = "runner_capabilities_unavailable";
    // CARD-2445: retry pauses for a capability read refused without a definite answer; 3.75 s in
    // all, inside CapabilityProbeTimeout.
    private static readonly TimeSpan[] CapabilityRefusalBackoff =
    [
        TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2),
    ];
    /// <summary>
    /// Named client for the /events SSE stream: registered with an INFINITE timeout, because
    /// HttpClient.Timeout covers the whole response body and the default 100 s tore the stream
    /// down every 100 s (events in the reconnect gaps were lost). Any received line resets the
    /// idle watchdog in <see cref="StreamEventsAsync"/>, including unrecognized comments.
    /// Keepalive comments are the runner's ordinary silence-breaker, not a readiness deadline.
    /// </summary>
    public const string EventStreamClientName = "session-runner-events";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SessionRunnerSettings _settings;
    private readonly GrokRulesSettings _rulesSettings;
    private readonly TimeProvider _time;
    private readonly IOptionsMonitor<ResilienceSettings>? _resilience;
    private readonly HostStatsSettings _hostStats;
    private readonly object _capabilityGate = new();
    // CARD-2407: the last-known-good snapshot. Only a successful probe writes it; a failed probe
    // never replaces it with null.
    private RunnerCapabilitiesDto? _cachedCapabilities;
    // CARD-2445/2407: the latest probe's failure; null after a success.
    private RunnerCapabilitiesProbe? _capabilityFailure;
    // When the next probe may start: a TTL after a success, CapabilityProbeFailureTtl after a failure.
    private DateTimeOffset _capabilitiesRefreshDue = DateTimeOffset.MinValue;
    private Task? _capabilityProbe;
    private readonly PtyReadHold<SessionRunnerBufferDto> _bufferHold = new();
    private readonly PtyReadHold<SessionRunnerSnapshotDto> _snapshotHold = new();
    private readonly PtyReadHold<SessionRunnerSnapshotDto> _screenHold = new();
    private readonly TranscriptReadHold _transcriptHold = new();

    public SessionRunnerHttpClient(
        HttpClient httpClient,
        IHttpClientFactory httpClientFactory,
        IOptions<SessionRunnerSettings> settings,
        IOptions<GrokRulesSettings>? rulesSettings = null,
        TimeProvider? time = null,
        IOptionsMonitor<ResilienceSettings>? resilience = null,
        IOptions<HostStatsSettings>? hostStats = null)
    {
        _httpClient = httpClient;
        _httpClientFactory = httpClientFactory;
        _settings = settings.Value;
        _rulesSettings = rulesSettings?.Value ?? new();
        _time = time ?? TimeProvider.System;
        _resilience = resilience;
        _hostStats = hostStats?.Value ?? new HostStatsSettings();
        _absenceKey = new(() => AbsenceEvidenceKey.TryLoad(_settings.AbsenceEvidence.KeyPath, out _));
        _httpClient.BaseAddress = new Uri(_settings.BaseUrl.TrimEnd('/') + "/");
    }

    private async Task<HttpResponseMessage> SendReadAsync(
        string relative,
        string operation,
        CancellationToken ct,
        ResilienceBudget? budget = null,
        string? ifNoneMatch = null)
    {
        var client = ResilienceReadClients.Select(
            _httpClientFactory, _httpClient, ResilienceClientNames.RunnerRead);
        using var request = CreateReadRequest(relative, operation, budget, ifNoneMatch);
        return await client.SendAsync(request, ct).ConfigureAwait(false);
    }

    private HttpRequestMessage CreateReadRequest(
        string relative, string operation, ResilienceBudget? budget, string? ifNoneMatch = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, relative);
        if (!string.IsNullOrEmpty(ifNoneMatch))
            request.Headers.TryAddWithoutValidation("If-None-Match", "\"" + ifNoneMatch + "\"");
        var settings = _resilience?.CurrentValue ?? new ResilienceSettings();
        var profile = operation == ResilienceOperations.RunnerList ? ResilienceProfiles.RunnerList : null;
        // The read client timeout is infinite while resilience is enabled, so the typed
        // client's RequestTimeoutSeconds has to cap the pipeline or a read runs to 120s.
        budget ??= ResilienceBudget.Start(
            _time,
            settings,
            profile,
            TimeSpan.FromSeconds(Math.Max(1, _settings.RequestTimeoutSeconds)));
        ResilienceRequest.Stamp(request, operation, budget);
        ResilienceRequest.CopyDefaultHeaders(_httpClient, request);
        return request;
    }

    private async Task<T?> ReadJsonAsync<T>(string relative, string operation, CancellationToken ct, ResilienceBudget? budget = null)
        where T : class
    {
        using var response = await SendReadAsync(relative, operation, ct, budget).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct).ConfigureAwait(false);
    }

    private async Task<T> ReadRequiredJsonAsync<T>(string relative, string operation, CancellationToken ct, ResilienceBudget? budget = null)
        where T : class
    {
        return await ReadJsonAsync<T>(relative, operation, ct, budget).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Session runner returned an empty response.");
    }

    private async Task<T> ReadGeneratedAsync<T>(
        string relative, string operation, JsonTypeInfo<T> type, bool boundedTranscript, CancellationToken ct)
        where T : class
    {
        var client = ResilienceReadClients.Select(
            _httpClientFactory, _httpClient, ResilienceClientNames.RunnerRead);
        using var request = CreateReadRequest(relative, operation, budget: null);
        return await AdmittedResponseStream.ReadAsync(client, request,
            async (stream, token) =>
            {
                var input = boundedTranscript ? new TranscriptPageReadStream(stream) : stream;
                try
                {
                    return await JsonSerializer.DeserializeAsync(input, RunnerReadJson.Use(type), token)
                        .ConfigureAwait(false) ?? throw new InvalidOperationException("Session runner returned an empty response.");
                }
                catch (JsonException)
                {
                    // The buffered read observed transport failures before JSON failures. Finish the
                    // failed stream under the same limits so a socket reset keeps its retry verdict.
                    await input.CopyToAsync(Stream.Null, token).ConfigureAwait(false);
                    throw;
                }
            },
            ct).ConfigureAwait(false);
    }

    public async Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
    {
        GrokRulesLaunchValidation.Validate(spec, _rulesSettings);
        if (spec.GrokRulesPayload is not null
            && (await ReadLaunchCapabilitiesAsync(ct))?.Features?.Contains(GrokRulesTransport.Capability, StringComparer.Ordinal) != true)
            throw new ConflictException("Selected runner does not advertise grokRulesFileV1.", "grok_rules_transport_unsupported");
        if (await GetTranscriptCapabilityMismatchAsync(spec.Kind, ct) is { } mismatch)
            throw new RunnerCapabilityMismatchException(mismatch.Message);

        // CARD-0160: refuse a herdr launch before POSTing unless the runner advertises "herdr".
        // An old runner would ignore the unknown Backend field and silently launch a pty-host —
        // never silently remap (CARD-0111 §6). Null capabilities = no evidence = refuse.
        var backendWire = BackendWire(spec.Backend);
        if (backendWire == SessionBackends.Herdr
            && await GetSessionBackendCapabilityMismatchAsync(ct) is { } herdrMismatch)
        {
            throw new RunnerCapabilityMismatchException(herdrMismatch);
        }

        if (!string.IsNullOrWhiteSpace(spec.Herdr?.TabLabel)
            && await GetNamedTabPlacementCapabilityMismatchAsync(ct) is { } namedMismatch)
        {
            throw new RunnerCapabilityMismatchException(namedMismatch);
        }

        if (spec.AcceptedStartedAt is not null
            && await GetSessionGenerationCapabilityMismatchAsync(ct) is { } generationMismatch)
        {
            throw new RunnerCapabilityMismatchException(generationMismatch);
        }

        var request = new RunnerLaunchRequest(
            sessionId,
            spec.Exe,
            spec.Args,
            spec.Env,
            spec.Cwd,
            spec.Cols,
            spec.Rows,
            spec.MemoryLimitMb,
            // Claude writes the per-cwd JSONL we discover-and-tail; Grok persists its ACP update
            // stream to a deterministic per-session path (CARD-0080 S2); Codex writes a rollout
            // JSONL that has to be discovered under the same CARD-0006 rules as Claude's, because
            // it honours no session-id flag (CARD-0099 S1). OpenCode/Raw have no structured
            // transcript, so their sessions stay screen-only.
            TranscriptEnabled: TranscriptEnabledFor(spec.Kind),
            TranscriptFormat: TranscriptFormatFor(spec.Kind),
            Backend: backendWire,
            Herdr: spec.Herdr,
            GrokRulesPayload: spec.GrokRulesPayload,
            CommandLineBudgetChars: spec.CommandLineBudgetChars,
            VerificationBinding: spec.VerificationBinding,
            AcceptedStartedAt: spec.AcceptedStartedAt,
            RequiredPlatform: spec.RequiredPlatform,
            TaskLaunch: spec.TaskLaunch);
        var path = RunnerPlatformWire.IsSpecific(spec.RequiredPlatform)
            ? "sessions/platform-constrained"
            : "sessions";
        var response = await _httpClient.PostAsJsonAsync(path, request, JsonOptions, ct);
        if (path != "sessions" && response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            throw new ConflictException(
                "The session runner does not enforce platform requirements.",
                RunnerPlatformProblems.EnforcementUnsupported);
        }
        // CARD-0341: a runner refusal (herdr_gkp_env_missing, pane_occupied, …) carries its reason
        // in problem-details; surface that as the typed exception so the launch path stores the
        // runner's detail in FailureReason rather than "status code does not indicate success".
        await ThrowForRunnerProblemAsync(response, ct);
        response.EnsureSuccessStatusCode();
        var started = Map(await response.Content.ReadFromJsonAsync<RunnerSessionDto>(JsonOptions, ct)
            ?? throw new InvalidOperationException("Session runner returned an empty start response."));
        if (spec.AcceptedStartedAt is { } expected
            && !SessionGeneration.Equal(expected, started.AcceptedStartedAt))
        {
            throw new ConflictException(
                "The session runner did not echo the accepted launch generation.",
                SessionGeneration.NotEchoed);
        }

        return started;
    }

    /// <summary>
    /// Null for PtyHost on purpose — it is the pre-herdr default, so a new server in front of an
    /// old runner asks for exactly what that runner already does.
    /// </summary>
    public async Task<VerificationCustodyStatus> ReadVerificationCustodyAsync(
        VerificationExecutionBinding binding, bool seal, CancellationToken ct)
    {
        var path = $"sessions/{binding.Generation.SessionId:D}/executions/{binding.ExecutionId:D}/";
        using var response = seal
            ? await _httpClient.PostAsJsonAsync(path + "seal", binding, JsonOptions, ct)
            : await SendReadAsync(
                path + "custody?acceptedStartedAt="
                + Uri.EscapeDataString(binding.Generation.AcceptedStartedAt.ToString("O")),
                ResilienceOperations.RunnerVerificationCustody,
                ct);
        return await ReadVerificationCustodyResponseAsync(response, ct);
    }

    public async Task<VerificationCustodyStatus> RecoverDeadVerificationCustodyAsync(
        VerificationExecutionBinding binding, CancellationToken ct)
    {
        var path = $"sessions/{binding.Generation.SessionId:D}/executions/{binding.ExecutionId:D}/recover-dead-host";
        using var response = await _httpClient.PostAsJsonAsync(path, binding, JsonOptions, ct);
        return await ReadVerificationCustodyResponseAsync(response, ct);
    }

    private static async Task<VerificationCustodyStatus> ReadVerificationCustodyResponseAsync(
        HttpResponseMessage response, CancellationToken ct)
    {
        await ThrowForRunnerProblemAsync(response, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<VerificationCustodyStatus>(JsonOptions, ct)
            ?? throw new ConflictException("verification_custody_missing_response");
    }

    public static string? BackendWire(SessionBackend backend) =>
        backend == SessionBackend.Herdr ? SessionBackends.Herdr : null;

    /// <summary>
    /// Returns an error message when the runner cannot host herdr. Capabilities without the
    /// backend, or a runner that answered with none (an older runner), refuse — never fall back
    /// to pty-host. A failed probe with no snapshot throws a transient error instead (CARD-2407).
    /// </summary>
    public async Task<string?> GetSessionBackendCapabilityMismatchAsync(CancellationToken ct)
    {
        var cached = await ReadLaunchCapabilitiesAsync(ct);

        if (cached?.SessionBackends is { } backends
            && backends.Contains(SessionBackends.Herdr, StringComparer.OrdinalIgnoreCase))
            return null;

        var supported = cached?.SessionBackends is { Count: > 0 } listed
            ? string.Join(", ", listed)
            : "none (older runner)";
        var build = DescribeBuild(cached?.Build);
        return $"The session runner at :17204 cannot host a herdr session — it reports SessionBackends={supported}{build}. "
            + "Launching anyway would silently open a pty-host (CARD-0160 / CARD-0112). Rebuild and restart it: "
            + "scripts/antiphon restart-session-runner.";
    }

    private async Task<string?> GetNamedTabPlacementCapabilityMismatchAsync(CancellationToken ct)
    {
        var cached = await ReadLaunchCapabilitiesAsync(ct);
        if (cached?.Features is { } features
            && features.Contains(RunnerCapabilityFeatures.HerdrNamedTabPlacement, StringComparer.OrdinalIgnoreCase))
            return null;

        var build = DescribeBuild(cached?.Build);
        return $"The session runner does not advertise {RunnerCapabilityFeatures.HerdrNamedTabPlacement}{build}. "
            + "Rebuild and restart it: scripts/antiphon restart-session-runner.";
    }

    private async Task<string?> GetSessionGenerationCapabilityMismatchAsync(CancellationToken ct)
    {
        var cached = await ReadLaunchCapabilitiesAsync(ct);
        if (cached?.Features is { } features
            && features.Contains(RunnerCapabilityFeatures.SessionGenerationV1, StringComparer.OrdinalIgnoreCase))
            return null;

        var build = DescribeBuild(cached?.Build);
        return $"The session runner does not advertise {RunnerCapabilityFeatures.SessionGenerationV1}{build}. "
            + "Rebuild and restart it: scripts/antiphon restart-session-runner.";
    }

    /// <summary>
    /// CARD-2407: the one cache entry for every capability reader. A last-known-good snapshot is
    /// served at once; when it is due, a background probe refreshes it, and a failed refresh keeps
    /// it and is retried after <see cref="CapabilityProbeFailureTtl"/>. With no snapshot (never
    /// probed, or only failures so far) the caller awaits a fresh probe, or the one in flight,
    /// whatever the TTL says, so an old failure never answers for the runner on its own. The snapshot
    /// and the latest failure are read together, so a concurrent success cannot leave a caller with
    /// neither.
    /// </summary>
    private async Task<(RunnerCapabilitiesDto? Snapshot, RunnerCapabilitiesProbe? Failure)> EnsureCapabilitiesProbedAsync(
        CancellationToken ct)
    {
        Task? probe;
        lock (_capabilityGate)
        {
            var idle = _capabilityProbe is null || _capabilityProbe.IsCompleted;
            if (idle && (_cachedCapabilities is null || _time.GetUtcNow() >= _capabilitiesRefreshDue))
                _capabilityProbe = ProbeCapabilitiesAsync();

            if (_cachedCapabilities is { } cached)
                return (cached, null);
            probe = _capabilityProbe;
        }

        if (probe is not null)
            await probe.WaitAsync(ct);
        lock (_capabilityGate)
            return (_cachedCapabilities, _cachedCapabilities is null ? _capabilityFailure : null);
    }

    /// <summary>Test seam (CARD-2407): the capability probe in flight, or the last one, so a test can await a background refresh.</summary>
    internal Task CapabilityProbeTask
    {
        get { lock (_capabilityGate) return _capabilityProbe ?? Task.CompletedTask; }
    }

    /// <summary>Which agent kinds get a runner-side transcript tailer (see StartAsync's mapping).</summary>
    public static bool TranscriptEnabledFor(AgentKind kind) =>
        ProviderContractCatalog.For(kind).Transcript.State == AgentTuiCapabilityState.Supported;

    /// <summary>
    /// Which tailer the runner should use. Null for Claude on purpose — it is the pre-Grok default,
    /// so a new server in front of an old runner asks for exactly what that runner already does.
    /// </summary>
    public static string? TranscriptFormatFor(AgentKind kind)
    {
        var transcript = ProviderContractCatalog.For(kind).Transcript;
        if (transcript.State != AgentTuiCapabilityState.Supported)
            return null;
        // Claude's Format is the pre-Grok runner default; sending it would break old runners.
        return transcript.Format == TranscriptFormats.Claude ? null : transcript.Format;
    }

    /// <summary>
    /// Null on ANY failure — an old runner without the endpoint, an unreachable one, a malformed
    /// body. "I could not find out" must be indistinguishable from "this client cannot say", because
    /// the caller's conservative branch is the only correct answer to both: guessing modern here
    /// would size bodies for a pty that may be stripping every paste marker.
    /// </summary>
    public async Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct) =>
        (await ProbeCapabilitiesAsync(ct)).Capabilities;

    /// <summary>
    /// CARD-2445/2407: launch gates use the retrying probe. A last-known-good snapshot survives any
    /// failed refresh. With no snapshot, a failed probe throws before any POST (see
    /// <see cref="ThrowIfCapabilityProbeFailed"/>); null comes back only when the runner answered
    /// with no capabilities, which the caller reads as "does not advertise".
    /// </summary>
    public async Task<RunnerCapabilitiesDto?> ReadLaunchCapabilitiesAsync(CancellationToken ct)
    {
        var (cached, failure) = await EnsureCapabilitiesProbedAsync(ct).ConfigureAwait(false);
        ThrowIfCapabilityProbeFailed(cached, failure);
        return cached;
    }

    /// <summary>CARD-1424 D-7: the same read, with the failure classified by <see cref="RunnerCapabilitiesFailure"/>.</summary>
    public async Task<RunnerCapabilitiesProbe> ProbeCapabilitiesAsync(CancellationToken ct)
    {
        try
        {
            return RunnerCapabilitiesProbe.From(
                await ReadJsonAsync<RunnerCapabilitiesDto>("capabilities", ResilienceOperations.RunnerCapabilities, ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or NotSupportedException or JsonException
                                       or TaskCanceledException && !ct.IsCancellationRequested)
        {
            var (reason, definite) = RunnerCapabilitiesFailure.Classify(ex);
            return new RunnerCapabilitiesProbe(null, reason, definite);
        }
    }

    public async Task<RunnerCodexCliVersionDto?> GetCodexCliVersionAsync(RunnerCodexCliProbeRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8), _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            // This descriptor POST is deliberately outside admitted GET resilience and never retried.
            using var response = await _httpClient.PostAsJsonAsync("capabilities/codex-cli-version", request, JsonOptions, linked.Token);
            if (!response.IsSuccessStatusCode) return null;
            return await response.Content.ReadFromJsonAsync<RunnerCodexCliVersionDto>(JsonOptions, linked.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        { return null; }
    }

    public Task<RunnerHostStatsDto?> GetHostStatsAsync(CancellationToken ct) =>
        HostStatsReadAsync<RunnerHostStatsDto>("host-stats", _hostStats.RequestTimeoutMs, ct);

    public async Task<HostLoadHistoryPage?> GetHostLoadHistoryAsync(string? after, int limit, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3), _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var query = "host-stats/history?limit=" + limit.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + (after is null ? "" : "&after=" + Uri.EscapeDataString(after));
        using var response = await _httpClient.GetAsync(query, HttpCompletionOption.ResponseHeadersRead, linked.Token);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) throw new HostStatsUnsupportedException();
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(linked.Token);
        using var body = new MemoryStream(); var buffer = new byte[8192]; int read;
        while ((read = await input.ReadAsync(buffer, linked.Token)) != 0)
        {
            if (body.Length + read > 1048576) throw new InvalidDataException("host_load_batch_too_large");
            body.Write(buffer, 0, read);
        }
        return System.Text.Json.JsonSerializer.Deserialize<HostLoadHistoryPage>(body.ToArray(), JsonOptions);
    }

    public Task<RunnerHostSeriesDto?> GetHostSeriesAsync(string metric, string window, CancellationToken ct) =>
        HostStatsReadAsync<RunnerHostSeriesDto>(
            $"host-stats/series?metric={Uri.EscapeDataString(metric)}&window={Uri.EscapeDataString(window)}",
            _hostStats.SeriesTimeoutMs, ct);

    private async Task<T?> HostStatsReadAsync<T>(string relative, int timeoutMs, CancellationToken ct) where T : class
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs), _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            // Deliberately use the typed client. An admitted resilience read can exceed a poll tick.
            using var response = await _httpClient.GetAsync(relative, linked.Token);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                throw new HostStatsUnsupportedException();
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("Host stats runner request timed out.");
        }
    }

    /// <summary>
    /// CARD-0589: <c>POST /build-slots</c>. 200 is a grant, 409 a busy or memory-floor refusal (the
    /// problem body's top-level members); anything else, including an old runner's 404 and a
    /// connection failure, is null (cannot be asked).
    /// </summary>
    public async Task<RunnerBuildSlotAnswer?> AcquireBuildSlotAsync(BuildSlotRequest request, CancellationToken ct)
    {
        try
        {
            using var response = await _httpClient.PostAsJsonAsync("build-slots", request, JsonOptions, ct);
            if (response.StatusCode == System.Net.HttpStatusCode.OK)
            {
                var grant = await response.Content.ReadFromJsonAsync<BuildSlotGrant>(JsonOptions, ct);
                return grant is null ? null : new RunnerBuildSlotAnswer(grant);
            }
            if (response.StatusCode != System.Net.HttpStatusCode.Conflict)
                return null;
            using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = problem.RootElement;
            int Int(string name) => root.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : 0;
            long Long(string name) => root.TryGetProperty(name, out var v) && v.TryGetInt64(out var l) ? l : 0;
            return (root.TryGetProperty("type", out var type) ? type.GetString() : null) switch
            {
                BuildSlotProblemTypes.Busy => new RunnerBuildSlotAnswer(null,
                    Busy: new BuildSlotBusy(Int("occupied"), Int("budget"), Int("queuePosition"), Int("retryAfterMs"))),
                BuildSlotProblemTypes.MemoryFloor => new RunnerBuildSlotAnswer(null,
                    MemoryFloor: new BuildSlotMemoryFloor(Long("availableMb"), Long("floorMb"), Int("queuePosition"), Int("retryAfterMs"))),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException
                                       || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <summary>CARD-0589: <c>DELETE /build-slots/{leaseId}</c>; the runner reaps the lease anyway when this process dies.</summary>
    public async Task<bool> ReleaseBuildSlotAsync(Guid leaseId, CancellationToken ct)
    {
        try
        {
            using var response = await _httpClient.DeleteAsync($"build-slots/{leaseId:D}", ct);
            return response.StatusCode == System.Net.HttpStatusCode.NoContent;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return false;
        }
    }

    public async Task<string?> GetHealthAsync(CancellationToken ct)
    {
        try
        {
            using var response = await SendReadAsync("health", ResilienceOperations.RunnerHealth, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            return $"{(int)response.StatusCode} {body}";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                                       && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Uses one cached capability snapshot per TTL. The first launch waits for its bounded probe so
    /// an explicit refusal is caught before a process starts; later stale snapshots refresh in the
    /// background, mirroring PtyDeliveryProfile. A missing/failed answer remains no evidence.
    /// </summary>
    public async Task<RunnerCapabilityMismatch?> GetTranscriptCapabilityMismatchAsync(AgentKind kind, CancellationToken ct)
    {
        if (TranscriptFormatFor(kind) is null)
            return null;

        // No snapshot means the first caller gets the answer (or its bounded no-answer) before it
        // decides. Once one exists, refresh is intentionally background-only (CARD-2407 cache rules).
        var (cached, _) = await EnsureCapabilitiesProbedAsync(ct);

        return TranscriptMismatch(kind, cached, "The session runner at :17204",
            "Rebuild and restart it: scripts/antiphon restart-session-runner.");
    }

    /// <summary>The one verdict for every runner: only a list of formats that omits this one is a mismatch.</summary>
    internal static RunnerCapabilityMismatch? TranscriptMismatch(
        AgentKind kind, RunnerCapabilitiesDto? capabilities, string runner, string remedy)
    {
        if (TranscriptFormatFor(kind) is not { } format
            || capabilities?.TranscriptFormats is not { } formats
            || formats.Contains(format, StringComparer.OrdinalIgnoreCase))
            return null;

        var supported = formats.Count == 0 ? "none" : string.Join(", ", formats);
        return new RunnerCapabilityMismatch(
            format,
            capabilities,
            $"{runner} cannot tail a '{format}' transcript — it reports support for {supported}{DescribeBuild(capabilities.Build)}. "
            + "Launching anyway would bind no transcript, and the delivery watchdog would read that as \"never started\" "
            + $"and kill a working session 10 minutes later (CARD-0112). {remedy}");
    }

    private async Task ProbeCapabilitiesAsync()
    {
        RunnerCapabilitiesProbe? result = null;
        using var deadline = new CancellationTokenSource(CapabilityProbeTimeout);
        try
        {
            // CARD-2445: the shared read limiter refuses at once when its permits are held
            // (QueueLimit 0). Limiter, circuit, deadline and other transport failures may be a
            // saturated but live runner, so they are retried with bounded backoff inside the probe
            // deadline. A definite answer (HTTP status, bad body, nothing listening, a null body)
            // is final.
            for (var attempt = 0; ; attempt++)
            {
                result = await ProbeCapabilitiesAsync(deadline.Token);
                if (IsFinal(result) || attempt >= CapabilityRefusalBackoff.Length)
                    break;
                await Task.Delay(CapabilityRefusalBackoff[attempt], deadline.Token);
            }
        }
        catch (Exception ex)
        {
            // ProbeCapabilitiesAsync(ct) makes ordinary failures a classified probe. The deadline
            // cancelling a read or a backoff, or a future client throwing, lands here; the last
            // classified refusal names the cause better than the deadline that ended its retries.
            var (reason, definite) = RunnerCapabilitiesFailure.Classify(ex);
            result = result is { Capabilities: null } last && !IsFinal(last)
                ? last
                : new RunnerCapabilitiesProbe(null, reason, definite);
        }

        lock (_capabilityGate)
        {
            var now = _time.GetUtcNow();
            if (result.Capabilities is { } fresh)
            {
                _cachedCapabilities = fresh;
                _capabilityFailure = null;
                _capabilitiesRefreshDue = now + CapabilityProbeTtl;
                return;
            }

            // CARD-2407: a failed probe (refused, timed out, or a definite transport error during a
            // runner stall or restart) is no evidence that the runner changed. Keep the last-known-good
            // snapshot rather than overwrite it with null for a whole TTL, and allow the next probe soon.
            _capabilityFailure = result;
            _capabilitiesRefreshDue = now + CapabilityProbeFailureTtl;
        }

        static bool IsFinal(RunnerCapabilitiesProbe probe) =>
            probe.Capabilities is not null
            || probe.Definite
            || probe.FailureReason == RunnerCapabilitiesProbe.NoAnswer;
    }

    /// <summary>
    /// CARD-2445/2407: with no snapshot, a failed probe never reads as "does not advertise" and never
    /// claims the runner needs a rebuild. A failure without a definite answer (limiter, circuit,
    /// deadline, transport) defers the launch retryably (CARD-2445). A definite transport failure
    /// (nothing listening, an HTTP error, a bad body) is a 503 "capabilities unavailable" whose
    /// HttpRequestException cause the restart policy charges as infrastructure, not as a failed
    /// resume. Only a runner that answered with no capabilities (an older runner's 404, an empty
    /// body) falls through to the caller's "does not advertise" refusal.
    /// </summary>
    private static void ThrowIfCapabilityProbeFailed(RunnerCapabilitiesDto? cached, RunnerCapabilitiesProbe? failure)
    {
        if (cached is not null || failure is null || AnsweredWithoutCapabilities(failure))
            return;

        var reason = failure.FailureReason ?? "transport";
        if (!failure.Definite)
            throw new RunnerLaunchDeferredException("capabilities", reason);
        throw new ServiceUnavailableException(
            $"Session runner capabilities unavailable (probe failed: {reason}), so this launch was not sent. "
            + "A failed probe does not show that the runner lacks a capability; retry once the runner answers.",
            CapabilitiesUnavailableCode,
            new HttpRequestException($"Runner capabilities probe failed: {reason}."),
            retryAfterSeconds: 2);
    }

    /// <summary>The runner answered, and its answer carries no capabilities: an endpoint it lacks, or an empty body.</summary>
    private static bool AnsweredWithoutCapabilities(RunnerCapabilitiesProbe failure) =>
        failure.FailureReason is RunnerCapabilitiesProbe.NoAnswer or "http-404";

    private static string DescribeBuild(RunnerBuildDto? build)
    {
        if (build is null)
            return string.Empty;

        var commit = build.CommitSha is { Length: > 0 } sha ? $"{sha[..Math.Min(7, sha.Length)]}" : "an unknown commit";
        return $" and was built from {commit} on {build.AssemblyWriteTimeUtc:yyyy-MM-dd HH:mm} (running since {build.ProcessStartUtc:HH:mm})";
    }

    public async Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _settings.ListTimeoutSeconds)));
        var settings = _resilience?.CurrentValue ?? new ResilienceSettings();
        var budget = ResilienceBudget.Start(
            _time,
            settings,
            ResilienceProfiles.RunnerList,
            TimeSpan.FromSeconds(Math.Max(1, _settings.ListTimeoutSeconds)));
        var sessions = await ReadJsonAsync<IReadOnlyList<RunnerSessionDto>>(
            "sessions", ResilienceOperations.RunnerList, linked.Token, budget) ?? [];
        return sessions.Select(Map).ToList();
    }

    public async Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
        Map(await ReadRequiredJsonAsync<RunnerSessionDto>($"sessions/{sessionId:D}", ResilienceOperations.RunnerGet, ct));

    public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
        ReadHeldAsync(sessionId, $"sessions/{sessionId:D}/buffer", ResilienceOperations.RunnerBuffer, _bufferHold,
            static (response, _) =>
            {
                response.EnsureSuccessStatusCode();
                return Task.CompletedTask;
            },
            async (response, token) =>
            {
                var buffer = await response.Content.ReadFromJsonAsync(RunnerReadJson.Use(RunnerReadJson.HttpOf<RunnerBufferDto>()), token)
                    ?? throw new InvalidOperationException("Session runner returned an empty buffer response.");
                return new SessionRunnerBufferDto(buffer.SessionId, buffer.Buffer, buffer.LastSequence);
            }, ct);

    public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
        ReadSnapshotAsync(sessionId, ct, screenOnly: false);

    // Older HTTP runners ignore unknown query parameters and return a full snapshot.
    public Task<SessionRunnerSnapshotDto> GetScreenSnapshotAsync(Guid sessionId, CancellationToken ct) =>
        ReadSnapshotAsync(sessionId, ct, screenOnly: true);

    private Task<SessionRunnerSnapshotDto> ReadSnapshotAsync(Guid sessionId, CancellationToken ct, bool screenOnly) =>
        ReadHeldAsync(sessionId, $"sessions/{sessionId:D}/snapshot" + (screenOnly ? "?screenOnly=true" : ""),
            ResilienceOperations.RunnerSnapshot, screenOnly ? _screenHold : _snapshotHold,
            EnsureRunnerSuccessAsync,
            async (response, token) =>
            {
                var snapshot = await response.Content.ReadFromJsonAsync(RunnerReadJson.Use(RunnerReadJson.HttpOf<RunnerSnapshotDto>()), token)
                    ?? throw new InvalidOperationException("Session runner returned an empty snapshot response.");
                return new SessionRunnerSnapshotDto(
                    snapshot.SessionId,
                    snapshot.RawOutput,
                    snapshot.RenderedScreen,
                    snapshot.LastSequence,
                    snapshot.StartedAt,
                    snapshot.AcceptedStartedAt,
                    snapshot.Dialog);
            }, ct);

    private async Task<T> ReadHeldAsync<T>(
        Guid sessionId,
        string relative,
        string operation,
        PtyReadHold<T> hold,
        Func<HttpResponseMessage, CancellationToken, Task> ensure,
        Func<HttpResponseMessage, CancellationToken, Task<T>> readBody,
        CancellationToken ct) where T : class
    {
        var match = hold.TryGet(sessionId, out var etag, out _) ? etag : null;
        var response = await SendReadAsync(relative, operation, ct, ifNoneMatch: match).ConfigureAwait(false);
        try
        {
            if (response.StatusCode == System.Net.HttpStatusCode.NotModified)
            {
                if (match is not null
                    && hold.TryGet(sessionId, out var current, out var held)
                    && string.Equals(current, match, StringComparison.Ordinal))
                    return held;

                response.Dispose();
                response = await SendReadAsync(relative, operation, ct).ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.NotModified)
                    throw new InvalidOperationException("Session runner repeated a conditional read with no held body.");
            }

            await ensure(response, ct).ConfigureAwait(false);
            var body = await readBody(response, ct).ConfigureAwait(false);
            if (StrongToken(response) is { } token)
                hold.Remember(sessionId, token, body);
            else
                hold.Forget(sessionId);
            return body;
        }
        finally
        {
            response.Dispose();
        }
    }

    private static string? StrongToken(HttpResponseMessage response)
    {
        var tag = response.Headers.ETag;
        if (tag is null || tag.IsWeak)
            return null;
        var text = tag.Tag;
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
            text = text[1..^1];
        return text.Length == 0 || text.Contains('"', StringComparison.Ordinal) ? null : text;
    }

    // CARD-1764. Only a runner that names its stream is ever sent a cursor, so an old runner keeps
    // answering the full transcript to a request it has always served.
    public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
        TranscriptSinceRead.ReadAsync(sessionId, _transcriptHold, cursorEnabled: true,
            (since, stream, token) => ReadGeneratedAsync(
                $"sessions/{sessionId:D}/transcript" + (stream is null ? "" : TranscriptSince.Query(since, stream)),
                ResilienceOperations.RunnerTranscript, RunnerReadJson.HttpOf<RunnerTranscriptDto>(), boundedTranscript: false, token),
            MapTranscriptDto, ct);

    public async Task<SessionRunnerTranscriptDto> GetReceiptTranscriptAsync(
        Guid sessionId, long since, string? stream, CancellationToken ct)
    {
        try
        {
            var wire = await ReadGeneratedAsync($"sessions/{sessionId:D}/transcript" + TranscriptPage.Query(since, stream),
                ResilienceOperations.RunnerTranscript, RunnerReadJson.HttpTranscript, boundedTranscript: true, ct);
            return TranscriptSinceRead.ReceiptPage(wire, since, stream, MapTranscriptDto(wire));
        }
        catch (TranscriptPageReadStream.LimitExceededException)
        {
            return new(sessionId, [], 0, PageRefusal: TranscriptPage.TooLarge);
        }
    }

    private static SessionRunnerTranscriptDto MapTranscriptDto(RunnerTranscriptDto transcript) =>
        new SessionRunnerTranscriptDto(
            transcript.SessionId,
            transcript.Entries.Select(MapTranscript).ToList(),
            transcript.LastSequence, transcript.TerminalComplete, transcript.AcceptedStartedAt,
            transcript.Readiness is { } readiness
                ? new SessionRunnerTranscriptReadiness(readiness.Status, readiness.BindingId,
                    readiness.ParsedThrough, readiness.ObservedLength, readiness.Reason) : null,
            CodexTokenCountAt: RunnerContractMapper.MapCodexTokenCount(transcript.CodexTokenCountAt));

    // CARD-1153 D-3/D-4: one signed POST, one fresh nonce, a five-second total deadline on the
    // injected clock, no generic read retries. The transcript 404 is never reinterpreted. F3: the
    // deadline starts before capability discovery and bounds discovery plus the POST together.
    private static readonly TimeSpan AbsenceDeadline = TimeSpan.FromSeconds(5);
    private readonly Lazy<AbsenceEvidenceKey?> _absenceKey;

    private sealed record AbsenceExchange(
        string? Unsupported, string? Failure, int Status, byte[] Body, RunnerAbsenceAuthentication Authentication,
        RunnerAbsenceRequest Request, DateTimeOffset SentAt, DateTimeOffset ReceivedAt);

    public async Task<SessionRunnerAbsencePrepareResult> PrepareAbsenceEvidenceAsync(
        Guid sessionId, DateTime acceptedStartedAt, Guid? expectedRunnerStoreId, CancellationToken ct)
    {
        var exchange = await ExchangeAbsenceAsync(AbsenceEvidenceAuthentication.PrepareOperation,
            sessionId, acceptedStartedAt, expectedRunnerStoreId, ct);
        if (exchange.Unsupported is { } unsupported) return SessionRunnerAbsencePrepareResult.Unsupported(unsupported);
        if (exchange.Failure is { } failure) return new(false, failure);
        if (exchange.Status != 200 || exchange.Authentication != RunnerAbsenceAuthentication.Verified)
            return new(false, $"absence_prepare_refused: status {exchange.Status} {exchange.Authentication}");
        try
        {
            var ack = JsonSerializer.Deserialize<RunnerAbsencePrepared>(exchange.Body, JsonOptions);
            return ack is not null && ack.SessionId == sessionId && ack.State == "Prepared"
                && ack.RequestNonce == exchange.Request.RequestNonce
                && SessionGeneration.Equal(ack.AcceptedStartedAt, acceptedStartedAt)
                ? new(true, "prepared")
                : new(false, "absence_prepare_ack_mismatch");
        }
        catch (JsonException) { return new(false, "absence_prepare_ack_malformed"); }
    }

    public async Task<SessionRunnerAbsenceEvidenceResult> CertifyAbsenceAsync(
        Guid sessionId, DateTime acceptedStartedAt, Guid? expectedRunnerStoreId, CancellationToken ct)
    {
        var exchange = await ExchangeAbsenceAsync(AbsenceEvidenceAuthentication.CertifyOperation,
            sessionId, acceptedStartedAt, expectedRunnerStoreId, ct);
        if (exchange.Unsupported is { } unsupported) return SessionRunnerAbsenceEvidenceResult.Unsupported(unsupported);
        if (exchange.Failure is { } failure) return SessionRunnerAbsenceEvidenceResult.Unknown(failure);
        if (exchange.Status == 501) return SessionRunnerAbsenceEvidenceResult.Unsupported("absence_certify_not_implemented");
        if (exchange.Status != 200) return SessionRunnerAbsenceEvidenceResult.Unknown($"absence_certify_status_{exchange.Status}");
        System.Text.Json.Nodes.JsonNode? body;
        try { body = System.Text.Json.Nodes.JsonNode.Parse(exchange.Body); }
        catch (JsonException) { return SessionRunnerAbsenceEvidenceResult.Unknown("absence_certificate_malformed"); }
        return RunnerAbsenceEvidenceValidator.Validate(body,
            new RunnerAbsenceExpectation(sessionId, acceptedStartedAt, exchange.Request.RunnerStoreId, exchange.Request.RequestNonce),
            exchange.Authentication, exchange.SentAt, exchange.ReceivedAt, _time.GetUtcNow());
    }

    private async Task<AbsenceExchange> ExchangeAbsenceAsync(
        string operation, Guid sessionId, DateTime acceptedStartedAt, Guid? expectedRunnerStoreId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var placeholder = new RunnerAbsenceRequest(RunnerAbsenceEvidence.Version, sessionId, acceptedStartedAt, Guid.Empty, "");
        AbsenceExchange Unsupported(string reason) =>
            new(reason, null, 0, [], RunnerAbsenceAuthentication.Missing, placeholder, default, default);
        AbsenceExchange Failed(string reason, RunnerAbsenceRequest request) =>
            new(null, reason, 0, [], RunnerAbsenceAuthentication.Missing, request, default, default);

        // F3: one deadline from before discovery to the end of the read; elapsed time starts here too.
        using var deadline = new CancellationTokenSource(AbsenceDeadline, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var sentAt = _time.GetUtcNow();
        RunnerCapabilitiesDto? capabilities;
        try
        {
            capabilities = await GetCapabilitiesAsync(linked.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return Failed("absence_evidence_deadline", placeholder);
        }

        if (capabilities?.Features?.Contains(RunnerAbsenceEvidence.Feature) != true)
            return Unsupported("absence_evidence_capability_absent");
        if (_absenceKey.Value is not { } key)
            return Unsupported("absence_evidence_key_unconfigured");
        // A-7: a remote-style bound store must equal the runner's; a local session with no bound
        // store uses the runner's advertised store, which must itself be known.
        if (capabilities.RunnerStoreId is not { } advertised || advertised == Guid.Empty)
            return Unsupported("absence_evidence_store_unknown");
        if (expectedRunnerStoreId is { } bound && bound != advertised)
            return Failed("absence_evidence_store_mismatch", placeholder);

        var request = new RunnerAbsenceRequest(RunnerAbsenceEvidence.Version, sessionId,
            SessionGeneration.Normalize(acceptedStartedAt), advertised, RunnerAbsenceEvidence.NewNonce(),
            _time.GetUtcNow().UtcDateTime);
        var body = RunnerAbsenceEvidence.RequestBody(request);
        var path = operation == AbsenceEvidenceAuthentication.PrepareOperation
            ? $"sessions/{sessionId:D}/absence-evidence/prepare"
            : $"sessions/{sessionId:D}/absence-evidence";
        using var message = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new ByteArrayContent(body),
        };
        message.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        message.Headers.Add(AbsenceEvidenceAuthentication.KeyIdHeader, key.KeyId);
        message.Headers.Add(AbsenceEvidenceAuthentication.MacHeader, AbsenceEvidenceAuthentication.Sign(key,
            AbsenceEvidenceAuthentication.RequestCanonical(operation, sessionId, request.AcceptedStartedAt,
                request.RunnerStoreId, request.RequestNonce, body)));

        int status;
        byte[] responseBody;
        RunnerAbsenceAuthentication authentication;
        try
        {
            using var response = await _httpClient.SendAsync(message, linked.Token);
            status = (int)response.StatusCode;
            responseBody = await response.Content.ReadAsByteArrayAsync(linked.Token);
            var keyId = response.Headers.TryGetValues(AbsenceEvidenceAuthentication.KeyIdHeader, out var ids) ? ids.FirstOrDefault() : null;
            var mac = response.Headers.TryGetValues(AbsenceEvidenceAuthentication.MacHeader, out var macs) ? macs.FirstOrDefault() : null;
            authentication = keyId is null || mac is null ? RunnerAbsenceAuthentication.Missing
                : keyId == key.KeyId && AbsenceEvidenceAuthentication.Verify(key,
                    AbsenceEvidenceAuthentication.ResponseCanonical(operation, request.RequestNonce, status, responseBody), mac)
                    ? RunnerAbsenceAuthentication.Verified
                    : RunnerAbsenceAuthentication.Mismatch;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            return Failed(deadline.IsCancellationRequested ? "absence_evidence_deadline" : "absence_evidence_unreachable: " + ex.GetType().Name, request);
        }

        return new(null, null, status, responseBody, authentication, request, sentAt, _time.GetUtcNow());
    }

    public async Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(
        Guid sessionId, Guid taskId, CancellationToken ct)
    {
        using var response = await _httpClient.GetAsync($"sessions/{sessionId:D}/task-transcripts/{taskId:D}", ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return [];
        await EnsureRunnerSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<RunnerTaskConversation[]>(JsonOptions, ct) ?? [];
    }

    public async Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(
        Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct)
    {
        using var response = await _httpClient.PostAsJsonAsync($"sessions/{sessionId:D}/task-transcripts/read", request, JsonOptions, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        await EnsureRunnerSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<RunnerTranscriptRangePage>(JsonOptions, ct);
    }

    public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) =>
        SendTaskInputAsync(sessionId, new RunnerInputRequest(input), ct);

    public async Task SendTaskInputAsync(Guid sessionId, RunnerInputRequest request, CancellationToken ct)
    {
        var response = await InputWriteTrace.WriteAsync(request.Input, () => _httpClient.PostAsJsonAsync(
            $"sessions/{sessionId:D}/input",
            request,
            JsonOptions,
            ct));
        await EnsureRunnerSuccessAsync(response, ct);
    }

    public async Task<RunnerConditionalInputResult> SendConditionalInputAsync(
        Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct)
    {
        if (request.RequireClaudeDialogClear
            && (await GetCapabilitiesAsync(ct))?.Features?.Contains(ProviderDialogObservation.Capability) != true)
            return new(sessionId, ConditionalInputOutcomes.Unsupported);
        HttpResponseMessage response;
        try
        {
            response = await InputWriteTrace.WriteAsync(request.Input, () => _httpClient.PostAsJsonAsync(
                $"sessions/{sessionId:D}/conditional-input",
                request,
                JsonOptions,
                ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new RunnerConditionalInputResult(sessionId, ConditionalInputOutcomes.Unknown, request.ExpectedAcceptedStartedAt, request.ExpectedLastSequence);
        }

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            response.Dispose();
            return new RunnerConditionalInputResult(sessionId, ConditionalInputOutcomes.Unsupported, null, null);
        }

        try
        {
            await ThrowForRunnerProblemAsync(response, ct);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<RunnerConditionalInputResult>(JsonOptions, ct)
                ?? new RunnerConditionalInputResult(sessionId, ConditionalInputOutcomes.Unknown, request.ExpectedAcceptedStartedAt, request.ExpectedLastSequence);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not RunnerProblemException)
        {
            return new RunnerConditionalInputResult(sessionId, ConditionalInputOutcomes.Unknown, request.ExpectedAcceptedStartedAt, request.ExpectedLastSequence);
        }
        finally
        {
            response.Dispose();
        }
    }

    public async Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct)
    {
        var response = await _httpClient.PostAsync($"sessions/{sessionId:D}/clear-live-buffer", null, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct)
    {
        var response = await _httpClient.PostAsJsonAsync(
            $"sessions/{sessionId:D}/resize",
            new RunnerResizeRequest(cols, rows),
            JsonOptions,
            ct);
        await EnsureRunnerSuccessAsync(response, ct);
    }

    public async Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct)
    {
        var response = await _httpClient.PostAsync($"sessions/{sessionId:D}/kill", null, ct);
        await EnsureRunnerSuccessAsync(response, ct);
        _transcriptHold.Forget(sessionId);
        return Map(await response.Content.ReadFromJsonAsync<RunnerSessionDto>(JsonOptions, ct)
            ?? throw new InvalidOperationException("Session runner returned an empty kill response."));
    }

    public Task<RunnerKillGenerationResult> KillGenerationAsync(
        Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
        StopGenerationAsync(sessionId, new RunnerKillGenerationRequest(expectedAcceptedStartedAt), ct);

    public async Task<RunnerKillGenerationResult> StopGenerationAsync(
        Guid sessionId, RunnerKillGenerationRequest request, CancellationToken ct)
    {
        var response = await _httpClient.PostAsJsonAsync(
            $"sessions/{sessionId:D}/kill-generation",
            request,
            JsonOptions,
            ct);
        await ThrowForRunnerProblemAsync(response, ct);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<RunnerKillGenerationResult>(JsonOptions, ct)
            ?? throw new InvalidOperationException("Session runner returned an empty kill-generation response.");
        if (result.Killed || result.Outcome == KillGenerationOutcomes.LegacyAttachmentDetached)
            _transcriptHold.Forget(sessionId);
        return result;
    }

    public async Task<CompactionContinuationStopResult> StopCompactionContinuationAsync(
        Guid sessionId, CompactionContinuationStopRequest request, CancellationToken ct)
    {
        var features = (await GetCapabilitiesAsync(ct))?.Features;
        if (features is null
            || !features.Contains(RunnerCapabilityFeatures.CompactionContinuationStopV1, StringComparer.Ordinal))
        {
            return new CompactionContinuationStopResult(
                sessionId, request.AttemptId, false, CompactionStopOutcomes.Unsupported, null);
        }

        var response = await _httpClient.PostAsJsonAsync(
            $"sessions/{sessionId:D}/stop-compaction-continuation",
            request,
            JsonOptions,
            ct);
        await ThrowForRunnerProblemAsync(response, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<CompactionContinuationStopResult>(JsonOptions, ct)
            ?? throw new InvalidOperationException("Session runner returned an empty compaction-stop response.");
    }

    public async Task<CompactionTailObservation> ObserveCompactionAsync(Guid sessionId, CancellationToken ct)
    {
        var features = (await GetCapabilitiesAsync(ct))?.Features;
        if (features is null
            || !features.Contains(RunnerCapabilityFeatures.CompactionContinuationStopV1, StringComparer.Ordinal))
            return CompactionTailObservation.Unsupported();

        var response = await SendReadAsync(
            $"sessions/{sessionId:D}/compaction-observation",
            ResilienceOperations.RunnerCompactionObservation,
            ct);
        await ThrowForRunnerProblemAsync(response, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<CompactionTailObservation>(JsonOptions, ct)
            ?? CompactionTailObservation.Unavailable();
    }

    public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        // Idle watchdog: the timer resets on every received line, including unrecognized comments
        // and unsupported frames. That traffic keeps the connection alive and is not readiness.
        // There is no separate readiness deadline. The timer fires only after genuine silence
        // (half-open TCP, hung process), and then the pump reconnects. This replaces
        // HttpClient.Timeout for the stream.
        var idle = TimeSpan.FromSeconds(Math.Max(5, _settings.EventStreamIdleTimeoutSeconds));
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idleCts.CancelAfter(idle);

        var client = _httpClientFactory.CreateClient(EventStreamClientName);
        client.BaseAddress = _httpClient.BaseAddress;
        using var request = new HttpRequestMessage(HttpMethod.Get, "events");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idleCts.Token);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(idleCts.Token);
        using var reader = new StreamReader(stream);
        string? eventName = null;
        var data = new System.Text.StringBuilder();
        // Local to this invocation. Exact `: keepalive`, or the first parsed event, is the
        // first byte the runner writes after Subscribe. `: connected` is flushed before that.
        var readinessEmitted = false;

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(idleCts.Token);
            if (line is null)
                break;
            idleCts.CancelAfter(idle);

            if (line.Equals(": keepalive", StringComparison.Ordinal))
            {
                if (!readinessEmitted)
                {
                    readinessEmitted = true;
                    yield return SessionRunnerEvent.SubscriptionReadiness();
                }

                continue;
            }

            if (line.StartsWith(':'))
                continue; // Other SSE comments, including `: connected`, are not subscription proof.

            if (line.Length == 0)
            {
                if (!string.IsNullOrWhiteSpace(eventName) && data.Length > 0)
                {
                    var parsed = ParseEvent(eventName, data.ToString());
                    if (parsed is not null)
                    {
                        // CARD-1798: an ended session's transcript is not held until LRU eviction.
                        if (parsed.Exited is not null)
                            _transcriptHold.Forget(parsed.SessionId);
                        if (!readinessEmitted)
                        {
                            readinessEmitted = true;
                            yield return SessionRunnerEvent.SubscriptionReadiness(parsed);
                        }

                        yield return parsed;
                    }
                }

                eventName = null;
                data.Clear();
                continue;
            }

            if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                eventName = line["event: ".Length..].Trim();
                continue;
            }

            if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                if (data.Length > 0)
                    data.Append('\n');
                data.Append(line["data: ".Length..]);
            }
        }
    }

    private static SessionRunnerEvent? ParseEvent(string eventName, string json)
    {
        if (eventName == SessionRunnerEventNames.SessionOutput)
        {
            var output = JsonSerializer.Deserialize<RunnerOutputEvent>(json, JsonOptions);
            return output is null
                ? null
                : new SessionRunnerEvent(
                    eventName,
                    output.SessionId,
                    Output: new SessionRunnerOutputEvent(output.SessionId, output.Sequence, output.Text));
        }

        if (eventName == SessionRunnerEventNames.SessionExited)
        {
            var exited = JsonSerializer.Deserialize<RunnerSessionExitedEvent>(json, JsonOptions);
            return exited is null
                ? null
                : new SessionRunnerEvent(
                    eventName,
                    exited.SessionId,
                    Exited: new SessionRunnerExitedEvent(
                        exited.SessionId,
                        exited.ExitCode,
                        MapExitReason(exited.ExitReason),
                        exited.LastSequence,
                        exited.AcceptedStartedAt, exited.ExitSignal, exited.ExitStopIntent));
        }

        if (eventName == SessionRunnerEventNames.SessionAdopted)
        {
            var adopted = JsonSerializer.Deserialize<RunnerSessionAdoptedEvent>(json, JsonOptions);
            return adopted is null
                ? null
                : new SessionRunnerEvent(
                    eventName,
                    adopted.SessionId,
                    Adopted: new SessionRunnerAdoptedEvent(
                        adopted.SessionId, adopted.Pid, adopted.LastSequence, adopted.AcceptedStartedAt));
        }

        if (eventName == SessionRunnerEventNames.SessionStarted)
        {
            var started = JsonSerializer.Deserialize<RunnerSessionStartedEvent>(json, JsonOptions);
            return started is null
                ? null
                : new SessionRunnerEvent(eventName, started.SessionId);
        }

        if (eventName == SessionRunnerEventNames.SessionTranscript)
        {
            var entry = JsonSerializer.Deserialize<RunnerTranscriptEvent>(json, JsonOptions);
            return entry is null
                ? null
                : new SessionRunnerEvent(eventName, entry.SessionId, Transcript: MapTranscript(entry));
        }

        if (eventName == SessionRunnerEventNames.SessionTranscriptFault)
        {
            var fault = JsonSerializer.Deserialize<RunnerTranscriptFaultEvent>(json, JsonOptions);
            return fault is null
                ? null
                : new SessionRunnerEvent(
                    eventName,
                    fault.SessionId,
                    TranscriptFault: new SessionRunnerTranscriptFaultEvent(
                        fault.SessionId, fault.Kind, fault.Detail, fault.CandidatePath,
                        fault.UnboundSeconds, fault.Repeat));
        }

        if (eventName == SessionRunnerEventNames.SessionTranscriptBound)
        {
            var bound = JsonSerializer.Deserialize<RunnerTranscriptBoundEvent>(json, JsonOptions);
            return bound is null
                ? null
                : new SessionRunnerEvent(
                    eventName,
                    bound.SessionId,
                    TranscriptBound: new SessionRunnerTranscriptBoundEvent(
                        bound.SessionId, bound.TranscriptPath, bound.How));
        }

        if (eventName == SessionRunnerEventNames.SessionAgentStatus)
        {
            var status = JsonSerializer.Deserialize<RunnerAgentStatusEvent>(json, JsonOptions);
            return status is null
                ? null
                : new SessionRunnerEvent(
                    eventName,
                    status.SessionId,
                    AgentStatus: new SessionRunnerAgentStatusEvent(
                        status.SessionId, status.AgentStatus, status.PreviousAgentStatus, status.ObservedAtUtc));
        }

        return null;
    }

    private static SessionRunnerTranscriptEvent MapTranscript(RunnerTranscriptEvent e) =>
        new(
            e.SessionId,
            e.Sequence,
            e.Kind,
            e.Uuid,
            e.ParentUuid,
            e.Timestamp,
            e.Role,
            e.Text,
            e.ToolName,
            e.ToolInput,
            e.ToolUseId,
            e.ToolIsError,
            e.StopReason,
            e.ApiCallId,
            e.InputTokens,
            e.OutputTokens,
            e.CacheReadTokens,
            e.CacheCreationTokens,
            e.IsApiError,
            e.ApiErrorClass,
            e.ApiErrorStatus,
            e.Model,
            e.ModelCalls,
            e.ApiErrorTimeZoneId);

    public async Task<HerdrPaneInspectDto> InspectHerdrPaneAsync(string paneId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paneId);
        var response = await SendReadAsync(
            $"herdr/panes/{Uri.EscapeDataString(paneId)}",
            ResilienceOperations.RunnerInspectHerdrPane,
            ct);
        await ThrowForRunnerProblemAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<HerdrPaneInspectDto>(JsonOptions, ct)
            ?? throw new InvalidOperationException("Session runner returned an empty inspect response.");
    }

    public async Task<HerdrPaneDisposalPreview> PreviewHerdrPaneDisposalAsync(
        HerdrPaneDisposalPreviewRequest request, CancellationToken ct)
    {
        await RequirePaneDisposalCapabilityAsync(ct);
        using var response = await _httpClient.PostAsJsonAsync("herdr/pane-disposals/preview", request, JsonOptions, ct);
        return await ReadPaneDisposalAsync<HerdrPaneDisposalPreview>(response, ct);
    }

    public async Task<HerdrPaneDisposalReceipt> DisposeHerdrPaneAsync(
        HerdrPaneDisposalRequest request, CancellationToken ct)
    {
        await RequirePaneDisposalCapabilityAsync(ct);
        if ((await GetCapabilitiesAsync(ct))?.Features?.Contains(HerdrPaneDisposalCodes.BestEffortCapability, StringComparer.Ordinal) != true)
            throw new ConflictException("The runner cannot execute best-effort pane disposal.", HerdrPaneDisposalCodes.GuardUnavailable);
        using var response = await _httpClient.PostAsJsonAsync("herdr/pane-disposals", request, JsonOptions, ct);
        return await ReadPaneDisposalAsync<HerdrPaneDisposalReceipt>(response, ct);
    }

    public async Task<HerdrPaneDisposalReceipt> GetHerdrPaneDisposalAsync(Guid operationId, CancellationToken ct)
    {
        await RequirePaneDisposalCapabilityAsync(ct);
        using var response = await SendReadAsync(
            $"herdr/pane-disposals/{operationId:D}",
            ResilienceOperations.RunnerHerdrDisposal,
            ct);
        return await ReadPaneDisposalAsync<HerdrPaneDisposalReceipt>(response, ct);
    }

    public async Task<HerdrPaneDisposalPreview> GetHerdrPaneDisposalPreviewAsync(Guid previewId, CancellationToken ct)
    {
        await RequirePaneDisposalCapabilityAsync(ct);
        using var response = await SendReadAsync(
            $"herdr/pane-disposals/previews/{previewId:D}",
            ResilienceOperations.RunnerHerdrDisposalPreview,
            ct);
        return await ReadPaneDisposalAsync<HerdrPaneDisposalPreview>(response, ct);
    }

    private async Task RequirePaneDisposalCapabilityAsync(CancellationToken ct)
    {
        if ((await GetCapabilitiesAsync(ct))?.Features?.Contains(HerdrPaneDisposalCodes.Capability, StringComparer.Ordinal) != true)
            throw new ConflictException("The runner does not advertise pane disposal inspection.", HerdrProblemTypes.Refused);
    }

    private static async Task<T> ReadPaneDisposalAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct)
                ?? throw new InvalidOperationException("Runner returned an empty disposal response.");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, ct);
        var code = body.TryGetProperty("type", out var type) ? type.GetString() : "herdr_disposal_failed";
        var detail = body.TryGetProperty("detail", out var message) ? message.GetString() : "Runner refused pane disposal.";
        var extensions = new Dictionary<string, object?>();
        foreach (var name in new[] { "operationId", "receipt" })
            if (body.TryGetProperty(name, out var value)) extensions[name] = value.Clone();
        throw new HerdrPaneDisposalException((int)response.StatusCode, detail ?? "Runner refused pane disposal.",
            code ?? "herdr_disposal_failed", extensions);
    }

    public async Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(
        HerdrPlacementCheckRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var response = await _httpClient.PostAsJsonAsync("herdr/placement/check", request, JsonOptions, ct);
        await ThrowForRunnerProblemAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<HerdrPlacementCheckResult>(JsonOptions, ct)
            ?? throw new InvalidOperationException("Session runner returned an empty placement-check response.");
    }

    public async Task<SessionRunnerSessionDto> AttachHerdrAsync(HerdrAttachRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.AcceptedStartedAt is not null
            && await GetSessionGenerationCapabilityMismatchAsync(ct) is { } generationMismatch)
        {
            throw new RunnerCapabilityMismatchException(generationMismatch);
        }

        var response = await _httpClient.PostAsJsonAsync("sessions/attach", request, JsonOptions, ct);
        await ThrowForRunnerProblemAsync(response, ct);
        return Map(await response.Content.ReadFromJsonAsync<RunnerSessionDto>(JsonOptions, ct)
            ?? throw new InvalidOperationException("Session runner returned an empty attach response."));
    }

    /// <summary>
    /// CARD-0213: map the runner's RFC 9457 problem-details onto typed server exceptions.
    /// 404 → <see cref="NotFoundException"/>-shaped <see cref="RunnerProblemException"/>,
    /// 409 → <see cref="ConflictException"/>, 503 → <see cref="ServiceUnavailableException"/>.
    /// </summary>
    public static async Task ThrowForRunnerProblemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;

        string? type = null;
        string? detail = null;
        try
        {
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, ct);
            if (json.ValueKind == JsonValueKind.Object)
            {
                if (json.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String)
                    type = typeEl.GetString();
                if (json.TryGetProperty("detail", out var detailEl) && detailEl.ValueKind == JsonValueKind.String)
                    detail = detailEl.GetString();
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            // Body is not problem+json.
        }

        detail ??= response.ReasonPhrase ?? $"Session runner returned {(int)response.StatusCode}.";
        var code = string.IsNullOrWhiteSpace(type) ? "herdr_launch_failed" : type;

        throw (int)response.StatusCode switch
        {
            404 => new RunnerProblemException(404, detail, code),
            409 => new ConflictException(detail, code),
            503 => new ServiceUnavailableException(
                detail,
                string.Equals(code, "herdr_launch_failed", StringComparison.Ordinal)
                    ? HerdrProblemTypes.Unreachable
                    : code),
            _ => new HttpRequestException($"Session runner returned {(int)response.StatusCode}: {detail}"),
        };
    }

    /// <summary>
    /// CARD-0186 S3: a 503 with problem-type <see cref="HerdrProblemTypes.Unreachable"/> (or a
    /// bare 503 on these endpoints) is a deferral, never a 500-shaped transport failure.
    /// </summary>
    private static async Task EnsureRunnerSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
        {
            var (type, detail) = await TryReadProblemAsync(response, ct);
            if (type is null
                || string.Equals(type, HerdrProblemTypes.Unreachable, StringComparison.OrdinalIgnoreCase))
            {
                throw new ServiceUnavailableException(
                    detail ?? "Herdr is unreachable.", HerdrProblemTypes.Unreachable);
            }
        }

        response.EnsureSuccessStatusCode();
    }

    private static async Task<(string? Type, string? Detail)> TryReadProblemAsync(
        HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, ct);
            if (json.ValueKind == JsonValueKind.Object)
                return (Text("type"), Text("detail"));

            string? Text(string name) =>
                json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            // Body is not problem+json; treat as a bare 503.
        }

        return (null, null);
    }

    private static SessionRunnerSessionDto Map(RunnerSessionDto dto) =>
        new(
            dto.SessionId,
            dto.Pid,
            dto.StartedAt,
            dto.Status,
            dto.ExitCode,
            MapExitReason(dto.ExitReason),
            dto.LastSequence,
            dto.HostPid,
            dto.Adopted,
            dto.AgentStatus,
            dto.AgentStatusSinceUtc,
            dto.TranscriptBound,
            dto.TranscriptBindHow,
            dto.TranscriptUnboundReason,
            dto.Backend,
            dto.Pending,
            dto.HerdrVerifiedAtUtc,
            dto.HerdrOrigin,
            dto.GrokRulesReceipt,
            dto.AcceptedStartedAt,
            dto.LabelObservation is { Version: 1, Intent.Version: 1 } observation ? observation : null,
            ExitSignal: dto.ExitSignal, ExitStopIntent: dto.ExitStopIntent,
            TaskConversations: dto.TaskConversations);

    private static AgentExitReason MapExitReason(string reason) =>
        Enum.TryParse<AgentExitReason>(reason, ignoreCase: true, out var parsed)
            ? parsed
            : AgentExitReason.Unknown;
}
