using System.Runtime.CompilerServices;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Antiphon.Tests.TestHelpers;

internal sealed class DirectSessionRunnerClient : ISessionRunnerClient, IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private SessionRunnerRuntime _runtime;
    private readonly TestOwnedPtyHost _ownedHosts;
    internal Action? OnDisposeCore { get; set; }
    internal Action<SessionRunnerSnapshotDto>? SnapshotObserved { get; set; }
    private readonly Antiphon.SessionRunner.SessionRunnerSettings _runnerSettings;
    private readonly HerdrClient? _herdrClient;
    private readonly IProcessLivenessProbe? _processLiveness;
    private readonly bool _codexTranscript;
    private readonly bool _claudeTranscript;
    private readonly bool _grokTranscript;
    private readonly TimeProvider? _labelClock;

    /// <summary>
    /// CARD-0186 S4: production runner teardown detaches without killing. Tests that simulate a
    /// runner restart need that shape; the default still kills so a forgotten session cannot leak.
    /// </summary>
    public Action? BeforeStart { get; set; }
    public int KillCalls { get; private set; }
    public RunnerKillGenerationRequest? LastStopRequest { get; private set; }
    internal Antiphon.Agents.Pty.PtyBackend ActualBackend => _runtime.BackendDecision.Backend;
    internal IReadOnlyList<(Guid SessionId, string Input)> BackendWrites => _runtime.SnapshotBackendWrites();
    private readonly System.Collections.Concurrent.ConcurrentQueue<RunnerLaunchRequest> _startRequests = new();
    public IReadOnlyList<RunnerLaunchRequest> StartRequests => _startRequests.ToArray();

    // Exercise the production replay/liveness verifier against FakeHerdrServer.
    public HerdrEventPumpService CreateEventPump() => new(
        _runtime, _herdrClient!, Options.Create(new HerdrSettings { Enabled = true }),
        NullLogger<HerdrEventPumpService>.Instance);

    public bool KillOnDispose { get; set; } = true;

    /// <summary>
    /// Where this client's runtime writes pty-host manifests. A fixture that must release a
    /// LINGERING host (its shadow-copied binaries pin the session log tree) reads the host pid
    /// from here rather than re-deriving the path (CARD-0475 review).
    /// </summary>
    public string PtyHostManifestDir => _runnerSettings.PtyHostManifestDir;

    /// <summary>CARD-0213: when false, GetCapabilitiesAsync omits herdr-attach (R3).</summary>
    public bool AdvertiseHerdrAttach { get; set; } = true;
    public bool AdvertiseVerificationCustody { get; set; }

    /// <summary>CARD-0384: when false, GetCapabilitiesAsync omits herdr-named-tab-placement.</summary>
    public bool AdvertiseHerdrNamedTabPlacement { get; set; } = true;

    /// <summary>CARD-0502: when false, omits sessionGenerationV1.</summary>
    public bool AdvertiseSessionGeneration { get; set; } = true;

    /// <summary>CARD-0514: when false, omits conditionalMaintenanceInputV1 and refuses the operation.</summary>
    public bool AdvertiseConditionalInput { get; set; } = true;

    /// <param name="ptyBackend">
    /// Which pseudoconsole the detached pty-hosts this client spawns should use (<c>inbox</c> /
    /// <c>modern</c>), or null to leave it to the environment.
    ///
    /// <para>CARD-0045 slice 3: a host-mediated test could not declare a backend at all before this.
    /// <c>PtyAgentRunner</c>'s per-instance override lives three processes away — here →
    /// <c>SessionRunnerRuntime</c> → a detached <c>Antiphon.PtyHost</c> whose <c>HostSession</c>
    /// built a bare runner and inherited the TEST PROCESS's environment — so a test asserting an
    /// inbox-conhost fact silently ran on whatever the launching shell had exported. Now it says
    /// which one it means, and the runtime states it on the host's command line.</para>
    /// </param>
    /// <param name="codexTranscript">
    /// Opt in to the production Codex rollout tailer for this client (default off — see
    /// <see cref="StartAsync"/> for why). The one caller that sets it is
    /// <c>CodexAdapterIntegrationTests</c>, which is headed, spends real model turns, and gives its
    /// session a UNIQUE temp cwd so the tailer's C2 evidence is exact against the real
    /// <c>~/.codex/sessions</c> — the only way to observe a full <c>-Kind Codex</c> round trip
    /// (CARD-0108 S3).
    /// </param>
    /// <param name="claudeTranscript">
    /// CARD-0168 B-tier: opt in to the production Claude JSONL tailer. Same safety argument as
    /// <paramref name="codexTranscript"/> — the caller MUST give the session a unique temp cwd
    /// (C2) so discovery cannot bind a stranger's conversation under <c>~/.claude/projects</c>.
    /// Isolated <c>CLAUDE_CONFIG_DIR</c> is the preferred pairing (ForClaude). The in-proc tailer
    /// reads that directory from the child launch environment, so this process does not also set it.
    /// </param>
    /// <param name="herdrClient">
    /// CARD-0168 S5: when non-null, herdr-backend launches on this in-proc runtime talk to this
    /// client (live herdr or FakeHerdrServer). Null keeps the pre-herdr pty-host-only runtime.
    /// </param>
    /// <param name="processLiveness">
    /// CARD-0187: FakeHerdrServer's shell_pid is not a real process — tests against the fake
    /// pass a probe that names it PowerShell. Live herdr keeps the system probe (real pid).
    /// </param>
    public DirectSessionRunnerClient(
        string sessionLogPath,
        string? ptyBackend = null,
        bool codexTranscript = false,
        bool claudeTranscript = false,
        HerdrClient? herdrClient = null,
        IProcessLivenessProbe? processLiveness = null,
        bool grokTranscript = true,
        TimeProvider? labelClock = null)
    {
        _codexTranscript = codexTranscript;
        _claudeTranscript = claudeTranscript;
        _grokTranscript = grokTranscript;
        _labelClock = labelClock;
        _herdrClient = herdrClient;
        _processLiveness = processLiveness;
        _runnerSettings = new Antiphon.SessionRunner.SessionRunnerSettings
        {
            SessionLogPath = sessionLogPath,
            // Tests must not strand detached hosts for the production 24 h linger.
            PtyHostLingerHours = 0.02,
            PtyBackend = ptyBackend,
        };
        _runtime = BuildRuntime();
        var operations = new TestOwnedPtyHost.Operations();
        var record = operations.Record;
        operations.Record = (operation, owned) =>
        {
            record(operation, owned);
            if (operation == "dispose-core") OnDisposeCore?.Invoke();
        };
        _ownedHosts = new TestOwnedPtyHost(_runnerSettings.ResolvedPtyHostDir, operations);
    }

    /// <summary>
    /// CARD-0186 S4: drop the in-proc runtime without killing children (the production runner
    /// restart shape) and re-adopt from sidecars / pty-host manifests.
    /// </summary>
    public async Task SimulateRunnerRestartAsync(CancellationToken ct = default)
    {
        KillOnDispose = false;
        await _runtime.DisposeAsync();
        _runtime = BuildRuntime();
        await _runtime.AdoptOrphanedHostsAsync(new SystemProcessLivenessProbe(), ct);
        CaptureOwnedHosts();
    }

    public async Task AdoptOrphanedHostsAsync(CancellationToken ct = default)
    {
        await _runtime.AdoptOrphanedHostsAsync(new SystemProcessLivenessProbe(), ct);
        CaptureOwnedHosts();
    }

    private SessionRunnerRuntime BuildRuntime() =>
        new(
            Options.Create(_runnerSettings),
            NullLogger<SessionRunnerRuntime>.Instance,
            _herdrClient,
            _processLiveness, timeProvider: _labelClock);

    public async Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
    {
        // Grok gets the production transcript mapping (CARD-0080 S2) so the real GrokTranscriptTailer
        // runs inside this in-proc runtime — it can, because its transcript path is deterministic.
        // Claude and Codex deliberately stay transcript-DISABLED here: both use DISCOVERY, so their
        // tailers would search the real ~/.claude/projects and ~/.codex/sessions of the machine
        // running the tests. The fakeclaude tests that need transcript rows pump them explicitly
        // instead, and CodexTranscriptTailerTests drives the real Codex tailer against a temp
        // sessions root of its own.
        //
        // Opt-in exceptions (unique temp cwd so C2 is exact, never a recency guess):
        //   * `codexTranscript` (CARD-0108 S3) — headed Codex round-trip.
        //   * `claudeTranscript` (CARD-0168 B-tier) — real-CLI stub-proxy canaries that assert
        //     CARD-0006 bind + CARD-0055 transcript-confirm against a real Claude JSONL.
        var kind = spec.Kind;
        var isGrok = kind == Antiphon.Server.Domain.Enums.AgentKind.Grok;
        var isCodex = _codexTranscript && kind == Antiphon.Server.Domain.Enums.AgentKind.Codex;
        var isClaude = _claudeTranscript && kind == Antiphon.Server.Domain.Enums.AgentKind.ClaudeCode;
        var transcriptEnabled = isGrok && _grokTranscript || isCodex || isClaude;
        string? transcriptFormat = isGrok
            ? TranscriptFormats.Grok
            : isCodex
                ? TranscriptFormats.Codex
                : null; // Claude is the pre-Grok default — null keeps old runners' meaning.
        var request = new RunnerLaunchRequest(
            sessionId,
            spec.Exe,
            spec.Args,
            spec.Env,
            spec.Cwd,
            spec.Cols,
            spec.Rows,
            spec.MemoryLimitMb,
            TranscriptEnabled: transcriptEnabled,
            TranscriptFormat: transcriptFormat,
            Backend: SessionRunnerHttpClient.BackendWire(spec.Backend),
            Herdr: spec.Herdr,
            GrokRulesPayload: spec.GrokRulesPayload,
            CommandLineBudgetChars: spec.CommandLineBudgetChars,
            VerificationBinding: spec.VerificationBinding,
            // CARD-0514: the production HTTP client forwards the accepted generation and refuses a
            // launch that does not echo it. Dropping it here left every in-proc launch ungenerationed,
            // so a conditional-write test on this client could never fence on the real token.
            AcceptedStartedAt: spec.AcceptedStartedAt);

        _startRequests.Enqueue(request);
        BeforeStart?.Invoke();
        try
        {
            var result = await _runtime.StartAsync(request, ct);
            _ownedHosts.Capture(sessionId, result.Backend, result.VerificationBinding is not null);
            return Map(result);
        }
        catch (HerdrLaunchException ex)
        {
            // Match the real HTTP client's typed 409; prose alone is not failure evidence.
            throw MapLaunch(ex);
        }
        catch (CodexLaunchException ex)
        {
            throw new ConflictException(ex.Message, ex, ex.Code);
        }
    }

    public Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        IReadOnlyList<string> backends = _herdrClient is null
            ? [SessionBackends.PtyHost]
            : [SessionBackends.PtyHost, SessionBackends.Herdr];
        List<string>? features = [GrokRulesTransport.Capability];
        if (_herdrClient is not null)
        {
            features = [GrokRulesTransport.Capability];
            if (AdvertiseHerdrAttach)
                features.Add(RunnerCapabilityFeatures.HerdrAttach);
            if (AdvertiseHerdrNamedTabPlacement)
                features.Add(RunnerCapabilityFeatures.HerdrNamedTabPlacement);
            if (features.Count == 0)
                features = null;
        }
        if (AdvertiseVerificationCustody && _runtime.VerificationCustodyBackend is not null)
            features!.Add(RunnerCapabilityFeatures.VerificationCustodyV1);
        if (AdvertiseSessionGeneration)
            features!.Add(RunnerCapabilityFeatures.SessionGenerationV1);
        if (AdvertiseConditionalInput)
            features!.Add(RunnerCapabilityFeatures.ConditionalMaintenanceInputV1);
        features!.Add(ProviderDialogObservation.Capability);
        return Task.FromResult<RunnerCapabilitiesDto?>(new(
            "ModernConPty",
            "modern",
            "in-proc test runner",
            false,
            SessionRunnerRuntime.SupportedTranscriptFormats,
            SessionBackends: backends,
            Features: features,
            VerificationCustodyBackend: AdvertiseVerificationCustody ? _runtime.VerificationCustodyBackend : null,
            RunnerStoreId: AdvertiseVerificationCustody ? _runtime.RunnerStoreId : null));
    }

    public Task<VerificationCustodyStatus> ReadVerificationCustodyAsync(VerificationExecutionBinding binding, bool seal, CancellationToken ct)
        => _runtime.ReadCustodyAsync(binding, seal, ct);

    public Task<string?> GetSessionBackendCapabilityMismatchAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_herdrClient is null)
        {
            return Task.FromResult<string?>(
                "The in-proc test runner has no herdr client.");
        }

        return Task.FromResult<string?>(null);
    }

    public async Task<HerdrPaneInspectDto> InspectHerdrPaneAsync(string paneId, CancellationToken ct)
    {
        try
        {
            return await _runtime.InspectHerdrPaneAsync(paneId, ct);
        }
        catch (HerdrLaunchException ex)
        {
            throw MapLaunch(ex);
        }
        catch (HerdrBackendUnavailableException ex)
        {
            throw new ServiceUnavailableException(ex.Message, HerdrProblemTypes.Unreachable, ex);
        }
    }

    public async Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(
        HerdrPlacementCheckRequest request, CancellationToken ct)
    {
        try
        {
            return await _runtime.CheckHerdrPlacementAsync(request, ct);
        }
        catch (HerdrLaunchException ex)
        {
            throw MapLaunch(ex);
        }
        catch (HerdrBackendUnavailableException ex)
        {
            throw new ServiceUnavailableException(ex.Message, HerdrProblemTypes.Unreachable, ex);
        }
    }

    public async Task<SessionRunnerSessionDto> AttachHerdrAsync(HerdrAttachRequest request, CancellationToken ct)
    {
        try
        {
            return Map(await _runtime.AttachHerdrAsync(request, ct));
        }
        catch (HerdrLaunchException ex)
        {
            throw MapLaunch(ex);
        }
        catch (HerdrBackendUnavailableException ex)
        {
            throw new ServiceUnavailableException(ex.Message, HerdrProblemTypes.Unreachable, ex);
        }
    }

    private static Exception MapLaunch(HerdrLaunchException ex)
    {
        var code = string.IsNullOrWhiteSpace(ex.Code) ? "herdr_launch_failed" : ex.Code;
        if (string.Equals(code, HerdrProblemTypes.PaneNotFound, StringComparison.OrdinalIgnoreCase))
            return new RunnerProblemException(404, ex.Message, code, ex);
        return new ConflictException(ex.Message, ex, code);
    }

    public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>(_runtime.List().Select(Map).ToList());
    }

    public async Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Map(await _runtime.GetAsync(sessionId, ct));
    }

    public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var buffer = _runtime.GetBuffer(sessionId);
        return Task.FromResult(new SessionRunnerBufferDto(buffer.SessionId, buffer.Buffer, buffer.LastSequence));
    }

    public async Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var snapshot = await _runtime.GetSnapshotAsync(sessionId, ct);
        var result = new SessionRunnerSnapshotDto(
            snapshot.SessionId,
            snapshot.RawOutput,
            snapshot.RenderedScreen,
            snapshot.LastSequence,
            snapshot.StartedAt,
            snapshot.AcceptedStartedAt,
            snapshot.Dialog);
        SnapshotObserved?.Invoke(result);
        return result;
    }

    public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var transcript = _runtime.GetTranscript(sessionId);
        return Task.FromResult(new SessionRunnerTranscriptDto(
            transcript.SessionId,
            transcript.Entries.Select(MapTranscript).ToList(),
            transcript.LastSequence));
    }

    public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) =>
        _runtime.SendInputAsync(sessionId, input, ct);

    public Task<RunnerConditionalInputResult> SendConditionalInputAsync(
        Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct)
    {
        if (!AdvertiseConditionalInput)
            return Task.FromResult(new RunnerConditionalInputResult(
                sessionId, ConditionalInputOutcomes.Unsupported, null, null));
        return _runtime.SendConditionalInputAsync(sessionId, request, ct);
    }

    public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) =>
        _runtime.ClearLiveBufferAsync(sessionId, ct);

    public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) =>
        _runtime.ResizeAsync(sessionId, cols, rows, ct);

    public async Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct)
    {
        KillCalls++;
        return Map(await _runtime.KillAsync(sessionId, TimeSpan.FromSeconds(5), ct));
    }

    public async Task<RunnerKillGenerationResult> KillGenerationAsync(
        Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
        await _runtime.KillGenerationAsync(sessionId, expectedAcceptedStartedAt, TimeSpan.FromSeconds(5), ct);

    public Task<RunnerKillGenerationResult> StopGenerationAsync(
        Guid sessionId, RunnerKillGenerationRequest request, CancellationToken ct)
    {
        LastStopRequest = request;
        return _runtime.KillGenerationAsync(sessionId, request.ExpectedAcceptedStartedAt, TimeSpan.FromSeconds(5), ct,
            detachLegacyAttachment: request.DetachLegacyAttachment);
    }

    public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        var reader = _runtime.Subscribe(ct);
        await foreach (var evt in reader.ReadAllAsync(ct))
        {
            var parsed = ParseEvent(evt.EventName, evt.Json);
            if (parsed is not null)
                yield return parsed;
        }
    }

    private void CaptureOwnedHosts() => _ownedHosts.CaptureTracked(_runtime.List(), _startRequests);

    private Task? _disposal;
    private readonly object _disposalGate = new();

    /// <summary>Idempotent: every call returns the one disposal task.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_disposalGate) return new(_disposal ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            await _ownedHosts.DisposeAsync(KillOnDispose, CaptureOwnedHosts,
                async ct =>
                {
                    foreach (var session in _runtime.List())
                    {
                        ct.ThrowIfCancellationRequested();
                        if (session.Status is "Running" or "Starting")
                            await _runtime.KillAsync(session.SessionId, TimeSpan.FromSeconds(2), ct);
                    }
                }, () => _runtime.DisposeAsync().AsTask());
        }
        finally
        {
            if (KillOnDispose) await KillHostsRunningFromAsync(_runnerSettings.ResolvedPtyHostDir);
        }
    }

    /// <summary>
    /// The launcher host starts the detached session host and exits; a test that ends before that session host is
    /// recorded (a fast test, an early teardown) leaves it running, orphaned, holding images from this client's host
    /// directory. Any PtyHost whose executable lives under that directory (unique to this client) is killed and
    /// waited for. Never runs when KillOnDispose is off: restart/adoption tests keep their hosts on purpose.
    /// </summary>
    private static async Task KillHostsRunningFromAsync(string hostDirectory)
    {
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(hostDirectory)) + Path.DirectorySeparatorChar;
        foreach (var process in System.Diagnostics.Process.GetProcessesByName("Antiphon.PtyHost"))
        {
            using (process)
            {
                string? executable;
                try { executable = process.MainModule?.FileName; }
                catch (Exception) { continue; } // exited, or not ours to inspect
                if (executable is null || !executable.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    process.Kill(entireProcessTree: true);
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await process.WaitForExitAsync(deadline.Token);
                }
                catch (Exception) { /* exited meanwhile, or the fixture's delete reports what remains */ }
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
                        exited.AcceptedStartedAt));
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

        return null;
    }

    /// <summary>
    /// Every field the runner produced, including the API-call attribution and the four usage
    /// counters. Those five were dropped here until CARD-0084 S6, and the loss was silent in exactly
    /// the way that matters: a task settled through this client rolled up ZERO tokens, so its cost
    /// came out 0.00 and every price assertion downstream passed by agreeing about nothing. Usage
    /// rides the TurnEnd row for Grok and the assistant rows for Claude, and
    /// <see cref="Antiphon.Server.Application.Services.DelegationUsageRollup"/> groups by ApiCallId —
    /// so dropping either half is enough to zero the bill.
    /// </summary>
    private static SessionRunnerTranscriptEvent MapTranscript(RunnerTranscriptEvent e) =>
        new(
            e.SessionId, e.Sequence, e.Kind, e.Uuid, e.ParentUuid, e.Timestamp,
            e.Role, e.Text, e.ToolName, e.ToolInput, e.ToolUseId, e.ToolIsError, e.StopReason,
            e.ApiCallId, e.InputTokens, e.OutputTokens, e.CacheReadTokens, e.CacheCreationTokens,
            e.IsApiError, e.ApiErrorClass, e.ApiErrorStatus, e.Model, e.ModelCalls);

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
            dto.LabelObservation is { Version: 1, Intent.Version: 1 } observation ? observation : null);

    private static AgentExitReason MapExitReason(string reason) =>
        Enum.TryParse<AgentExitReason>(reason, ignoreCase: true, out var parsed)
            ? parsed
            : AgentExitReason.Unknown;

    public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

    public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
        Task.FromResult<RunnerTranscriptRangePage?>(null);
}
