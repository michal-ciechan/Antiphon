using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Antiphon.Agents.Pty;
using Antiphon.PtyHost.Client;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.SessionRunner;

/// <summary>
/// Session registry and orchestration. Since the pty-host split, the runner does NOT own ConPTY
/// processes: each session's child lives in a detached per-session Antiphon.PtyHost process, and
/// the runner talks to it over a named pipe. The runner keeps all interpretation (screen render,
/// transcripts, events) so it can be restarted freely without killing a single session.
/// </summary>
public sealed partial class SessionRunnerRuntime : IAsyncDisposable
{
    // The enum is the runner's actual dispatch surface. /capabilities derives its list from this
    // rather than a separately-maintained contract list, so a new switch arm cannot be omitted
    // from the advertised answer (CARD-0112 S1).
    internal enum TranscriptTailerKind { Claude, Grok, Codex }

    public static IReadOnlyList<string> SupportedTranscriptFormats { get; } =
        Enum.GetValues<TranscriptTailerKind>().Select(FormatFor).ToArray();

    private readonly ConcurrentDictionary<Guid, RunnerSession> _sessions = new();
    private int _startCoreSessionRegistrations;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _launchLocks = new();
    private readonly Guid _terminalSeatEpoch = Guid.NewGuid();
    private readonly ConcurrentDictionary<Guid, TerminalSeatQualification> _terminalSeatQualifications = new();
    private sealed record TerminalReleaseAction(
        TerminalSeatReleaseRequest Request, RunnerSession Session, TerminalSeatReleaseResult Result);
    private readonly ConcurrentDictionary<(Guid SessionId, Guid ActionId), TerminalReleaseAction> _terminalReleases = new();
    private readonly SessionRunnerEventHub _events = new();
    // One transcript, one session (CARD-0006 rule C1). Process-wide because the runner process is
    // the only thing that knows which sessions are live.
    private readonly TranscriptClaimRegistry _transcriptClaims = new();
    private ProcessStopIntentStore? _stopIntents;
    public ProcessStopIntentStore StopIntents
    {
        get => _stopIntents ??= new(Path.Combine(_settings.SessionLogPath, "stop-intents"),
            warning: message => _logger.LogWarning("{StopDiagnostic}", message));
        set
        {
            if (ReferenceEquals(_stopIntents, value)) return;
            _stopIntents?.Dispose();
            _stopIntents = value;
            if (_launcher is not null) _launcher.StopIntents = value;
            if (_custody?.IsValueCreated == true) _custody.Value.StopIntents = value;
            foreach (var session in _sessions.Values) session.StopIntents = value;
        }
    }
    internal void StopOwnedProcess(int pid, DateTime start, Guid sessionId, DateTime generation, ProcessStopTarget target,
        LinuxProcessIdentity? linuxIdentity = null)
    {
        KillPidBestEffort(pid, StopIntents, sessionId, generation, target, start, linuxIdentity, _logger);
    }

    private readonly SessionRunnerSettings _settings;
    private readonly RunnerWorkspaceParkService? _workspacePark;
    /// <summary>CARD-1818. The park workspace this runtime constructed, when phone-home created one.</summary>
    internal RunnerWorkspaceService? ParkWorkspaceForTest { get; private set; }
    public bool SupportsWorkspacePark => _workspacePark is not null;
    internal RunnerWorkspaceParkService? LocalWorkspaceVerifier { get; set; }
    public bool SupportsWorkspaceSourceModes => _workspacePark is not null || LocalWorkspaceVerifier is not null;
    private readonly ShadowCopyStore _shadowStore;
    private readonly PtyHostLauncher _launcher;
    // Herdr extraction slice 7: the Herdr pane backend (client, placement coordinator, named-tab
    // resolver and the Herdr launch/attach/adoption branches). Non-Herdr runner code names only the interface.
    private readonly IHerdrRunnerBackend _herdr;
    private readonly TimeProvider _labelClock;
    private readonly IProcessLivenessProbe _processLiveness;
    private readonly ILogger<SessionRunnerRuntime> _logger;
    private readonly RunnerStartupDiagnostics _startup;
    private readonly Lazy<RunnerCustodyLedger> _custody;
    private readonly Lazy<string?> _custodyBackend;
    private readonly Lazy<PtyBackendDecision> _backendDecision;

    public PtyBackendDecision BackendDecision => _backendDecision.Value;
    internal Func<string?, PtyBackendDecision> BackendResolver { get; init; } = PtyBackendPolicy.Resolve;
    internal bool BackendPlatformIsWindows { get; init; } = OperatingSystem.IsWindows();

    /// <summary>
    /// CARD-0604 D-17. Windows is unchanged: modern ConPTY, job object, windows-job-v1. Linux
    /// advertises linux-cgroup-v1 only when the live probe passes -- custody root present for
    /// this kernel's cgroup version, both root-owned helpers reachable through sudo -n, and this
    /// process not already under no_new_privs. Probed once: the answer is a property of the
    /// container, and a per-call sudo would put two subprocesses on every capabilities read.
    /// </summary>
    public string? VerificationCustodyBackend => _custodyBackend.Value;

    // The DI singleton owns samples. Reads never launch a child. Read only through Codex (slice 14).
    internal CodexCliVersionProbe? CodexCliProbe { get; set; }

    private readonly ICodexRunnerBackend _codex;

    /// <summary>Slice 14: the runner's Codex code (CLI-version probe reads; the stateless parts are interface statics).</summary>
    internal ICodexRunnerBackend Codex => _codex;

    private readonly ILinuxCustodyRecovery? _linuxRecovery;

    private string? DetectCustodyBackend() => BackendPlatformIsWindows
        ? BackendDecision.Backend == PtyBackend.ModernConPty
            ? VerificationCustodyBackends.WindowsJob : null
        : LinuxCgroupCustodyProbe.Detect(
            CustodyEnvironment ?? new LinuxCustodyEnvironment(_settings.LinuxCustodyQualified));

    /// <summary>Test seam for the Linux probe. Production leaves it null and probes for real.</summary>
    internal ILinuxCustodyEnvironment? CustodyEnvironment { get; init; }
    public Guid RunnerStoreId => _custody.Value.Store.StoreId;
    private bool HasCustodyLedger => _custody.IsValueCreated
        || Directory.Exists(Path.Combine(_settings.SessionLogPath, "verification-custody"))
        || File.Exists(Path.Combine(_settings.SessionLogPath, "verification-custody.identity.json"));

    /// <summary>
    /// CARD-0162: fired when the set of live herdr panes changes (launch / adopt / exit) so the
    /// event pump can recycle its subscription.
    /// </summary>
    public event Action? PaneSetChanged;

    /// <summary>
    /// CARD-0497 G-10: how many sessions <see cref="StartCoreAsync"/> inserted into
    /// <c>_sessions</c>, including ones the launch catch later removed. Distinguishes
    /// "policy refused before TryAdd" from "registered then torn down".
    /// </summary>
    internal int StartCoreSessionRegistrations => _startCoreSessionRegistrations;

    /// <summary>
    /// CARD-0514 test seam: fires after generation/sequence validation and before the backend write.
    /// Production never sets this.
    /// </summary>
    internal Func<Guid, RunnerConditionalInputRequest, Task>? ConditionalInputBeforeWrite { get; set; }

    // Tests hold the same gate as launch/replacement without starting a provider.
    internal SemaphoreSlim LaunchGateForTest(Guid sessionId) =>
        _launchLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));

    /// <summary>CARD-2785: the first wait before a session reconnects to its host. Only a test changes it.</summary>
    internal TimeSpan HostReconnectDelay { get; set; } = TimeSpan.FromMilliseconds(250);

    private (SemaphoreSlim SessionGate, TimeSpan Delay) ReconnectPolicy(Guid sessionId) =>
        (_launchLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1)), HostReconnectDelay);

    /// <summary>
    /// CARD-2791: how long a custody read waits for the session's host. Longer than one request to a host
    /// (30 s) and shorter than the server waits for the answer (60 s). It does not cover the helper that ends
    /// what a dead host left, which has 45 s of its own, so that answer can come too late for the server.
    /// </summary>
    private static readonly TimeSpan CustodyReadLimit = TimeSpan.FromSeconds(40);

    // Most commands hold a session's gate for less. An older server asks for a decision when a compaction
    // stop is refused, so a refusal must mean a session that is really stuck.
    private static readonly TimeSpan BusySessionWait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// CARD-2786: false when <paramref name="refuseWhenBusy"/> is set and another command keeps the
    /// session's gate. A caller that holds the runner's lock must set it: an input to a host that does not
    /// read holds the gate for as long as its agent does not read, and every other session's launch and
    /// stop needs that lock. Such a caller holds the lock for this wait at most, and then for the time of
    /// its own work. A kill or a release may wait instead, because it ends such an input.
    /// </summary>
    private static async Task<bool> EnterSessionAsync(SemaphoreSlim gate, bool refuseWhenBusy, CancellationToken ct)
    {
        if (refuseWhenBusy)
            return await gate.WaitAsync(BusySessionWait, ct);
        await gate.WaitAsync(ct);
        return true;
    }

    internal enum InputAuthorization { Allowed, ReleaseInProgress, Exited }

    internal sealed class InputRefusedException(InputAuthorization outcome)
        : InvalidOperationException($"Session input refused: {outcome}.")
    {
        internal InputAuthorization Outcome { get; } = outcome;
    }

    /// <summary>CARD-2780: refused before the first byte and before any record of the input.</summary>
    private sealed class StopRefusedInputException(Guid sessionId)
        : IOException($"Session '{sessionId}' is being stopped; the input was not written.");

    internal const string ReleaseInProgressInputOutcome = "release-in-progress";

    // Shared production decision, called only while the launch gate is held.
    internal static InputAuthorization AuthorizeInputUnderGate(RunnerSession session) =>
        session.TerminalReleaseInProgress ? InputAuthorization.ReleaseInProgress
            : session.HasExited ? InputAuthorization.Exited : InputAuthorization.Allowed;

    private async Task<InputAuthorization> WriteInputUnderGateAsync(
        RunnerSession session, string input, CancellationToken ct, Action? beforeBackendWrite = null)
    {
        var authorization = AuthorizeInputUnderGate(session);
        if (authorization != InputAuthorization.Allowed) return authorization;
        session.RefuseInput();
        try
        {
            if (session.BeginDeliveryWrite(input))
            {
                if (_terminalSeatQualifications.TryGetValue(session.SessionId, out var qualification))
                    qualification.Discard();
                await session.CaptureDeliveryEvidenceAsync(_terminalSeatEpoch, RunnerStoreId, ct);
            }
            // Capture precedes every backend/composer byte. WriteAsync still owns the
            // original input log, composer custody and completed-write revision.
            await session.WriteAsync(input, ct, beforeBackendWrite);
            session.CompleteDeliveryWrite(input);
        }
        catch
        {
            session.InvalidateDeliveryEvidence();
            throw;
        }
        return InputAuthorization.Allowed;
    }

    /// <summary>CARD-0079 test seam: after the stop request is accepted and before the final observation.</summary>
    internal Func<Guid, Task>? CompactionStopBeforeFinalCheck { get; set; }

    /// <summary>CARD-0079 test seam: after final validation and before the process signal.</summary>
    internal Func<Guid, Task>? CompactionStopBeforeSignal { get; set; }

    internal List<(Guid SessionId, Guid AttemptId)> CompactionStopSignals { get; } = new();

    private readonly ConcurrentDictionary<Guid, CompactionContinuationStopResult> _compactionStops = new();

    /// <summary>CARD-0514 test seam: actual backend writes, not the runner input log.</summary>
    internal IReadOnlyList<(Guid SessionId, string Input)> SnapshotBackendWrites()
    {
        var list = new List<(Guid SessionId, string Input)>();
        foreach (var (id, session) in _sessions)
        {
            foreach (var input in session.BackendInput)
                list.Add((id, input));
        }

        return list;
    }

    public SessionRunnerRuntime(
        IOptions<SessionRunnerSettings> settings,
        ILogger<SessionRunnerRuntime> logger,
        HerdrClient? herdrClient = null,
        IProcessLivenessProbe? processLiveness = null,
        RunnerStartupDiagnostics? startupDiagnostics = null,
        TimeProvider? timeProvider = null,
        CodexCliVersionProbe? codexCliProbe = null,
        IOptions<PhoneHomeSettings>? phoneHomeSettings = null,
        RunnerWorkspaceParkService? workspaceParkService = null,
        ILinuxCustodyRecovery? linuxRecovery = null,
        RunnerRepositoryActivity? repositoryActivity = null)
    {
        _settings = settings.Value;
        _linuxRecovery = linuxRecovery;
        _processLiveness = processLiveness ?? new SystemProcessLivenessProbe();
        _workspacePark = workspaceParkService;
        if (_workspacePark is null && phoneHomeSettings?.Value is { Enabled: true } phoneHome)
        {
            var parkWorkspace = new RunnerWorkspaceService(phoneHome.RepositoryPolicy(), phoneHome.AllowedCwd);
            parkWorkspace.Activity = repositoryActivity;
            _workspacePark = new(parkWorkspace);
        }
        if (_workspacePark is null) LocalWorkspaceVerifier = new();
        ParkWorkspaceForTest = _workspacePark?.Workspace;
        _backendDecision = new(() => BackendResolver(_settings.PtyBackend));
        CodexCliProbe = codexCliProbe;
        _codex = ICodexRunnerBackend.Create(() => CodexCliProbe);
        _custody = new(() => new RunnerCustodyLedger(
            Path.Combine(_settings.SessionLogPath, "verification-custody"),
            recovery: _linuxRecovery ?? new LinuxInstalledCustodyRecovery(_processLiveness)) { StopIntents = StopIntents });
        _custodyBackend = new(DetectCustodyBackend);
        _logger = logger;
        _startup = startupDiagnostics ?? new RunnerStartupDiagnostics(logger);
        _labelClock = timeProvider ?? TimeProvider.System;
        _herdr = IHerdrRunnerBackend.Create(this, herdrClient, _settings, logger, _processLiveness, _labelClock);
        _shadowStore = new ShadowCopyStore(_settings.PtyHostBinDir);
        _launcher = new PtyHostLauncher(_shadowStore, _settings.ResolvedPtyHostSourceDir);
        if (OperatingSystem.IsLinux()) _launcher.StopIntents = StopIntents;
        _transcriptClaims.ClaimDisplaced += OnTranscriptClaimDisplaced;
        _absence = CreateAbsenceEvidence(phoneHomeSettings?.Value is { Enabled: true } ph ? ph.LaunchGenerationsPath : null);
        if (OperatingSystem.IsWindows() && _settings.PtyHostSocketDirMode == PtyHostSocketDirMode.Owned)
            _logger.LogInformation("PtyHostSocketDirMode Owned is ignored on Windows; pty-host pipes keep antiphon-pty-<id>");
    }

    // CARD-1153: the evidence service, or null when its store could not be initialized (the feature
    // is then unavailable; launches are unaffected).
    private readonly RunnerAbsenceEvidenceService? _absence;
    private volatile bool _absenceAdoptionComplete;

    /// <summary>
    /// CARD-1153 S2 test seam: invoked at each creation path's first provider effect (pty launch,
    /// Herdr attach contact, adoption registration) with the path name. Production never sets it.
    /// </summary>
    internal Func<Guid, string, Task>? CreationEffectForTest { get; set; }
    internal RunnerWorkspaceUseGate? WorkspaceUseGate { get; set; }
    private RunnerCompletedCardWorkspaceTransport? _completedCardWorkspace;
    internal RunnerCompletedCardWorkspaceTransport? CompletedCardWorkspace
    {
        get => _completedCardWorkspace;
        set
        {
            _completedCardWorkspace = value;
            if (value is not null) WorkspaceUseGate = value.Gate;
        }
    }
    internal bool SupportsCompletedCardWorkspace => CompletedCardWorkspace is not null;
    internal Task<CompletedCardWorkspaceInspectionResponse> InspectCompletedCardWorkspaceAsync(
        CompletedCardWorkspaceInspectRequest request, CancellationToken ct) =>
        CompletedCardWorkspace is { } service ? service.InspectAsync(request, ct)
            : throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedOperation, "unsupported_operation", 501);
    internal Task<CompletedCardWorkspaceRemovalResponse> RemoveCompletedCardWorkspaceAsync(
        CompletedCardWorkspaceCommand command, CancellationToken ct) =>
        CompletedCardWorkspace is { } service ? service.RemoveAsync(command, ct)
            : throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedOperation, "unsupported_operation", 501);
    internal Func<Task>? WorkspaceCensusForTest { get; set; }

    /// <summary>CARD-1153 S2 test seam: inside the launch gate, before a prepare/certify decision.</summary>
    internal Func<Guid, Task>? AbsenceDecisionUnderGateForTest { get; set; }

    internal RunnerAbsenceEvidenceService? AbsenceEvidence => _absence;

    /// <summary>Advertise <see cref="RunnerAbsenceEvidence.Feature"/> only while this is true.</summary>
    public bool AbsenceEvidenceReady => _absence?.Ready == true;

    private RunnerAbsenceEvidenceService? CreateAbsenceEvidence(string? launchGenerationsPath)
    {
        try
        {
            var store = new RunnerAbsenceEvidenceStore(_settings.SessionLogPath);
            var inspection = new RunnerAbsenceArtifactInspection(
                _settings,
                id => _sessions.TryGetValue(id, out var session)
                    ? session.HasExited ? RunnerAbsenceRuntimeEntry.Exited : RunnerAbsenceRuntimeEntry.Live
                    : RunnerAbsenceRuntimeEntry.None,
                () => _absenceAdoptionComplete,
                id => HasCustodyLedger && _custody.Value.Store.ReadReservations().Any(b => b.Generation.SessionId == id),
                launchGenerationsPath);
            return new RunnerAbsenceEvidenceService(store, inspection, () => RunnerStoreId, _labelClock, _logger);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Absence evidence store unavailable; absence certification is disabled for this runner process");
            return null;
        }
    }

    /// <summary>CARD-1153 D-1: prepare a freshly allocated id, under the per-session launch gate.</summary>
    public async Task<RunnerAbsenceOutcome<RunnerAbsencePrepared>> PrepareAbsenceEvidenceAsync(
        RunnerAbsenceRequest request, CancellationToken ct, bool refuseWhenBusy = false)
    {
        if (_absence is null)
            return RunnerAbsenceOutcome<RunnerAbsencePrepared>.Refuse(RunnerAbsenceRefusalCodes.Unavailable, 503, "evidence store unavailable");
        var gate = _launchLocks.GetOrAdd(request.SessionId, _ => new SemaphoreSlim(1, 1));
        if (!await EnterSessionAsync(gate, refuseWhenBusy, ct))
            return RunnerAbsenceOutcome<RunnerAbsencePrepared>.Refuse(RunnerAbsenceRefusalCodes.Unavailable, 503, "session busy");
        try
        {
            if (AbsenceDecisionUnderGateForTest is { } hook) await hook(request.SessionId);
            return _absence.Prepare(request);
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// CARD-1153 D-2: certify and close an unused id, under the same launch gate every creation
    /// path holds, so a certificate and a creation can never both succeed.
    /// </summary>
    public async Task<RunnerAbsenceOutcome<RunnerAbsenceCertificate>> CertifyAbsenceAsync(
        RunnerAbsenceRequest request, CancellationToken ct, bool refuseWhenBusy = false)
    {
        if (_absence is null)
            return RunnerAbsenceOutcome<RunnerAbsenceCertificate>.Refuse(RunnerAbsenceRefusalCodes.Unavailable, 503, "evidence store unavailable");
        var gate = _launchLocks.GetOrAdd(request.SessionId, _ => new SemaphoreSlim(1, 1));
        if (!await EnterSessionAsync(gate, refuseWhenBusy, ct))
            return RunnerAbsenceOutcome<RunnerAbsenceCertificate>.Refuse(RunnerAbsenceRefusalCodes.Unavailable, 503, "session busy");
        try
        {
            if (AbsenceDecisionUnderGateForTest is { } hook) await hook(request.SessionId);
            return _absence.Certify(request);
        }
        finally { gate.Release(); }
    }

    // CARD-1153 A-5, called under the launch gate. The fence is read-only and runs at gate entry,
    // before custody PrepareStart; it throws SessionIdentityClosedException for a certified id and
    // (F1) for any evidence read it cannot prove open: a closure survives storage failure. The write-ahead marker runs after request validation and before the
    // first disk or provider effect (custody admission, Grok rules file, manifest/sidecar, launch),
    // so a validation refusal keeps its existing no-disk-effect behaviour.
    private void RequireOpenIdentityUnderGate(Guid sessionId) => _absence?.RequireOpenIdentity(sessionId);

    internal void RecordCreationAttemptUnderGate(Guid sessionId, DateTime? acceptedStartedAt) =>
        _absence?.RecordCreationAttempt(sessionId, acceptedStartedAt);

    internal Task CreationEffectAsync(Guid sessionId, string path) =>
        CreationEffectForTest is { } hook ? hook(sessionId, path) : Task.CompletedTask;

    // Adoption runs before readiness and outside a launch gate: record the discovered id as
    // attempted. A closed record with a surviving artifact is runner-store tampering (H-24), and an
    // unknown evidence read cannot reopen anything here: the artifact already exists. Keep the
    // session (adoption is existing work, never a new creation) and latch evidence for this epoch.
    internal void RecordAdoptedAttempt(Guid sessionId, DateTime? acceptedStartedAt)
    {
        try { _absence?.RecordCreationAttempt(sessionId, acceptedStartedAt); }
        catch (SessionIdentityClosedException ex)
        {
            _absence?.Latch(ex.EvidenceProblem is null
                ? $"closed identity {sessionId:D} has a surviving artifact at adoption"
                : $"adoption of {sessionId:D} found unknown evidence");
        }
    }

    private void OnTranscriptClaimDisplaced(string path, Guid previousOwner, Guid newOwner)
    {
        if (_sessions.TryGetValue(previousOwner, out var session))
        {
            session.OnTranscriptClaimRevoked(path, newOwner);
            return;
        }

        _logger.LogWarning(
            "claim restored from the sidecar of session {Prev} on {Path} was displaced by its namesake {New}; the previous owner is not a live session",
            previousOwner, path, newOwner);
    }

    internal void NotifyPaneSetChanged() => PaneSetChanged?.Invoke();

    /// <summary>
    /// CARD-0162: live herdr sessions with a known pane id (pump subscription + verification).
    /// </summary>
    internal IReadOnlyList<LiveHerdrPane> LiveHerdrPanes()
    {
        var result = new List<LiveHerdrPane>();
        foreach (var (id, session) in _sessions)
        {
            if (session.HasExited) continue;
            if (session.HerdrPaneId is not { } paneId) continue;
            result.Add(new LiveHerdrPane(id, paneId, session));
        }

        return result;
    }

    /// <summary>The Herdr pane backend (slice 7): the only way runner code reaches Herdr behaviour.</summary>
    internal IHerdrRunnerBackend Herdr => _herdr;

    // Controlled pause for the pending-adoption publication race regression.
    internal Func<Task>? BeforePendingHerdrPublicationAsync { get; set; }

    // Session registry members the Herdr backend uses for its launch, attach and adoption branches.
    internal ConcurrentDictionary<Guid, RunnerSession> SessionTable => _sessions;
    internal SessionRunnerEventHub Events => _events;
    internal RunnerStartupDiagnostics Startup => _startup;

    /// <summary>A new session wired to this runtime's settings, events, claims, liveness probe and stop intents.</summary>
    internal RunnerSession NewRunnerSession(Guid sessionId) =>
        new(sessionId, _settings, _events, _logger, _transcriptClaims, _processLiveness) { StopIntents = StopIntents };

    /// <summary>
    /// CARD-0382: refuse unsafe Grok rules before a <see cref="RunnerSession"/> is registered,
    /// a host starts, or Herdr is contacted. Herdr expands whole-argument <c>$env:NAME</c>
    /// tokens with <see cref="LaunchEnvTokens.TryResolveEnvToken"/> first; PtyHost does not.
    /// Identity is the request's Grok transcript/kind, not the executable basename.
    /// </summary>
    private static void EnsureGrokRulesArgvSafe(RunnerLaunchRequest request, bool useHerdr)
    {
        var isGrok = string.Equals(request.TranscriptFormat, TranscriptFormats.Grok, StringComparison.OrdinalIgnoreCase)
            || string.Equals(request.Herdr?.AgentKind, HerdrAgentKinds.Grok, StringComparison.OrdinalIgnoreCase);
        var args = request.Args ?? Array.Empty<string>();
        IReadOnlyList<string> effective = args;
        IReadOnlyList<string?>? tokenNames = null;
        if (useHerdr && args.Count > 0)
        {
            var env = request.Env ?? new Dictionary<string, string>();
            var expanded = new string[args.Count];
            var names = new string?[args.Count];
            for (var i = 0; i < args.Count; i++)
            {
                var original = args[i] ?? "";
                if (LaunchEnvTokens.TryResolveEnvToken(original, env, out var resolved))
                {
                    expanded[i] = resolved;
                    LaunchEnvTokens.TryReadEnvTokenName(original, out var name);
                    names[i] = name;
                }
                else
                {
                    expanded[i] = original;
                }
            }

            effective = expanded;
            tokenNames = names;
        }

        var violation = GrokRulesArgvPolicy.ValidateArgv(
            effective, OperatingSystem.IsWindows(), isGrok, tokenNames);
        if (violation is null)
            return;

        throw new GrokRulesLaunchException(
            $"Session {request.SessionId:D}: {GrokRulesArgvPolicy.Format(violation)}");
    }

    internal void RequireSupportedCodexModel(RunnerLaunchRequest request) =>
        _codex.RequireSupportedModel(request);

    public Task<RunnerSessionDto> StartAsync(RunnerLaunchRequest request, CancellationToken ct) =>
        StartAsync(request, processMayExist: null, ct);

    /// <param name="processMayExist">
    /// CARD-0683: called once, before the first step that can create a process or a custody record.
    /// A start that throws without calling it left nothing behind and may be repeated.
    /// </param>
    internal Task<RunnerSessionDto> StartAsync(
        RunnerLaunchRequest request, Action? processMayExist, CancellationToken ct) =>
        StartAsync(request, processMayExist, step: null, ct);

    internal async Task<RunnerSessionDto> StartAsync(
        RunnerLaunchRequest request, Action? processMayExist, Action<string>? step, CancellationToken ct)
    {
        // Before the launch lock's session work, and before custody: a mismatched OS must not
        // create a session, mutate custody, materialize Grok files or start a child.
        step?.Invoke("program");
        RunnerPlatformLaunchGuard.RefuseBeforeLaunch(request.RequiredPlatform);
        RequireSupportedCodexModel(request);
        if (!OperatingSystem.IsWindows()
            && (request.Backend is null
                || string.Equals(request.Backend, SessionBackends.PtyHost, StringComparison.OrdinalIgnoreCase)))
            UnixPtyArgvGuard.VerifyOrThrow(request.Exe, request.Args);
        step?.Invoke("workspaceUse");
        await using var workspace = WorkspaceUseGate is null ? null :
            await WorkspaceUseGate.AcquireUseAsync(request.Cwd, ct);
        step?.Invoke("sessionGate");
        var gate = _launchLocks.GetOrAdd(request.SessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            step?.Invoke("identity");
            RequireOpenIdentityUnderGate(request.SessionId);
            step?.Invoke("custody");
            if (request.VerificationBinding is null)
            {
                if (HasCustodyLedger) _custody.Value.RequireUntrackedSession(request.SessionId);
                var result = await StartCoreAsync(request, processMayExist, step, ct);
                RetainWorkspaceOwner(request.Cwd, request.SessionId);
                return result;
            }
            processMayExist?.Invoke();
            RecordCreationAttemptUnderGate(request.SessionId, request.AcceptedStartedAt);
            using var custodyLease = _custody.Value.AcquireSession(request.SessionId);
            if (!_custody.Value.PrepareStart(request, BackendDecision.Requested, VerificationCustodyBackend))
            {
                if (_sessions.TryGetValue(request.SessionId, out var existing)
                    && existing.VerificationBinding == request.VerificationBinding)
                    return existing.ToDto();
                throw new VerificationCustodyException("verification_custody_attempt_already_recorded");
            }
            var started = await StartCoreAsync(request, processMayExist: null, step, ct);
            RetainWorkspaceOwner(request.Cwd, request.SessionId);
            return started;
        }
        finally { gate.Release(); }
    }

    public async Task<VerificationCustodyStatus> ReadCustodyAsync(VerificationExecutionBinding binding,
        bool seal, CancellationToken ct) => await await BeginCustodyReadAsync(new(binding, seal), ct);

    public async Task<VerificationCustodyStatus> RecoverDeadCustodyAsync(VerificationExecutionBinding binding, CancellationToken ct) =>
        await await BeginCustodyReadAsync(new(binding, Seal: false, DeadHostOnly: true), ct);

    /// <summary>
    /// CARD-2791: records the seal and returns the read, which goes on and waits for the session's host. A
    /// caller that holds the runner's lock releases it in between. The read keeps the session's gate and its
    /// custody lease to its end, so a start of the same session comes before the seal or after the read.
    /// </summary>
    internal async Task<Task<VerificationCustodyStatus>> BeginCustodyReadAsync(
        PhoneHomeReadCustodyRequest request, CancellationToken ct, bool refuseWhenBusy = false)
    {
        var binding = request.Binding;
        var gate = _launchLocks.GetOrAdd(binding.Generation.SessionId, _ => new SemaphoreSlim(1, 1));
        if (!await EnterSessionAsync(gate, refuseWhenBusy, ct))
            return Task.FromResult(new VerificationCustodyStatus(binding, VerificationCustodyState.Unknown, "custody_session_busy"));
        IDisposable? lease = null;
        try
        {
            lease = _custody.Value.AcquireSession(binding.Generation.SessionId);
            if (request.Seal && !request.DeadHostOnly) _custody.Value.Seal(binding);
            else _custody.Value.Store.RequireBinding(binding);
            return FinishCustodyReadAsync(binding, request.Seal, request.DeadHostOnly, gate, lease, ct);
        }
        catch
        {
            lease?.Dispose();
            gate.Release();
            throw;
        }
    }

    private async Task<VerificationCustodyStatus> FinishCustodyReadAsync(VerificationExecutionBinding binding,
        bool seal, bool deadHostOnly, SemaphoreSlim gate, IDisposable lease, CancellationToken ct)
    {
        try
        {
            await Task.Yield(); // The caller releases the runner's lock now.
            if (_custody.Value.ReadFinal(binding) is { } final) return NoteUnresolved(final);
            if (deadHostOnly)
            {
                // The recovery-only request can neither create the seal nor contact a live
                // producer. The ledger checks the prior seal, namespace and host liveness.
                var recorded = _custody.Value.ReadProducer(binding);
                return NoteUnresolved(recorded is not null ? _custody.Value.Accept(recorded)
                    : _custody.Value.ReleaseDeadHost(binding));
            }
            _sessions.TryGetValue(binding.Generation.SessionId, out var session);
            using var deadline = new CancellationTokenSource(CustodyReadLimit, _labelClock);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, session?.HostWaits ?? CancellationToken.None, deadline.Token);
            try
            {
                if (session?.VerificationBinding == binding)
                {
                    var status = await session.CollectCustodyAsync(seal, wait.Token);
                    if (!ct.IsCancellationRequested)
                        wait.Token.ThrowIfCancellationRequested();
                    if (status.Reason != "custody_observer_unavailable" ||
                        binding.Backend != VerificationCustodyBackends.LinuxCgroup)
                        return NoteUnresolved(status);
                }
                if (_custody.Value.ReadProducer(binding) is null
                    && OperatingSystem.IsLinux() && binding.Backend == VerificationCustodyBackends.LinuxCgroup
                    && await TryReadRetainedLinuxCustodyAsync(binding, seal, wait.Token) is { } retained)
                    return NoteUnresolved(retained);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The limit or a stop, as if the host had not answered. A release below proves by itself that the host is gone.
            }
            // The host saves its receipt before it answers, so this also holds what came with a late answer.
            if (_custody.Value.ReadProducer(binding) is { } producer)
                return NoteUnresolved(_custody.Value.Accept(producer));
            if (seal && binding.Backend == VerificationCustodyBackends.LinuxCgroup)
                return NoteUnresolved(_custody.Value.ReleaseDeadHost(binding));
            return NoteUnresolved(_custody.Value.ReadUnavailable(binding));
        }
        finally
        {
            lease.Dispose();
            gate.Release();
        }
    }

    private async Task<VerificationCustodyStatus?> TryReadRetainedLinuxCustodyAsync(
        VerificationExecutionBinding binding, bool seal, CancellationToken ct)
    {
        var ledger = _custody.Value;
        var host = ledger.Store.ReadRecord<VerificationHostIdentity>(binding, "host-identity.json");
        if (host is null || !_processLiveness.IsAlive(host.HostPid, host.HostStartTimeUtc))
            return null;
        ledger.RequireHost(binding, host);
        var pipeName = PtyHostProtocol.PipeNameFor(binding.Generation.SessionId);
        var policy = PtyHostPeerPolicy.Create(PtyHostPeerCheckMode.Enforce, isWindows: false, isLinux: true,
            host.HostPid, host.HostStartTimeUtc, _processLiveness, PtyHostPeerPolicy.FileProbe,
            PtyHostPeerCredentials.Read, _ => { });
        try
        {
            await using var client = await PtyHostClient.ConnectAsync(pipeName, TimeSpan.FromSeconds(5), ct, policy);
            if (client.Hello.SessionId != binding.Generation.SessionId ||
                client.Hello.HostInstanceId != host.HostInstanceId)
                throw new VerificationCustodyException("verification_custody_identity_mismatch");
            var status = await client.GetCustodyAsync(binding, seal, ct);
            return ledger.Accept(status);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or PtyHostPeerRefusedException)
        {
            return null;
        }
    }

    private VerificationCustodyStatus NoteUnresolved(VerificationCustodyStatus status)
    {
        if (status.Binding.Backend != VerificationCustodyBackends.LinuxCgroup || status.Receipt is not null)
            return status;
        if (status.State is not (VerificationCustodyState.Draining or VerificationCustodyState.Unknown))
            return status;
        var store = _custody.Value.Store;
        var binding = status.Binding;
        var now = _labelClock.GetUtcNow().UtcDateTime;
        if (now.Kind != DateTimeKind.Utc)
            now = DateTime.SpecifyKind(now, DateTimeKind.Utc);
        var first = store.ReadRecord<LinuxUnresolvedRecord>(binding, "linux-unresolved.json");
        if (first is null)
        {
            store.WriteRecord(binding, "linux-unresolved.json",
                new LinuxUnresolvedRecord(1, now, status.State.ToString()));
            return status;
        }

        var seen = first.FirstSeenUtc.Kind == DateTimeKind.Utc
            ? first.FirstSeenUtc
            : DateTime.SpecifyKind(first.FirstSeenUtc, DateTimeKind.Utc);
        if (now - seen < TimeSpan.FromMinutes(30))
            return status;
        if (store.ReadRecord<LinuxUnresolvedWarning>(binding, "linux-unresolved-warning.json") is not null)
            return status;
        store.WriteRecord(binding, "linux-unresolved-warning.json",
            new LinuxUnresolvedWarning(1, seen, now, status.State.ToString()));
        var container = status.Host?.ContainerId ?? Guid.Empty;
        _logger.LogWarning(
            "custody-unresolved execution {ExecutionId} container {ContainerId}",
            binding.ExecutionId.ToString("D"),
            container.ToString("D"));
        return status;
    }

    public VerificationExecutionBinding ResolveCustodyBinding(Guid sessionId, Guid executionId, DateTime acceptedStartedAt) =>
        _custody.Value.Resolve(sessionId, executionId, acceptedStartedAt);

    internal RunnerCustodyLedger CustodyForTests => _custody.Value;

    internal void AdoptSessionForTests(RunnerSession session)
    {
        if (!_sessions.TryAdd(session.SessionId, session))
            throw new InvalidOperationException("session already adopted");
    }

    internal RunnerSession SessionForTests(Guid sessionId) => _sessions[sessionId];

    private async Task<RunnerSessionDto> StartCoreAsync(
        RunnerLaunchRequest request, Action? processMayExist, Action<string>? step, CancellationToken ct)
    {
        step?.Invoke("validate");
        if (request.SessionId == Guid.Empty)
            throw new ArgumentException("SessionId must not be empty.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.Exe))
            throw new ArgumentException("Exe must not be empty.", nameof(request));
        if (request.Cols <= 0 || request.Rows <= 0)
            throw new ArgumentException("Terminal size must be positive.", nameof(request));
        if (request.MemoryLimitMb < 0)
            throw new ArgumentException("MemoryLimitMb must not be negative.", nameof(request));
        if (request.TranscriptFormat is { } format
            && !TryResolveTranscriptTailer(format, out _))
        {
            throw new UnsupportedTranscriptFormatException(format, SupportedTranscriptFormats);
        }

        // CARD-0160: Backend validation. Null = pty-host (pre-herdr meaning). Unknown → throw.
        var backend = request.Backend;
        if (backend is not null
            && !string.Equals(backend, SessionBackends.PtyHost, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(backend, SessionBackends.Herdr, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Unsupported session backend '{backend}'. Supported: {SessionBackends.PtyHost}, {SessionBackends.Herdr}.",
                nameof(request));
        }

        var useHerdr = string.Equals(backend, SessionBackends.Herdr, StringComparison.OrdinalIgnoreCase);
        // JSON can supply absent argv despite the contract's non-null annotations. Refuse
        // malformed Grok input before rules scanning, file materialization or native launch.
        var isGrok = string.Equals(request.TranscriptFormat, TranscriptFormats.Grok, StringComparison.OrdinalIgnoreCase)
            || string.Equals(request.Herdr?.AgentKind, HerdrAgentKinds.Grok, StringComparison.OrdinalIgnoreCase);
        if (isGrok && (request.Args is null || request.Args.Any(arg => arg is null)))
            throw new ArgumentException("Args must not be null or contain null elements.", nameof(request));

        EnsureGrokRulesArgvSafe(request, useHerdr);
        if (!useHerdr && string.Equals(request.TranscriptFormat, TranscriptFormats.Grok, StringComparison.OrdinalIgnoreCase))
            IHerdrRunnerBackend.RequireNativeResume(request.SessionId, request, HerdrAgentKinds.Grok, _logger);
        if (useHerdr && request.Herdr is null)
            throw new ArgumentException("Herdr launch requires HerdrLaunchOptions.", nameof(request));
        if (useHerdr)
            _herdr.EnsureAvailable();
        if (useHerdr && !HerdrAgentKinds.IsSupported(request.Herdr!.AgentKind))
        {
            throw new ArgumentException(
                $"Unsupported herdr agent kind '{request.Herdr.AgentKind}'. Supported: {string.Join(", ", HerdrAgentKinds.Supported)}.",
                nameof(request));
        }

        if (request.GrokRulesPayload is { } rules)
        {
            step?.Invoke("rules");
            _settings.GrokRules.Validate();
            GrokRulesTransport.Encode(rules,
                string.Equals(request.TranscriptFormat, TranscriptFormats.Grok, StringComparison.OrdinalIgnoreCase),
                _settings.GrokRules.MaxFileBytes);
            var effective = useHerdr
                ? request.Args.Select(arg => LaunchEnvTokens.TryResolveEnvToken(arg, request.Env, out var value) ? value : arg).ToArray()
                : request.Args;
            if (GrokRulesTransport.HasExplicitRules(effective))
                throw new GrokRulesTransportException("grok_rules_source_conflict", "Move the append to SystemPromptAppend.");
            if (_sessions.TryGetValue(request.SessionId, out var running) && !running.HasExited)
                throw new InvalidOperationException($"Session '{request.SessionId}' is already running.");
            var store = new GrokRulesFileStore(_settings.SessionLogPath, _settings.GrokRules);
            var bootstrap = GrokRulesTransport.Bootstrap(store.PathFor(request.SessionId));
            var finalArgs = request.Args.ToList();
            var terminator = finalArgs.IndexOf("--");
            finalArgs.InsertRange(terminator < 0 ? finalArgs.Count : terminator, ["--rules", bootstrap]);
            request = request with { Args = finalArgs };
            EnsureGrokRulesArgvSafe(request, useHerdr);
            var budget = request.CommandLineBudgetChars ?? 30000;
            var actualArgs = useHerdr
                ? finalArgs.Select(arg => LaunchEnvTokens.TryResolveEnvToken(arg, request.Env, out var value) ? value : arg)
                : finalArgs;
            var actualLength = request.Exe.Length + actualArgs.Sum(arg => arg.Length + 3);
            if (budget <= 0 || actualLength > budget)
                throw new GrokRulesTransportException("grok_rules_argv_unsafe", "command_line_budget");
            RecordCreationAttemptUnderGate(request.SessionId, request.AcceptedStartedAt);
            request = request with
            {
                InstalledGrokRulesReceipt = await store.WriteAsync(request.SessionId, rules, ct),
            };
        }

        // CARD-0497: rewrite a recognized npm Codex shim to node.exe + codex.js and apply the
        // launcher-aware budget before a session is registered, a host starts, or Herdr is contacted.
        step?.Invoke("launcherPolicy");
        request = ICodexRunnerBackend.ApplyWindowsLaunchPolicy(request, useHerdr);
        step?.Invoke("creationRecord");
        RecordCreationAttemptUnderGate(request.SessionId, request.AcceptedStartedAt);

        step?.Invoke("register");
        var session = new RunnerSession(request.SessionId, _settings, _events, _logger, _transcriptClaims, _processLiveness)
            { StopIntents = StopIntents, Reconnect = ReconnectPolicy(request.SessionId) };
        session.BindAcceptedGeneration(request.AcceptedStartedAt);
        session.RetainCheckout(request.Cwd);
        if (request.VerificationBinding is { } binding)
            session.SetCustody(_custody.Value, binding);
        session.GrokRulesReceipt = request.InstalledGrokRulesReceipt;
        if (!_sessions.TryAdd(request.SessionId, session))
        {
            // A session id can be relaunched once its process has exited (claude --resume reuses
            // the original id); only a live session blocks the id.
            if (_sessions.TryGetValue(request.SessionId, out var existing)
                && existing.HasExited)
            {
                // CARD-0050: the pipe name derives from the session id, so a relaunch races the
                // PREVIOUS host's teardown — its Shutdown ack is fire-and-forget (HandleExited),
                // and until that host exits it still owns a pipe server instance with the exact
                // name the new host will claim. Under load the new client's connect reached the
                // dying host, which correctly answered "alreadyLaunched: Session is Exited" and
                // failed the relaunch. The child is already exited here, so forcing the old host
                // out forfeits nothing a pty-host exists to protect.
                try { await existing.EnsureExitedHostGoneAsync(TimeSpan.FromSeconds(5), ct); }
                catch { await session.DisposeAsync(); throw; }
                if (!_sessions.TryUpdate(request.SessionId, session, existing))
                {
                    await session.DisposeAsync();
                    throw new InvalidOperationException($"Session '{request.SessionId}' changed during relaunch.");
                }
                await existing.DisposeAsync();
            }
            else
            {
                await session.DisposeAsync();
                throw new InvalidOperationException($"Session '{request.SessionId}' is already running.");
            }
        }

        Interlocked.Increment(ref _startCoreSessionRegistrations);

        try
        {
            // CARD-1778 D-2: seed trust in the runner's Claude config before either lane spawns.
            step?.Invoke("trust");
            ClaudeLaunchTrustSeed.Apply(
                request,
                ClaudeLaunchTrustSeed.ReadProcessEnvironment(),
                line => _logger.LogInformation("{ClaudeTrustSeed}", line));
            if (useHerdr)
            {
                // The Herdr lane: the Grok rules sidecar, the creation effect, the pane launch and
                // the pane-set change, in that order (IHerdrRunnerBackend.LaunchAsync).
                processMayExist?.Invoke();
                await _herdr.LaunchAsync(session, request, ct);
            }
            else
            {
                // CARD-1653 S2: the pipe name is chosen once. An owned directory that is not safe, or a
                // setting that names no directory, fails the launch here, before any host is spawned;
                // there is no /tmp fallback.
                step?.Invoke("prepareHost");
                string pipeName;
                try
                {
                    pipeName = PtyHostRendezvous.PipeNameFor(_settings, request, OperatingSystem.IsWindows());
                    if (pipeName != PtyHostProtocol.PipeNameFor(request.SessionId))
                        PtyHostSocketDirectory.EnsureSafe(_settings.ResolvedPtyHostSocketDir, PtyHostPeerPolicy.FileProbe);
                }
                catch (PtyHostSocketDirUnsafeException unsafeDir)
                {
                    _logger.LogWarning("{Code}: launch refused for session {SessionId}", unsafeDir.Code, request.SessionId);
                    throw;
                }
                if (request.InstalledGrokRulesReceipt is { } receipt)
                    new PtyHostManifest
                    {
                        SessionId = request.SessionId, GrokRulesReceipt = receipt, LaunchPending = true,
                        PipeName = pipeName, HostPid = 0,
                        HostStartTimeUtc = DateTime.MinValue, CreatedAtUtc = DateTime.UtcNow,
                        AcceptedStartedAt = request.AcceptedStartedAt,
                    }.SaveAtomic(PtyHostManifest.PathFor(_settings.PtyHostManifestDir, request.SessionId));
                await CreationEffectAsync(request.SessionId, "start");
                step?.Invoke("pwshCache");
                request = session.WithPwshCache(request);
                ct.ThrowIfCancellationRequested();
                processMayExist?.Invoke();
                await session.StartAsync(request, _launcher, BackendDecision.Requested, pipeName, step, ct);
            }

            step?.Invoke("publish");
            return session.ToDto();
        }
        catch (Exception ex)
        {
            step?.Invoke("cleanup");
            _sessions.TryRemove(request.SessionId, out _);
            if (request.VerificationBinding is { } failedBinding
                && ex is VerificationCustodyException { Code: "verification_custody_unsupported_backend" })
            {
                try { _custody.Value.RecordUnsupported(failedBinding); }
                catch (Exception storageError)
                {
                    _logger.LogWarning(storageError, "Unsupported custody outcome could not be persisted for {ExecutionId}", failedBinding.ExecutionId);
                }
            }
            // Kill then dispose — DisposeAsync is detach-not-kill (pty-host split). Same shape
            // as AgentSessionService.KillAndDisposeAsync (CARD-0056 D1, CARD-0086).
            session.TearDownFailedLaunch();
            session.ReleasePwshCache();
            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>CARD-0213: read-only pane snapshot. Nothing is written, typed, or renamed.</summary>
    public Task<HerdrPaneInspectDto> InspectHerdrPaneAsync(string paneId, CancellationToken ct) =>
        _herdr.InspectPaneAsync(paneId, ct);

    /// <summary>CARD-0213: bind a standing session to an operator pane Antiphon did not launch.</summary>
    public async Task<RunnerSessionDto> AttachHerdrAsync(HerdrAttachRequest request, CancellationToken ct)
    {
        // Read-only inspection precedes admission. The child rechecks this exact cwd under the
        // pane lock before any attached sidecar/metadata effect (C1032_FenceAttachOrders).
        string? checkout = null;
        if (WorkspaceUseGate is not null)
        {
            var inspected = await InspectHerdrPaneAsync(request.PaneId, ct);
            checkout = inspected.Foreground.SingleOrDefault(p => p.Pid == request.ExpectedChildPid)?.Cwd;
            if (checkout is null)
                throw new PhoneHomeAdmissionException("workspace_owner_unknown", "Attached workspace is unknown.", 409);
        }
        await using var workspace = WorkspaceUseGate is null ? null :
            await WorkspaceUseGate.AcquireUseAsync(checkout!, ct);
        var gate = _launchLocks.GetOrAdd(request.SessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            RequireOpenIdentityUnderGate(request.SessionId);
            if (HasCustodyLedger) _custody.Value.RequireUntrackedSession(request.SessionId);
            var result = await _herdr.AttachAsync(request, checkout, ct);
            if (checkout is not null) RetainWorkspaceOwner(checkout, request.SessionId);
            return result;
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// CARD-0384: read-only named-tab placement classification. Never creates furniture,
    /// refreshes tokens, writes files, or leaves a claim.
    /// </summary>
    public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(
        HerdrPlacementCheckRequest request, CancellationToken ct) =>
        _herdr.CheckPlacementAsync(request, ct);

    internal static bool TryResolveTranscriptTailer(string format, out TranscriptTailerKind tailer)
    {
        foreach (var candidate in Enum.GetValues<TranscriptTailerKind>())
        {
            if (string.Equals(FormatFor(candidate), format, StringComparison.OrdinalIgnoreCase))
            {
                tailer = candidate;
                return true;
            }
        }

        tailer = default;
        return false;
    }

    private static string FormatFor(TranscriptTailerKind tailer) => tailer switch
    {
        TranscriptTailerKind.Claude => TranscriptFormats.Claude,
        TranscriptTailerKind.Grok => TranscriptFormats.Grok,
        TranscriptTailerKind.Codex => TranscriptFormats.Codex,
        _ => throw new ArgumentOutOfRangeException(nameof(tailer), tailer, null),
    };

    public IReadOnlyList<RunnerSessionDto> List() =>
        _sessions.Values.Select(session => session.ToDto()).OrderBy(session => session.StartedAt).ToList();

    /// <summary>CARD-0710. Local <c>GET /capabilities</c>. Platform is this process, never a guess.</summary>
    public RunnerCapabilitiesDto DescribeCapabilities(
        RunnerBuildDto build, IReadOnlyList<string> sessionBackends, IReadOnlyList<string> features)
    {
        var decision = BackendDecision;
        var advertised = features.Contains(RunnerCapabilityFeatures.RequiredPlatformV1)
            ? features
            : features.Append(RunnerCapabilityFeatures.RequiredPlatformV1).ToArray();
        advertised = advertised.Contains(ICodexRunnerBackend.CliVersionCapability)
            ? advertised : advertised.Append(ICodexRunnerBackend.CliVersionCapability).ToArray();
        advertised = advertised.Contains(ProviderDialogObservation.Capability)
            ? advertised : advertised.Append(ProviderDialogObservation.Capability).ToArray();
        advertised = advertised.Where(f => f != RunnerCapabilityFeatures.CompletedCardWorkspaceV1).ToArray();
        if (SupportsCompletedCardWorkspace)
            advertised = [.. advertised, RunnerCapabilityFeatures.CompletedCardWorkspaceV1];
        var cli = _codex.CliSnapshot;
        return new RunnerCapabilitiesDto(
            decision.Backend.ToString(), decision.Requested, decision.Reason, decision.FellBack,
            SupportedTranscriptFormats, build, sessionBackends,
            Version: build.CommitSha ?? "unknown",
            Features: advertised,
            VerificationCustodyBackend: VerificationCustodyBackend,
            RunnerStoreId: RunnerStoreId,
            Platform: RunnerPlatformWire.FromOperatingSystem(),
            CodexCliVersion: cli?.CodexCliVersion,
            CodexCliVersionCheckedAtUtc: cli?.CodexCliVersionCheckedAtUtc,
            CodexCliVersionError: cli?.CodexCliVersionError,
            CodexCliLauncherFingerprint: cli?.CodexCliLauncherFingerprint,
            PtyBackendDeprecated: decision.Deprecated,
            PtyForwardsPasteMarkers: PtyBackendPolicy.ForwardsPasteMarkers(decision.Backend))
        {
            Herdr = Herdr.Observation,
        };
    }

    public IReadOnlyList<RunnerTaskConversation> GetTaskTranscriptRanges(Guid sessionId, Guid taskId) =>
        ReadTranscriptSidecar(sessionId)?.TaskConversations?.Where(row => row.TaskId == taskId && row.RangeId is not null)
            .Select(row => row with { TranscriptPath = null }).ToArray() ?? [];

    public async Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(
        Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct)
    {
        var gate = _launchLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            RunnerTranscriptRangePage? Read() => NativeTranscriptRanges.Read(ReadTranscriptSidecar(sessionId), request);
            if (!_sessions.TryGetValue(sessionId, out var session)) return Read();
            RunnerTranscriptRangePage? page = null;
            session.WithScreenLock(() =>
            {
                if (request.Seal) session.SealTaskRange(request);
                page = Read();
            });
            return page;
        }
        finally { gate.Release(); }
    }

    private TranscriptSidecar? ReadTranscriptSidecar(Guid sessionId) =>
        TranscriptSidecar.TryLoad(TranscriptSidecar.PathFor(_settings.SessionLogPath, sessionId));

    public RunnerSessionDto Get(Guid sessionId) => GetSession(sessionId).ToDto();

    /// <summary>
    /// CARD-0161: for herdr sessions, refresh LastSequence + AgentStatus via one pane.get before
    /// answering. CARD-0186 S3: stamps <see cref="RunnerSessionDto.HerdrVerifiedAtUtc"/> after a
    /// passing liveness verify. List() stays cheap (no herdr calls) and reports the last stamp.
    /// </summary>
    public async Task<RunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct)
    {
        var session = GetSession(sessionId);
        return await _herdr.ReadVerifiedAsync(session, ct);
    }

    public PtyRead<RunnerBufferDto> ReadBuffer(Guid sessionId, string? ifNoneMatch) =>
        GetSession(sessionId).ReadBuffer(ifNoneMatch);

    public RunnerBufferDto GetBuffer(Guid sessionId)
    {
        var read = ReadBuffer(sessionId, null);
        return read.Body ?? throw new InvalidOperationException("A buffer without a match key has a body.");
    }

    /// <summary>
    /// CARD-1365: the herdr snapshot read is async on every hop and bounded by
    /// <see cref="IHerdrRunnerBackend.PaneReadTimeout"/>; a pty-host snapshot stays the same in-memory read.
    /// </summary>
    public Task<PtyRead<RunnerSnapshotDto>> ReadSnapshotAsync(
        Guid sessionId, string? ifNoneMatch, CancellationToken ct, bool screenOnly = false) =>
        GetSession(sessionId).ReadSnapshotAsync(_labelClock, _herdr.PaneReadTimeout, ct, _terminalSeatEpoch, ifNoneMatch, screenOnly);

    public async Task<RunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct)
    {
        var read = await ReadSnapshotAsync(sessionId, null, ct);
        return read.Body ?? throw new InvalidOperationException("A snapshot without a match key has a body.");
    }

    public RunnerTranscriptDto GetTranscript(Guid sessionId) => GetSession(sessionId).GetTranscript();

    /// <summary>CARD-1764. See <see cref="TranscriptSince"/>.</summary>
    public RunnerTranscriptDto GetTranscript(Guid sessionId, long since, string? stream) =>
        GetSession(sessionId).GetTranscript(since, stream);

    public RunnerTranscriptDto GetTranscript(Guid sessionId, long since, string? stream, bool paged) =>
        GetSession(sessionId).GetTranscript(since, stream, paged);

    internal RunnerTranscriptDto GetPhoneHomeTranscript(Guid sessionId, long since, string? stream, bool paged) =>
        GetSession(sessionId).GetTranscript(since, stream, paged, phoneHome: true);

    /// <summary>
    /// The runner's working/idle judgement for a session — <see cref="TranscriptWorkingState.Classify"/>
    /// over <see cref="GetTranscript"/>'s entries, without copying them (CARD-1624).
    /// </summary>
    internal TranscriptWorkingState.WorkingVerdict GetWorkingVerdict(Guid sessionId) => GetSession(sessionId).GetWorkingVerdict();

    public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) =>
        SendTaskInputAsync(sessionId, new RunnerInputRequest(input), ct);

    public async Task SendTaskInputAsync(Guid sessionId, RunnerInputRequest request, CancellationToken ct)
    {
        var input = request.Input;
        if (string.IsNullOrEmpty(input)) return;
        var gate = _launchLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var session = GetSession(sessionId);
            var authorization = await WriteInputUnderGateAsync(session, input, ct,
                request.TaskLaunch is { } task ? () => session.RecordTaskHandoff(task) : null);
            if (authorization != InputAuthorization.Allowed) throw new InputRefusedException(authorization);
        }
        finally { gate.Release(); }
    }

    public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return GetSession(sessionId).ClearLiveBufferAsync(ct);
    }

    public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct)
    {
        if (cols <= 0 || rows <= 0)
            throw new ArgumentException("Terminal size must be positive.");

        return GetSession(sessionId).ResizeAsync(cols, rows, ct);
    }

    /// <param name="exitReasonOverride">When set, replaces the host's KilledByRequest exit reason
    /// so the server can distinguish WHY the runner killed the session (e.g. the CPU spin
    /// watchdog's <c>CpuSpinKilled</c>). A natural exit that wins the race keeps its own reason.</param>
    public Task<RunnerSessionDto> KillAsync(
        Guid sessionId, TimeSpan timeout, CancellationToken ct, string? exitReasonOverride = null) =>
        KillAsync(GetSession(sessionId), timeout, ct, exitReasonOverride);

    private async Task<RunnerSessionDto> KillAsync(
        RunnerSession session, TimeSpan timeout, CancellationToken ct, string? exitReasonOverride = null)
    {
        var sessionId = session.SessionId;
        if (session.PendingAdoption is null)
        {
            await session.KillAsync(timeout, ct, exitReasonOverride);
            return session.ToDto();
        }

        // Retry can replace the held object with the attached one while stop waits.
        var gate = _launchLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var current = GetSession(sessionId);
            if (current != session && !SessionGeneration.Equal(current.AcceptedStartedAt, session.AcceptedStartedAt))
                throw new InvalidOperationException($"Session '{sessionId}' changed while waiting to stop.");
            await StopUnderGateAsync(current, timeout, ct, exitReasonOverride: exitReasonOverride);
            return current.ToDto();
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// CARD-2780: ends the commands of a session that wait for its host, and refuses new ones until the
    /// result is disposed. They hold the gates that the stop itself needs. Null when no such session is here.
    /// </summary>
    public IDisposable? BeginStop(Guid sessionId, DateTime? generation = null) =>
        _sessions.TryGetValue(sessionId, out var session)
        && (generation is null || SessionGeneration.Equal(session.AcceptedStartedAt, generation))
            ? session.BeginStop() : null;

    public async Task<RunnerKillGenerationResult> KillGenerationAsync(
        Guid sessionId, DateTime expectedAcceptedStartedAt, TimeSpan timeout, CancellationToken ct,
        bool refuseWhenBusy = false, bool detachLegacyAttachment = false)
    {
        using var stop = BeginStop(sessionId, expectedAcceptedStartedAt);
        // CARD-2786: a kill of another generation ends no input, so it could wait for the gate without limit.
        // Under the runner's lock no launch can replace the session meanwhile, so the answer is known now.
        if (refuseWhenBusy && _sessions.TryGetValue(sessionId, out var other)
            && !SessionGeneration.Equal(other.AcceptedStartedAt, expectedAcceptedStartedAt))
            return new RunnerKillGenerationResult(
                sessionId, false, KillGenerationOutcomes.Mismatch, other.AcceptedStartedAt, other.ToDto().ExitReason);
        var gate = _launchLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!_sessions.TryGetValue(sessionId, out var session))
                return new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null);

            // Only the captured attached-origin object detaches without closing a pane.
            // Keep the decision and action under the launch gate, including after sidecar adoption.
            if (detachLegacyAttachment && session.AcceptedStartedAt is null
                && session.HerdrOrigin == HerdrPaneOrigins.Attached)
            {
                if (!session.HasExited)
                    await session.KillAsync(timeout, ct);
                return new RunnerKillGenerationResult(sessionId, false,
                    session.HasExited ? KillGenerationOutcomes.LegacyAttachmentDetached : KillGenerationOutcomes.ExitUnconfirmed,
                    ExitReason: session.ToDto().ExitReason);
            }

            if (!SessionGeneration.Equal(session.AcceptedStartedAt, expectedAcceptedStartedAt))
            {
                return new RunnerKillGenerationResult(
                    sessionId, false, KillGenerationOutcomes.Mismatch, session.AcceptedStartedAt, session.ToDto().ExitReason);
            }

            if (session.HasExited)
            {
                return new RunnerKillGenerationResult(
                    sessionId, false, KillGenerationOutcomes.AlreadyExited, session.AcceptedStartedAt, session.ToDto().ExitReason);
            }

            await StopUnderGateAsync(session, timeout, ct);
            // The bounded exit wait can finish while the child still owns its seat.
            if (!session.HasExited)
                return new RunnerKillGenerationResult(
                    sessionId, false, KillGenerationOutcomes.ExitUnconfirmed, session.AcceptedStartedAt,
                    Message: session.ToDto().PendingMessage);
            return new RunnerKillGenerationResult(
                sessionId, true, KillGenerationOutcomes.Killed, session.AcceptedStartedAt, session.ToDto().ExitReason);
        }
        finally { gate.Release(); }
    }

    public async Task<CompactionContinuationStopResult> StopCompactionContinuationAsync(
        Guid sessionId, CompactionContinuationStopRequest request, TimeSpan timeout, CancellationToken ct,
        bool refuseWhenBusy = false)
    {
        var gate = _launchLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        if (!await EnterSessionAsync(gate, refuseWhenBusy, ct))
            return new CompactionContinuationStopResult(sessionId, request.AttemptId, false, CompactionStopOutcomes.Busy);
        try
        {
            if (_compactionStops.TryGetValue(request.AttemptId, out var prior))
                return prior with { Outcome = prior.ConfirmsExit ? CompactionStopOutcomes.Duplicate : prior.Outcome };

            if (!_sessions.TryGetValue(sessionId, out var session))
                return new CompactionContinuationStopResult(sessionId, request.AttemptId, false, CompactionStopOutcomes.Missing, null);

            if (!SessionGeneration.Equal(session.AcceptedStartedAt, request.ExpectedAcceptedStartedAt))
            {
                return new CompactionContinuationStopResult(
                    sessionId, request.AttemptId, false, CompactionStopOutcomes.Mismatch, session.AcceptedStartedAt);
            }

            if (CompactionStopBeforeFinalCheck is { } beforeFinal)
                await beforeFinal(sessionId);

            var observed = await session.ObserveCompactionAsync(ct);
            if (!ObservationMatches(request, observed))
            {
                return new CompactionContinuationStopResult(
                    sessionId, request.AttemptId, false, CompactionStopOutcomes.Refused, session.AcceptedStartedAt);
            }

            if (CompactionStopBeforeSignal is { } beforeSignal)
                await beforeSignal(sessionId);

            if (!SessionGeneration.Equal(session.AcceptedStartedAt, request.ExpectedAcceptedStartedAt) || session.HasExited)
            {
                return new CompactionContinuationStopResult(
                    sessionId, request.AttemptId, false,
                    session.HasExited ? CompactionStopOutcomes.Refused : CompactionStopOutcomes.Mismatch,
                    session.AcceptedStartedAt);
            }

            var again = await session.ObserveCompactionAsync(ct);
            if (!ObservationMatches(request, again))
            {
                return new CompactionContinuationStopResult(
                    sessionId, request.AttemptId, false, CompactionStopOutcomes.Refused, session.AcceptedStartedAt);
            }

            CompactionStopSignals.Add((sessionId, request.AttemptId));
            session.StopIntents = StopIntents;
            await session.KillAsync(timeout, ct);
            var confirmed = session.HasExited;
            var result = new CompactionContinuationStopResult(
                sessionId, request.AttemptId, confirmed,
                confirmed ? CompactionStopOutcomes.Exited : CompactionStopOutcomes.Refused,
                session.AcceptedStartedAt);
            _compactionStops[request.AttemptId] = result;
            return result;
        }
        finally { gate.Release(); }
    }

    private static bool ObservationMatches(CompactionContinuationStopRequest request, CompactionTailObservation observed) =>
        observed.IsSuccessful
        && string.Equals(observed.BindingIdentity, request.BindingIdentity, StringComparison.Ordinal)
        && observed.TranscriptRevision == request.TranscriptRevision
        && observed.OutputRevision == request.OutputRevision
        && string.Equals(observed.NativeBoundaryId, request.NativeBoundaryIdentity, StringComparison.Ordinal)
        && string.Equals(observed.NativeContinuationId, request.NativeContinuationIdentity, StringComparison.Ordinal);

    internal Task<CompactionTailObservation> ObserveCompactionAsync(Guid sessionId, CancellationToken ct)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
            return Task.FromResult(CompactionTailObservation.Unbound());
        return session.ObserveCompactionAsync(ct);
    }

    internal ITranscriptTailer? TailerFor(Guid sessionId) =>
        _sessions.TryGetValue(sessionId, out var session) ? session.Tailer : null;

    internal void DetachTerminalTailerForTest(Guid sessionId) => GetSession(sessionId).DetachTailerForTest();

    internal TerminalSeatProof? TerminalSeatProofFor(Guid sessionId) =>
        _terminalSeatQualifications.TryGetValue(sessionId, out var qualification) ? qualification.Proof : null;

    internal Func<Guid, Task>? TerminalReleaseBeforeFinalCheck { get; set; }
    internal Func<Guid, Task>? TerminalReleaseBeforeSignal { get; set; }
    internal Func<Guid, Task>? TerminalParkBeforeVerification { get; set; }

    internal async Task<WorkspaceRepositoryIdentityResult> ReadWorkspaceRepositoryIdentityAsync(
        WorkspaceRepositoryIdentityRequest request, CancellationToken ct)
    {
        if (_workspacePark is null || request.Version != 1)
            return new(WorkspaceRepositoryIdentityOutcome.Held, "identity_unsupported");
        var gate = _launchLocks.GetOrAdd(request.SessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!_sessions.TryGetValue(request.SessionId, out var session))
                return new(WorkspaceRepositoryIdentityOutcome.Held, "identity_session_unknown");
            bool Matches() => request.ExpectedRunnerStoreId == RunnerStoreId
                && SessionGeneration.Equal(session.AcceptedStartedAt, request.ExpectedAcceptedStartedAt);
            if (!Matches()) return new(WorkspaceRepositoryIdentityOutcome.Held, "identity_generation_changed");
            var result = await _workspacePark.ReadIdentityAsync(request, session.CheckoutPath, ct);
            if (!_sessions.TryGetValue(request.SessionId, out var current) || !ReferenceEquals(current, session) || !Matches())
                return new(WorkspaceRepositoryIdentityOutcome.Held, "identity_generation_changed");
            return result;
        }
        finally { gate.Release(); }
    }

    // Publication and input share the generation gate. Preparing evidence never signals a
    // child; a later release must revalidate both this source and its fresh idle proof.
    internal async Task<WorkspaceParkResult> ParkWorkspaceAsync(
        WorkspaceParkCommand request, CancellationToken ct, bool refuseWhenBusy = false)
    {
        if (_workspacePark is null || request.Version != 1)
            return new(WorkspaceParkOutcome.Held, "park_unsupported");
        if ((request.Prepare is null) == (request.Verify is null))
            return new(WorkspaceParkOutcome.Held, "park_invalid_binding");
        var source = request.Prepare ?? request.Verify!.Request;
        if (source?.Binding is null) return new(WorkspaceParkOutcome.Held, "park_invalid_binding");
        var gate = _launchLocks.GetOrAdd(request.SessionId, _ => new SemaphoreSlim(1, 1));
        if (!await EnterSessionAsync(gate, refuseWhenBusy, ct))
            return new(WorkspaceParkOutcome.Held, "park_session_busy");
        try
        {
            if (!_sessions.TryGetValue(request.SessionId, out var session)
                || !ParkGenerationMatches(request.SessionId, source.Binding, session))
                return new(WorkspaceParkOutcome.Held, "park_generation_changed");
            if (session.TerminalReleaseInProgress || session.VerificationBinding is not null
                || session.TerminalReleaseCustodyHold is not null)
                return new(WorkspaceParkOutcome.Held, "park_custody_unknown");
            var result = request.Verify is { } receipt
                ? await _workspacePark.VerifyAsync(receipt, ct)
                : await _workspacePark.PrepareAsync(source, ct);
            if (!_sessions.TryGetValue(request.SessionId, out var current) || !ReferenceEquals(session, current)
                || !ParkGenerationMatches(request.SessionId, source.Binding, session))
                return new(WorkspaceParkOutcome.Held, "park_generation_changed");
            return result;
        }
        finally { gate.Release(); }
    }

    private bool ParkGenerationMatches(Guid sessionId, WorkspaceParkBinding binding, RunnerSession session) =>
        binding.SessionId == sessionId && binding.RunnerStoreId == RunnerStoreId
        && SessionGeneration.Equal(session.AcceptedStartedAt, binding.AcceptedStartedAt);

    internal bool TerminalGenerationMatches(RunnerSession? session, TerminalSeatObservationRequest expected) =>
        expected.ExpectedRunnerStoreId == RunnerStoreId
        && (session is null || SessionGeneration.Equal(session.AcceptedStartedAt, expected.ExpectedAcceptedStartedAt));

    // The production replay decision is observable separately from the independent
    // release-in-progress custody fence, which must also keep a failed kill from retrying.
    internal TerminalSeatReleaseResult? PriorTerminalRelease(
        Guid sessionId, TerminalSeatReleaseRequest request, RunnerSession? session)
    {
        if (!_terminalReleases.TryGetValue((sessionId, request.ActionId), out var prior)) return null;
        if (prior.Request.Observation.ExpectedRunnerStoreId != request.Observation.ExpectedRunnerStoreId
            || !SessionGeneration.Equal(prior.Request.Observation.ExpectedAcceptedStartedAt, request.Observation.ExpectedAcceptedStartedAt)
            || (session is not null && !ReferenceEquals(prior.Session, session)))
            return new(sessionId, request.ActionId, TerminalSeatReleaseOutcome.GenerationMismatch, session?.AcceptedStartedAt);
        return prior.Request == request ? prior.Result
            : new(sessionId, request.ActionId, TerminalSeatReleaseOutcome.StaleObservation, session?.AcceptedStartedAt);
    }

    private async Task<bool> VerifyTerminalParkPublicationAsync(
        Guid sessionId, TerminalSeatReleaseRequest request, RunnerSession? session, CancellationToken ct)
    {
        if (request.Publication is not { } source) return true;
        if (TerminalParkBeforeVerification is { } beforeVerification) await beforeVerification(sessionId);
        if (!source.HasConsistentSourceMode || request.ParkVersion == 1
            && source.SourceMode != WorkspaceParkSourceMode.Published) return false;
        var checkout = session?.CheckoutPath;
        if (request.ParkVersion == 2 && session is null)
            checkout = ReadReleasedCheckout(sessionId, request.Observation);
        if (request.ParkVersion == 2 && !RunnerWorkspaceParkService.IsSessionCheckout(source.Request.Path, checkout))
            return false;
        var verified = _workspacePark is not null
            ? await _workspacePark.VerifyAsync(source, ct)
            : await LocalWorkspaceVerifier!.VerifySessionCheckoutAsync(source, checkout, ct);
        return verified.Outcome == WorkspaceParkOutcome.Published;
    }

    // Kept alongside release history, never inside the checkout. An absent-session recheck
    // can only use a checkout previously retained by this runner for this exact generation.
    private sealed record ReleasedCheckout(Guid RunnerStoreId, Guid SessionId, DateTime AcceptedStartedAt, string Path);
    private string ReleasedCheckoutPath(Guid sessionId) =>
        Path.Combine(_settings.SessionLogPath, "released-checkouts", sessionId.ToString("N") + ".json");
    private void RetainReleasedCheckout(RunnerSession session)
    {
        if (session.CheckoutPath is not { } path || session.AcceptedStartedAt is not { } generation) return;
        var file = ReleasedCheckoutPath(session.SessionId);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(new ReleasedCheckout(RunnerStoreId, session.SessionId, generation, path)));
        File.Move(file + ".tmp", file, overwrite: true);
    }
    private string? ReadReleasedCheckout(Guid sessionId, TerminalSeatObservationRequest expected)
    {
        try
        {
            var retained = JsonSerializer.Deserialize<ReleasedCheckout>(File.ReadAllText(ReleasedCheckoutPath(sessionId)));
            return retained is not null && retained.SessionId == sessionId && retained.RunnerStoreId == RunnerStoreId
                && SessionGeneration.Equal(retained.AcceptedStartedAt, expected.ExpectedAcceptedStartedAt) ? retained.Path : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    // Dormant until S2c exposes the wire protocol. Both input entry points share this gate.
    // Never call either public lock-taking release/observation method from inside this gate.
    internal async Task<TerminalSeatReleaseResult> ReleaseTerminalSeatAsync(
        Guid sessionId, TerminalSeatReleaseRequest request, TimeSpan timeout, CancellationToken ct,
        bool refuseWhenBusy = false)
    {
        var gate = _launchLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        if (!await EnterSessionAsync(gate, refuseWhenBusy, ct))
        {
            // The server repeats a release only for its own generation and only with a new token.
            if (_terminalSeatQualifications.TryGetValue(sessionId, out var spent)) spent.Spend();
            return new(sessionId, request.ActionId, TerminalSeatReleaseOutcome.PendingDelivery,
                _sessions.TryGetValue(sessionId, out var busy) ? busy.AcceptedStartedAt : null);
        }
        RunnerSession? session = null;
        TerminalSeatReleaseResult Result(TerminalSeatReleaseOutcome outcome) =>
            new(sessionId, request.ActionId, outcome, session?.AcceptedStartedAt);
        TerminalSeatReleaseResult Refuse(TerminalSeatReleaseOutcome outcome)
        {
            if (_terminalSeatQualifications.TryGetValue(sessionId, out var qualification)) qualification.Discard();
            return Result(outcome);
        }
        try
        {
            _sessions.TryGetValue(sessionId, out session);
            var expected = request.Observation;
            if (request.ParkVersion is not (1 or 2)
                || request.ParkVersion == 1 && request.Publication is not null && _workspacePark is null
                || request.ParkVersion == 2 && (request.Publication is null || !SupportsWorkspaceSourceModes))
                return Refuse(TerminalSeatReleaseOutcome.Unsupported);
            if (!TerminalGenerationMatches(session, expected))
                return Refuse(TerminalSeatReleaseOutcome.GenerationMismatch);
            if (request.ActionId == Guid.Empty)
                return Refuse(TerminalSeatReleaseOutcome.StaleObservation);
            var key = (sessionId, request.ActionId);
            if (PriorTerminalRelease(sessionId, request, session) is { } prior)
            {
                return prior.Outcome is TerminalSeatReleaseOutcome.GenerationMismatch or TerminalSeatReleaseOutcome.StaleObservation
                    ? Refuse(prior.Outcome) : prior;
            }

            if (request.Publication is { } publication
                && (publication.Request?.Binding is not { } binding || binding.ActionId != request.ActionId
                    || binding.SessionId != sessionId || binding.RunnerStoreId != expected.ExpectedRunnerStoreId
                    || !SessionGeneration.Equal(binding.AcceptedStartedAt, expected.ExpectedAcceptedStartedAt)))
                return Refuse(TerminalSeatReleaseOutcome.StaleObservation);

            if (session is null)
            {
                // A not-yet-adopted durable seat is not authoritative absence.
                bool HasDurableSeat() => File.Exists(PtyHostManifest.PathFor(_settings.PtyHostManifestDir, sessionId))
                    || _herdr.HasDurableSidecar(sessionId);
                if (HasDurableSeat()) return Refuse(TerminalSeatReleaseOutcome.Unknown);
                if (!await VerifyTerminalParkPublicationAsync(sessionId, request, session, ct))
                    return Refuse(TerminalSeatReleaseOutcome.StaleObservation);
                // Source inspection awaits Git/network while the input/generation gate is
                // reserved. Recheck both custody sources before a fresh confirmation.
                if (_sessions.ContainsKey(sessionId)) return Refuse(TerminalSeatReleaseOutcome.GenerationMismatch);
                if (HasDurableSeat()) return Refuse(TerminalSeatReleaseOutcome.Unknown);
                ct.ThrowIfCancellationRequested();
                return Refuse(TerminalSeatReleaseOutcome.AlreadyAbsent);
            }
            if (session.VerificationBinding is not null)
                return Refuse(TerminalSeatReleaseOutcome.Owned);
            if (session.TerminalReleaseInProgress)
                return Refuse(TerminalSeatReleaseOutcome.Unresolved);

            var wasExited = session.HasExited;
            if (!wasExited)
            {
                if (session.TerminalReleaseCustodyHold is { } hold) return Refuse(hold);
                if (!TryResolveTerminalSeatRequest(session, expected, out var canonical, out var captureId))
                    return Refuse(TerminalSeatReleaseOutcome.Unknown);
                if (TerminalSeatProofFor(sessionId) is not { } proof)
                    return Refuse(TerminalSeatReleaseOutcome.StaleObservation);
                if (TerminalReleaseBeforeFinalCheck is { } beforeFinal) await beforeFinal(sessionId);
                if (session.Tailer is not { } tailer) return Refuse(TerminalSeatReleaseOutcome.Unknown);
                var transcript = await tailer.ObserveTerminalSeatAsync(ct);
                var refusal = TerminalSeatQualification.AuthorizeRelease(proof, _terminalSeatEpoch, session,
                    request with { Observation = canonical }, transcript, session.BackendInput.Count,
                    session.LastSequence, _labelClock, captureId);
                if (refusal is { } outcome) return Refuse(outcome);
                var tailRevision = tailer.Snapshot().LastSequence;

                if (request.Publication is not null)
                {
                    if (!await VerifyTerminalParkPublicationAsync(sessionId, request, session, ct))
                        return Refuse(TerminalSeatReleaseOutcome.StaleObservation);
                    // Git/network awaited above. Repeat the native read before the last
                    // synchronous input/output/generation fences and signal.
                    transcript = await tailer.ObserveTerminalSeatAsync(ct);
                    refusal = TerminalSeatQualification.AuthorizeRelease(proof, _terminalSeatEpoch, session,
                        request with { Observation = canonical }, transcript, session.BackendInput.Count,
                        session.LastSequence, _labelClock, captureId);
                    if (refusal is { } sourceOutcome) return Refuse(sourceOutcome);
                }
                if (TerminalReleaseBeforeSignal is { } beforeSignal) await beforeSignal(sessionId);
                if (!_sessions.TryGetValue(sessionId, out var current) || !ReferenceEquals(current, session)
                    || !SessionGeneration.Equal(session.AcceptedStartedAt, expected.ExpectedAcceptedStartedAt))
                    return Refuse(TerminalSeatReleaseOutcome.GenerationMismatch);
                if (session.TerminalReleaseCustodyHold is { } finalHold) return Refuse(finalHold);
                if (!ReferenceEquals(tailer, session.Tailer)
                    || tailRevision != tailer.Snapshot().LastSequence
                    || proof.InputRevision != session.BackendInput.Count || proof.OutputRevision != session.LastSequence
                    || !TryResolveTerminalSeatRequest(session, expected, out var finalRequest, out var finalCaptureId)
                    || finalRequest != canonical || finalCaptureId != captureId)
                    return Refuse(TerminalSeatReleaseOutcome.StaleObservation);
                // No await remains between these revision fences and entry to the signal helper.
                // Independent file writers cannot be transactionally locked by the runner.
            }
            else
            {
                // Physical exit alone does not prove that the retained checkout still
                // matches the publication receipt. Refuse before forgetting its metadata.
                if (!await VerifyTerminalParkPublicationAsync(sessionId, request, session, ct))
                    return Refuse(TerminalSeatReleaseOutcome.StaleObservation);
                if (!_sessions.TryGetValue(sessionId, out var current) || !ReferenceEquals(current, session)
                    || !SessionGeneration.Equal(session.AcceptedStartedAt, expected.ExpectedAcceptedStartedAt))
                    return Refuse(TerminalSeatReleaseOutcome.GenerationMismatch);
                if (!session.HasExited) return Refuse(TerminalSeatReleaseOutcome.Unknown);
                if (session.VerificationBinding is not null) return Refuse(TerminalSeatReleaseOutcome.Owned);
            }

            ct.ThrowIfCancellationRequested();
            session.TerminalReleaseInProgress = true;
            // Persist the ambiguous outcome in this process before any signal; duplicate requests
            // cannot turn a failed/canceled kill into another attempt. Restart requires requalification.
            var result = Result(TerminalSeatReleaseOutcome.Unresolved);
            _terminalReleases[key] = new(request, session, result);
            try
            {
                await ReleaseSlotUnderGateAsync(sessionId, session, "terminal-seat-release:" + request.ActionId.ToString("N"), timeout, ct);
                result = Result(wasExited ? TerminalSeatReleaseOutcome.AlreadyExited : TerminalSeatReleaseOutcome.Released);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Conditional slot release remains unresolved for {SessionId}", sessionId);
            }
            _terminalReleases[key] = new(request, session, result);
            _terminalSeatQualifications.TryRemove(sessionId, out _);
            return result;
        }
        catch (OperationCanceledException)
        {
            return Refuse(TerminalSeatReleaseOutcome.Unresolved);
        }
        finally { gate.Release(); }
    }

    /// <summary>CARD-0667 S1b: unused read-only qualification boundary; no release caller.</summary>
    internal Task<TerminalSeatObservation> ObserveTerminalSeatAsync(
        Guid sessionId, TerminalSeatObservationRequest request, CancellationToken ct) =>
        InspectTerminalSeatAsync(sessionId, request, null, ct);

    /// <summary>Freshly inspect an opaque token; success is still not permission to signal.</summary>
    internal Task<TerminalSeatObservation> AuthorizeTerminalSeatTokenAsync(
        Guid sessionId, TerminalSeatObservationRequest request, string token, CancellationToken ct) =>
        InspectTerminalSeatAsync(sessionId, request, token, ct);

    // Called only under the launch gate. Capture is volatile and bound to this runtime,
    // session object and accepted generation; caller-supplied evidence cannot repair it.
    private bool TryResolveTerminalSeatRequest(RunnerSession session, TerminalSeatObservationRequest request,
        out TerminalSeatObservationRequest canonical, out Guid? captureId)
    {
        canonical = request;
        captureId = null;
        if (!request.UseCapturedDeliveryEvidence) return true;
        var evidence = session.DeliveryEvidence;
        if (evidence.State != TerminalSeatDeliveryState.Submitted || evidence.Submitted is not { } capture
            || capture.RuntimeEpoch != _terminalSeatEpoch || capture.RunnerStoreId != RunnerStoreId
            || capture.RunnerStoreId != request.ExpectedRunnerStoreId
            || !ReferenceEquals(capture.Session, session) || capture.SessionId != session.SessionId
            || !SessionGeneration.Equal(capture.AcceptedStartedAt, session.AcceptedStartedAt)
            || !SessionGeneration.Equal(capture.AcceptedStartedAt, request.ExpectedAcceptedStartedAt)
            || string.IsNullOrEmpty(capture.BindingIdentity) || capture.PromptFloorRevision < 0)
            return false;
        canonical = request with
        {
            PromptBindingIdentity = capture.BindingIdentity,
            PromptFloorRevision = capture.PromptFloorRevision
        };
        captureId = capture.CaptureId;
        return true;
    }

    private async Task<TerminalSeatObservation> InspectTerminalSeatAsync(
        Guid sessionId, TerminalSeatObservationRequest request, string? token, CancellationToken ct)
    {
        var gate = _launchLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        var qualification = _terminalSeatQualifications.GetOrAdd(sessionId, _ => new());
        TerminalSeatObservation Refuse(TerminalSeatQualificationStatus status)
        {
            qualification.Discard();
            return new(status, new(TerminalTranscriptReadStatus.Unavailable, TerminalTranscriptVerdict.Unknown));
        }
        try
        {
            if (!_sessions.TryGetValue(sessionId, out var session))
                return Refuse(TerminalSeatQualificationStatus.Missing);
            if (request.ExpectedRunnerStoreId != RunnerStoreId
                || !SessionGeneration.Equal(session.AcceptedStartedAt, request.ExpectedAcceptedStartedAt))
                return Refuse(TerminalSeatQualificationStatus.GenerationMismatch);
            if (session.HasExited || session.IsPendingHerdr || session.VerificationBinding is not null
                || session.Tailer is not { } tailer)
                return Refuse(TerminalSeatQualificationStatus.Unknown);
            if (!TryResolveTerminalSeatRequest(session, request, out var canonical, out var captureId))
                return Refuse(TerminalSeatQualificationStatus.Unknown);

            // Both public input routes share this gate; completed writes invalidate evidence,
            // and failed/unsubmitted writes retain their separate custody veto at release.
            var input = session.BackendInput.Count;
            var output = session.LastSequence;
            var transcript = await tailer.ObserveTerminalSeatAsync(ct);
            if (!_sessions.TryGetValue(sessionId, out var current) || !ReferenceEquals(session, current)
                || !ReferenceEquals(tailer, session.Tailer) || session.HasExited
                || !SessionGeneration.Equal(session.AcceptedStartedAt, request.ExpectedAcceptedStartedAt)
                || input != session.BackendInput.Count || output != session.LastSequence
                || !TryResolveTerminalSeatRequest(session, request, out var currentRequest, out var currentCaptureId)
                || currentRequest != canonical || currentCaptureId != captureId)
                return Refuse(TerminalSeatQualificationStatus.StaleObservation);

            var observed = qualification.Observe(_terminalSeatEpoch, session, canonical, transcript, input, output, _labelClock, captureId);
            return token is not null && (observed.Status != TerminalSeatQualificationStatus.Qualified
                    || !string.Equals(token, observed.Token, StringComparison.Ordinal))
                ? observed with { Status = TerminalSeatQualificationStatus.StaleObservation, Token = null }
                : observed;
        }
        catch
        {
            qualification.Discard();
            throw;
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// CARD-0514 D-8: write only if this object still matches the accepted generation and
    /// expected output sequence. Lookup, check and write share the launch gate.
    /// </summary>
    public async Task<RunnerConditionalInputResult> SendConditionalInputAsync(
        Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(request.Input))
            return new RunnerConditionalInputResult(sessionId, ConditionalInputOutcomes.Written, null, null);

        var gate = _launchLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!_sessions.TryGetValue(sessionId, out var session))
                return new RunnerConditionalInputResult(sessionId, ConditionalInputOutcomes.Missing, null, null);

            if (!SessionGeneration.Equal(session.AcceptedStartedAt, request.ExpectedAcceptedStartedAt))
            {
                return new RunnerConditionalInputResult(
                    sessionId, ConditionalInputOutcomes.GenerationMismatch, session.AcceptedStartedAt, session.LastSequence);
            }

            if (session.HasExited)
            {
                return new RunnerConditionalInputResult(
                    sessionId, ConditionalInputOutcomes.Exited, session.AcceptedStartedAt, session.LastSequence);
            }

            if (session.LastSequence != request.ExpectedLastSequence)
            {
                return new RunnerConditionalInputResult(
                    sessionId, ConditionalInputOutcomes.StaleObservation, session.AcceptedStartedAt, session.LastSequence);
            }

            if (ConditionalInputBeforeWrite is { } beforeWrite)
                await beforeWrite(sessionId, request);

            if (!SessionGeneration.Equal(session.AcceptedStartedAt, request.ExpectedAcceptedStartedAt)
                || session.HasExited
                || session.LastSequence != request.ExpectedLastSequence)
            {
                var outcome = session.HasExited
                    ? ConditionalInputOutcomes.Exited
                    : !SessionGeneration.Equal(session.AcceptedStartedAt, request.ExpectedAcceptedStartedAt)
                        ? ConditionalInputOutcomes.GenerationMismatch
                        : ConditionalInputOutcomes.StaleObservation;
                return new RunnerConditionalInputResult(
                    sessionId, outcome, session.AcceptedStartedAt, session.LastSequence);
            }

            void Fence()
            {
                // Called under the session screen monitor at the last boundary before I/O.
                // The launch gate alone does not freeze output, readiness or transcript reads.
                string? refusal = !_sessions.TryGetValue(sessionId, out var current)
                    || !ReferenceEquals(session, current) ? ConditionalInputOutcomes.StaleObservation
                    : !SessionGeneration.Equal(session.AcceptedStartedAt, request.ExpectedAcceptedStartedAt)
                        ? ConditionalInputOutcomes.GenerationMismatch
                    : session.HasExited ? ConditionalInputOutcomes.Exited
                    : session.TerminalReleaseInProgress ? ReleaseInProgressInputOutcome
                    : session.LastSequence != request.ExpectedLastSequence ? ConditionalInputOutcomes.StaleObservation
                    : request.RequireClaudeDialogClear ? session.CheckDialogInput(request, _terminalSeatEpoch) : null;
                if (refusal is not null) throw new DialogInputRefusedException(refusal);
            }
            InputAuthorization authorization;
            try
            {
                session.WithScreenLock(Fence);
                authorization = await WriteInputUnderGateAsync(session, request.Input, ct, () =>
                {
                    Fence();
                    if (request.TaskLaunch is { } task) session.RecordTaskHandoff(task);
                });
            }
            catch (Exception ex) when (!session.HasPane && IHerdrRunnerBackend.IsUnavailable(ex))
            {
                // Only RefuseInput says this of a session without a pane. As an error it would reach the server
                // as "possibly written"; on this outcome it defers the input and keeps a body already typed.
                return new(sessionId, ConditionalInputOutcomes.ObservationUnknown, session.AcceptedStartedAt, session.LastSequence);
            }
            catch (DialogInputRefusedException refusal)
            {
                return new(sessionId, refusal.Outcome, session.AcceptedStartedAt, session.LastSequence);
            }
            catch (StopRefusedInputException)
            {
                // Certainly not written. As an error it would reach the server as "possibly written".
                return new(sessionId, ReleaseInProgressInputOutcome, session.AcceptedStartedAt, session.LastSequence);
            }
            return new RunnerConditionalInputResult(
                sessionId, authorization switch
                {
                    InputAuthorization.ReleaseInProgress => ReleaseInProgressInputOutcome,
                    InputAuthorization.Exited => ConditionalInputOutcomes.Exited,
                    _ => ConditionalInputOutcomes.Written
                }, session.AcceptedStartedAt, session.LastSequence);
        }
        finally { gate.Release(); }
    }

    private sealed class DialogInputRefusedException(string outcome) : InvalidOperationException(outcome)
    {
        public string Outcome { get; } = outcome;
    }

    /// <summary>Explicit expiry by an artifact owner; never called by kill, retirement, or worktree cleanup.</summary>
    public async Task ExpireRulesArtifactAsync(Guid sessionId, CancellationToken ct)
    {
        var gate = _launchLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var session = GetSession(sessionId);
            if (!session.HasExited) throw new InvalidOperationException("A live session's rules cannot expire.");
            new GrokRulesFileStore(_settings.SessionLogPath, _settings.GrokRules).Expire(sessionId);
            session.GrokRulesReceipt = null;
        }
        finally { gate.Release(); }
    }

    public ChannelReader<RunnerServerSentEvent> Subscribe(CancellationToken ct) => _events.Subscribe(ct);

    public ChannelReader<RunnerServerSentEvent> SubscribeBounded(
        int maxEvents, int maxBytes, Action onOverflow, CancellationToken ct) =>
        _events.SubscribeBounded(maxEvents, maxBytes, onOverflow, ct);

    /// <summary>Test seam: publish into the same hub a phone-home connection subscribes to.</summary>
    internal SessionRunnerEventHub EventHubForTest => _events;

    /// <summary>
    /// CARD-0653: seats in use. Exited and ProcessVanished records stay in <c>_sessions</c> so a
    /// restart can still report them, and they must not fill phone-home capacity.
    /// </summary>
    internal int LiveSessionCount => _sessions.Values.Count(static session => !session.HasExited);

    /// <summary>
    /// CARD-0653: kill the process tree when it is still live, then drop the in-memory record
    /// and the manifest only after exit is verified. A kill that throws or returns with the
    /// process still live keeps the record and the manifest. An already-exited record is
    /// evicted. Before the record is dropped, the exited pty-host is acked (or, after the bound,
    /// killed once its identity is verified) so it does not linger without a manifest (CARD-2626).
    /// The reason is appended to <c>slot-releases.jsonl</c> under the session log root
    /// when custody is actually dropped.
    /// </summary>
    public async Task<RunnerSessionDto> ReleaseSlotAsync(
        Guid sessionId, string reason, TimeSpan timeout, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("A release reason is required.", nameof(reason));

        using var stop = BeginStop(sessionId);
        var gate = _launchLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            _sessions.TryGetValue(sessionId, out var session);
            return await ReleaseSlotUnderGateAsync(sessionId, session, reason.Trim(), timeout, ct);
        }
        finally { gate.Release(); }
    }

    private async Task<RunnerSessionDto> ReleaseSlotUnderGateAsync(
        Guid sessionId, RunnerSession? session, string reason, TimeSpan timeout, CancellationToken ct)
    {
        if (session is not null && !session.HasExited)
        {
            try
            {
                await StopUnderGateAsync(session, timeout, ct, release: true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !session.TerminalReleaseInProgress)
            {
                _logger.LogWarning(ex, "Slot release kill failed for session {SessionId}", sessionId);
            }

            if (!session.HasExited)
                throw new InvalidOperationException(
                    session.ToDto().PendingMessage ?? $"Session '{sessionId:D}' is still live after slot release; custody was retained.");
        }

        ct.ThrowIfCancellationRequested();
        // CARD-2626: ack the exited host before the record, manifest and client go; a disposed client
        // loses the exit handler's async ack and the host lingers 24 h with no manifest.
        if (session is not null && session.VerificationBinding is null) await session.EnsureExitedHostGoneAsync(timeout, ct);
        if (session is not null) RetainReleasedCheckout(session);
        if (session is not null && !_sessions.TryRemove(new KeyValuePair<Guid, RunnerSession>(sessionId, session)))
            throw new InvalidOperationException("The slot generation changed; custody was retained.");
        ForgetDurableSession(sessionId);
        AppendSlotRelease(sessionId, reason, session is not null);
        if (session is null)
            return new RunnerSessionDto(sessionId, null, DateTime.UtcNow, "Exited", null, "Released", 0);

        var dto = session.ToDto();
        await session.DisposeAsync();
        return dto;
    }

    /// <summary>Test seam: register a session the release path can find.</summary>
    internal void Track(RunnerSession session)
    {
        var id = session.ToDto().SessionId;
        if (!_sessions.TryAdd(id, session))
            throw new InvalidOperationException($"Session '{id:D}' is already tracked.");
    }

    // Test-only replacement of concrete registry state at the final I/O barrier. This
    // supplies no eligibility verdict and does not bypass the real release fences.
    internal void ReplaceTrackedSessionForTest(RunnerSession expected, RunnerSession replacement)
    {
        if (expected.SessionId != replacement.SessionId
            || !_sessions.TryUpdate(expected.SessionId, replacement, expected))
            throw new InvalidOperationException("The expected fixture session is not current.");
    }

    private void ForgetDurableSession(Guid sessionId)
    {
        TryDeleteFile(PtyHostManifest.PathFor(_settings.PtyHostManifestDir, sessionId));
        _herdr.ForgetSidecar(sessionId);
    }

    private void AppendSlotRelease(Guid sessionId, string reason, bool killed)
    {
        try
        {
            Directory.CreateDirectory(_settings.SessionLogPath);
            var line = System.Text.Json.JsonSerializer.Serialize(new { sessionId, reason, killed, at = DateTime.UtcNow });
            File.AppendAllText(Path.Combine(_settings.SessionLogPath, "slot-releases.jsonl"), line + "\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Slot release audit could not be written for {SessionId}", sessionId);
        }
    }

    /// <summary>Transcript ownership, rule C1 (see <see cref="TranscriptClaimRegistry"/>). Test surface.</summary>
    internal TranscriptClaimRegistry TranscriptClaims => _transcriptClaims;

    /// <summary>
    /// Kills every live session (and thereby its host, via the exit-&gt;Shutdown ack). The
    /// scorched-earth path behind <c>scripts/antiphon restart-session-runner --kill-sessions</c> and
    /// <c>POST /sessions/kill-all</c> - the ONLY sanctioned way to take hosts down in bulk.
    /// </summary>
    public async Task<IReadOnlyList<RunnerSessionDto>> KillAllAsync(TimeSpan timeout, CancellationToken ct)
    {
        var killed = new List<RunnerSessionDto>();
        foreach (var (sessionId, session) in _sessions)
        {
            if (session.HasExited && session.VerificationBinding is null)
                continue;
            try
            {
                session.StopIntents = StopIntents;
                killed.Add(await KillAsync(session, timeout, ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Kill-all failed for session {SessionId}", sessionId);
                killed.Add(session.ToDto());
            }
        }

        return killed;
    }

    /// <summary>
    /// Best-effort disk hygiene for pty-host state: prunes shadow-copy version dirs no live host
    /// runs from (oldest first) and host logs past the retention window. Never throws.
    /// </summary>
    public void CleanupPtyHostState()
    {
        try
        {
            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(_settings.PtyHostBinDir))
                referenced.Add(_launcher.CurrentShadowDir);

            foreach (var process in System.Diagnostics.Process.GetProcessesByName("Antiphon.PtyHost"))
            {
                try
                {
                    if (Path.GetDirectoryName(process.MainModule?.FileName) is { } dir)
                        referenced.Add(dir);
                }
                catch
                {
                    // Access denied / exited mid-scan - a locked dir survives deletion anyway.
                }
                finally
                {
                    process.Dispose();
                }
            }

            var deleted = _shadowStore.CleanupUnreferenced(referenced);
            if (deleted > 0)
                _logger.LogInformation("Pruned {Count} unreferenced pty-host shadow-copy dir(s)", deleted);

            var cutoff = DateTime.UtcNow.AddDays(-14);
            if (Directory.Exists(_settings.PtyHostLogDir))
            {
                foreach (var log in Directory.EnumerateFiles(_settings.PtyHostLogDir, "*.log"))
                {
                    if (File.GetLastWriteTimeUtc(log) < cutoff)
                        TryDeleteFile(log);
                }
            }

            // Transcript sidecars, same window — but only for sessions this runner no longer knows
            // about, since a live session's sidecar is how the NEXT restart re-tails it.
            var sidecarDir = TranscriptSidecar.DirectoryFor(_settings.SessionLogPath);
            if (Directory.Exists(sidecarDir))
            {
                foreach (var sidecar in Directory.EnumerateFiles(sidecarDir, "*.json"))
                {
                    if (File.GetLastWriteTimeUtc(sidecar) >= cutoff)
                        continue;
                    if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(sidecar), "N", out var id)
                        && _sessions.ContainsKey(id))
                    {
                        continue;
                    }

                    TryDeleteFile(sidecar);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "pty-host state cleanup pass failed");
        }
    }

    /// <summary>
    /// Startup adoption sweep: reconnects to pty-hosts that survived a runner restart. MUST run
    /// to completion before the HTTP API starts listening - the server's reconciler treats "the
    /// runner doesn't know this session" as fatal, so the runner may never serve a half-adopted
    /// session list. For each manifest on disk:
    /// live host  -> reconnect, rebuild interpretation from the ansi log, resume streaming;
    /// exited host-> collect the recorded exit, publish the missed SessionExited, ack Shutdown;
    /// dead host  -> register the session as Exited with whatever fate the manifest recorded.
    /// </summary>
    public async Task<int> AdoptOrphanedHostsAsync(IProcessLivenessProbe probe, CancellationToken ct)
    {
        // Workspace admission precedes custody, session and pane locks. Retirement remains held
        // until this census finishes; exceptions leave it unready (C1032_FenceStartupAdoptionOrders).
        await using var workspaceCensus = WorkspaceUseGate is null ? null :
            await WorkspaceUseGate.AcquireCensusAsync(ct);
        if (WorkspaceCensusForTest is { } censusCut) await censusCut();
        if (WorkspaceUseGate is not null)
            _herdr.RecordWorkspaceCensus(WorkspaceUseGate, probe);
        var hasCustodyLedger = HasCustodyLedger;
        if (hasCustodyLedger)
        {
            _custody.Value.ValidateRecovery();
            _custody.Value.RecoverManifests(_settings.PtyHostManifestDir, probe);
        }
        using var sweep = _startup.Begin("adoption-sweep");
        // Rebuild transcript claims BEFORE any session is adopted. This sweep already has to
        // complete before the HTTP API starts listening, so restoring here means a freshly launched
        // session can never race the restore and discover a file a surviving session still owns.
        using (var claims = _startup.Begin("claims"))
        {
            var restoredClaims = RestoreTranscriptClaims();
            claims.Complete(restoredClaims);
        }

        // CARD-0160: herdr adoption arm AFTER claims. Sidecar present + pane/pid/read evidence →
        // re-adopt; restored-but-empty or unknown pane → Exited(HerdrRestartPresumedDead);
        // herdr unreachable + OS-alive → Pending (S3); unreachable + OS-dead → ChildGone.
        using (var herdr = _startup.Begin("herdr"))
        {
            await _herdr.AdoptAtStartupAsync(probe, ct);
            // DTO construction can consult a failing transcript tailer; this count needs only the backend.
            herdr.Complete(_sessions.Values.Count(s => s.Backend == SessionBackends.Herdr));
        }

        using var pty = _startup.Begin("pty-manifests");
        if (_settings.PtyHostSocketDirMode == PtyHostSocketDirMode.Owned && OperatingSystem.IsLinux())
        {
            // CARD-1653 S2 (D-S2-4): adoption proves each path by its socket file and peer, so a
            // directory fault is reported here and never gates adoption.
            try { PtyHostSocketDirectory.EnsureSafe(_settings.ResolvedPtyHostSocketDir, PtyHostPeerPolicy.FileProbe); }
            catch (Exception ex)
            {
                _logger.LogWarning("{Code}: adoption sweep socket directory check",
                    (ex as PtyHostSocketDirUnsafeException)?.Code ?? PtyHostSocketDirUnsafeException.UnsafeCode);
            }
        }
        var manifestDir = _settings.PtyHostManifestDir;
        if (!Directory.Exists(manifestDir))
        {
            pty.Complete(0); sweep.Complete(0);
            _absenceAdoptionComplete = true;
            WorkspaceUseGate?.CompleteCensus();
            return 0;
        }

        // Finish the census and custody checks in order. Only the independent conversations
        // with hosts overlap, with one attempt per session even if a manifest was copied.
        var hosts = new Dictionary<Guid, (string File, PtyHostManifest Manifest)>();
        foreach (var file in Directory.EnumerateFiles(manifestDir, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            var manifest = PtyHostManifest.TryLoad(file);
            if (manifest is null || manifest.SessionId == Guid.Empty)
            {
                WorkspaceUseGate?.MarkCensusUnknown();
                _logger.LogWarning("pty_host_stop_unproven: unreadable host manifest retained");
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id))
                    _sessions.TryAdd(id, RunnerSession.CreatePendingConflict(new PtyHostManifest
                    {
                        SessionId = id, HostPid = 0, PipeName = "",
                    }, _settings, _events, _logger, PtyHostHold.Unreadable));
                continue;
            }

            if (WorkspaceUseGate is not null && ((manifest.HostPid > 0
                && probe.IsAlive(manifest.HostPid, manifest.HostStartTimeUtc))
                || (manifest.ChildPid is int child && probe.IsAlive(child,
                    manifest.ChildStartTimeUtc ?? manifest.CreatedAtUtc))))
            {
                WorkspaceUseGate.RecordOwner(manifest.Cwd, manifest.SessionId,
                    () => probe.IsAlive(manifest.HostPid, manifest.HostStartTimeUtc)
                        || (manifest.ChildPid is int pid && probe.IsAlive(pid,
                            manifest.ChildStartTimeUtc ?? manifest.CreatedAtUtc)),
                    $"{manifest.HostPid}:{manifest.HostStartTimeUtc.Ticks}:{manifest.ChildPid}:{manifest.ChildStartTimeUtc?.Ticks}");
                if (WorkspaceUseGate.IsRetiring(manifest.Cwd))
                {
                    // A retained process is observed ownership, not a newly authorized launch.
                    // Keep its manifest and a visible pending row; do not attempt I/O or kill it.
                    _sessions.TryAdd(manifest.SessionId, RunnerSession.CreatePendingConflict(
                        manifest, _settings, _events, _logger, WorkspaceOwnershipConflictReason));
                    continue;
                }
            }

            if (_sessions.TryGetValue(manifest.SessionId, out var existingPty))
            {
                if (manifest.AcceptedStartedAt is { } orphanGeneration
                    && !SessionGeneration.Equal(existingPty.AcceptedStartedAt, orphanGeneration)
                    && (manifest.ExitReason is not null || manifest.ExitCode is not null || manifest.ExitedAtUtc is not null))
                {
                    _ = RunnerSession.CreateAdoptedExited(manifest, _settings, _events, _logger);
                }

                continue;
            }

            // CARD-1153: a discovered id is attempted history before it is registered.
            RecordAdoptedAttempt(manifest.SessionId, manifest.AcceptedStartedAt);

            var tracked = hasCustodyLedger ? _custody.Value.Store.ReadReservations()
                .Where(b => b.Generation.SessionId == manifest.SessionId).ToArray() : [];
            if (tracked.Length != 0)
            {
                if (manifest.VerificationBinding is not { } binding || !tracked.Contains(binding)
                    || manifest.VerificationHost is not { } identity)
                {
                    _logger.LogWarning("Custody identity missing for manifest {SessionId}; retained without adoption", manifest.SessionId);
                    continue;
                }
                _custody.Value.RequireHost(binding, identity);
                if (manifest.HostPid != identity.HostPid || manifest.HostStartTimeUtc != identity.HostStartTimeUtc
                    || manifest.Cwd != binding.Creation.WorktreePath)
                    throw new VerificationCustodyException("verification_custody_identity_mismatch");
                if (manifest.AnsiLogPath is { } ansi) _custody.Value.Store.RequireOutsideSnapshot(ansi, binding);
            }

            hosts.TryAdd(manifest.SessionId, (file, manifest));
        }

        var results = await Task.WhenAll(hosts.Values.Select(host => AdoptManifestAsync(host.File, host.Manifest, probe, ct)));
        var adopted = results.Count(success => success);
        pty.Complete(adopted); sweep.Complete(adopted);
        _absenceAdoptionComplete = true;
        WorkspaceUseGate?.CompleteCensus();
        return adopted;
    }

    private async Task<bool> AdoptManifestAsync(string file, PtyHostManifest manifest,
        IProcessLivenessProbe probe, CancellationToken ct)
    {
        using var attempt = _startup.Begin("pty-host-adoption", manifest.SessionId);
        await CreationEffectAsync(manifest.SessionId, "adoption");

        var (session, adopted) = await ResolveHostAsync(manifest, file, HostRequest.Adopt, probe, ct);
        _sessions.TryAdd(manifest.SessionId, session);
        attempt.Complete(adopted ? 1 : 0, adopted ? session.HasExited ? "exited" : "running"
            : session.HasExited ? "terminal" : "held");
        return adopted;
    }

    private enum HostRequest { Adopt, Stop, Release }

    // Startup owns the census. Every later transition holds the launch gate.
    // Relaunch uses the same exit boundary as other sessions: a hold occupies the id.
    private async Task<(RunnerSession Session, bool Adopted)> ResolveHostAsync(
        PtyHostManifest manifest, string file, HostRequest request, IProcessLivenessProbe probe,
        CancellationToken ct, RunnerSession? held = null, string? exitReasonOverride = null)
    {
        if (held is not null && manifest.HostPid == 0)
        {
            // An unreadable manifest provides only the id from its file name.
            // Re-read even on release so a recovered live host cannot be forgotten.
            var recovered = PtyHostManifest.TryLoad(file);
            if (HasCustodyLedger && _custody.Value.Store.ReadReservations().Any(b => b.Generation.SessionId == held.SessionId))
                return (held, false);
            if (recovered is null || recovered.SessionId == Guid.Empty)
            {
                if (request == HostRequest.Release)
                {
                    File.Delete(file);
                    held.CompletePendingAsExited("Released");
                }
                return (held, false);
            }
            if (recovered.SessionId != held.SessionId || recovered.VerificationBinding is not null
                || WorkspaceUseGate?.IsRetiring(recovered.Cwd) == true)
                return (held, false);
            manifest = recovered;
            RecordAdoptedAttempt(manifest.SessionId, manifest.AcceptedStartedAt);
            held.Hold(manifest, AdoptedHostStop.Unproven);
        }

        if (manifest.HostPid <= 0 || !AdoptedHostStop.MayBeAlive(manifest, probe))
        {
            if (held is not null)
            {
                held.FinishHold("ProcessVanished");
                return (held, false);
            }
            var exited = RunnerSession.CreateAdoptedExited(manifest, _settings, _events, _logger);
            if (manifest.VerificationBinding is { } binding)
                exited.SetCustody(_custody.Value, binding);
            TryDeleteFile(file);
            _logger.LogWarning("pty-host for session {SessionId} is gone, registered as Exited ({Reason})",
                manifest.SessionId, exited.ToDto().ExitReason);
            return (exited, false);
        }

        if (request != HostRequest.Adopt)
        {
            ArgumentNullException.ThrowIfNull(held);
            if (!held.LegacyInstanceRefused
                && AdoptedHostStop.TryStop(manifest, AdoptedHostStop.HeldPeer(manifest), StopIntents))
                held.FinishHold(exitReasonOverride ?? PtyExitReason.KilledByRequest.ToString());
            else
                _logger.LogWarning("pty_host_stop_unproven: {Reason}", held.ToDto().PendingMessage);
            return (held, false);
        }

        if (manifest.HostStartTimeUtc == default) WorkspaceUseGate?.MarkCensusUnknown();
        return await TryAdoptLiveHostAsync(manifest, held, probe, ct);
    }

    private async Task StopUnderGateAsync(RunnerSession session, TimeSpan timeout, CancellationToken ct,
        bool release = false, string? exitReasonOverride = null)
    {
        session.StopIntents = StopIntents;
        if (session.PendingAdoption is not { } manifest)
        {
            await session.KillAsync(timeout, ct, exitReasonOverride);
            return;
        }
        await ResolveHostAsync(manifest, PtyHostManifest.PathFor(_settings.PtyHostManifestDir, session.SessionId),
            release ? HostRequest.Release : HostRequest.Stop, _processLiveness, ct, session, exitReasonOverride);
    }

    private async Task<(RunnerSession Session, bool Adopted)> TryAdoptLiveHostAsync(
        PtyHostManifest manifest, RunnerSession? held, IProcessLivenessProbe probe, CancellationToken ct)
    {
        var session = new RunnerSession(manifest.SessionId, _settings, _events, _logger, _transcriptClaims)
            { StopIntents = StopIntents, Reconnect = ReconnectPolicy(manifest.SessionId) };
        session.BindAcceptedGeneration(manifest.AcceptedStartedAt);
        if (manifest.VerificationBinding is { } binding)
            session.SetCustody(_custody.Value, binding);

        // The connect limit alone does not cover the greeting, status or attach.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await session.AdoptAsync(manifest, probe, deadline.Token);
            _logger.LogInformation("Adopted pty-host for session {SessionId} (host pid {HostPid})",
                manifest.SessionId, manifest.HostPid);
            return (session, true);
        }
        catch (Exception ex)
        {
            await session.DisposeAsync();
            ct.ThrowIfCancellationRequested();
            var reason = ex switch
            {
                PtyHostIdentityRefusedException => PtyHostIdentityRefusedException.UnprovenPendingReason,
                PtyHostPeerRefusedException => PtyHostPeerPolicy.UnprovenPendingReason,
                RunnerSession.AttachResyncException => PtyHostHold.Resync,
                _ => AdoptedHostStop.Unproven,
            };
            if (ex is not (PtyHostIdentityRefusedException or PtyHostPeerRefusedException))
                _logger.LogWarning(ex, "pty_host_stop_unproven: holding session {SessionId} for adoption", manifest.SessionId);

            if (held is null)
            {
                held = RunnerSession.CreatePendingConflict(manifest, _settings, _events, _logger, reason);
                if (manifest.VerificationBinding is { } custody)
                    held.SetCustody(_custody.Value, custody);
            }
            else held.Hold(manifest, reason);
            return (held, false);
        }
    }

    private async Task<Guid?> RetryAdoptionAsync(RunnerSession held, IProcessLivenessProbe probe, CancellationToken ct)
    {
        var id = held.SessionId;
        var gate = _launchLocks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!_sessions.TryGetValue(id, out var current) || current != held || held.PendingAdoption is not { } manifest)
                return null;

            var (session, adopted) = await ResolveHostAsync(manifest, PtyHostManifest.PathFor(_settings.PtyHostManifestDir, id),
                HostRequest.Adopt, probe, ct, held);
            if (!adopted) return held.HasExited ? id : null;

            if (_sessions.TryUpdate(id, session, held))
                await held.DisposeAsync();
            else
                await session.DisposeAsync();
            return null;
        }
        finally { gate.Release(); }
    }

    private void RetainWorkspaceOwner(string path, Guid sessionId)
    {
        if (WorkspaceUseGate is null || !_sessions.TryGetValue(sessionId, out var session)) return;
        var dto = session.ToDto();
        var hostStart = dto.HostPid is int host ? _processLiveness.TryGetStartTimeUtc(host) : null;
        var childStart = dto.Pid is int child ? _processLiveness.TryGetStartTimeUtc(child) : null;
        WorkspaceUseGate.RecordOwner(path, sessionId, () => !session.HasExited
            || (dto.HostPid is int h && (hostStart is null || _processLiveness.IsAlive(h, hostStart.Value)))
            || (dto.Pid is int p && (childStart is null || _processLiveness.IsAlive(p, childStart.Value))),
            $"{dto.HostPid}:{hostStart?.Ticks}:{dto.Pid}:{childStart?.Ticks}:{dto.StartedAt.Ticks}");
    }

    /// <summary>
    /// Re-asserts every transcript claim recorded in a sidecar. A claim that outlives its session
    /// is deliberate: a previous session's transcript must never become adoptable by a new one, and
    /// a relaunch of the SAME session id (which is what <c>--resume</c> does) re-claims it as the
    /// same owner. Sidecars are pruned on the 14-day cleanup pass, so this cannot grow without bound.
    /// </summary>
    private int RestoreTranscriptClaims()
    {
        var restored = 0;
        var heuristic = 0;
        var exact = 0;
        var suspect = 0;
        foreach (var sidecar in TranscriptSidecar.LoadAll(_settings.SessionLogPath))
        {
            if (sidecar.TranscriptPath is not { } path
                || !_transcriptClaims.TryClaim(path, sidecar.SessionId).Claimed)
                continue;

            restored++;
            var strength = TranscriptClaimRegistry.IsNamesake(path, sidecar.SessionId)
                ? ClaimStrength.Exact
                : ClaimStrength.Heuristic;
            if (strength == ClaimStrength.Exact)
                exact++;
            else
                heuristic++;

            if (strength == ClaimStrength.Heuristic
                && TranscriptClaimRegistry.TryReadNamesake(path) is { } namesake
                && namesake != sidecar.SessionId)
            {
                suspect++;
                var alsoHere = File.Exists(TranscriptSidecar.PathFor(_settings.SessionLogPath, namesake));
                _logger.LogWarning(
                    "Sidecar for session {Prev} claims {Path}, a file named for session {Namesake}{Also}. Restored as a heuristic claim; the namesake's own bind will displace it.",
                    sidecar.SessionId, path, namesake,
                    alsoHere ? ", which also has a sidecar here" : "");
            }
        }

        if (restored > 0)
            _logger.LogInformation(
                "Restored {Count} transcript claim(s) from sidecars ({Heuristic} heuristic, {Exact} exact, {Suspect} on another session's file)",
                restored, heuristic, exact, suspect);
        return restored;
    }

    private const string WorkspaceOwnershipConflictReason = "workspace_ownership_conflict";

    internal static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // Best-effort; a re-read next startup lands in the same branch.
        }
    }

    internal static bool KillPidBestEffort(int pid, ProcessStopIntentStore? intents, Guid sessionId,
        DateTime generation, ProcessStopTarget target, DateTime? expectedStart,
        LinuxProcessIdentity? linuxIdentity = null, ILogger? logger = null)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            if (process.HasExited) return false;
            if (OperatingSystem.IsLinux() && target == ProcessStopTarget.Child
                && (linuxIdentity is null || LinuxProcessIdentity.TryRead(pid) != linuxIdentity))
            {
                logger?.LogWarning("Owned child stop refused for pid {Pid}: Linux start identity missing, unreadable or changed", pid);
                return false;
            }
            if (OperatingSystem.IsLinux() && intents is not null)
            {
                var intent = intents.StopProcess(process, sessionId, generation, target, ProcessStopPath.ProcessTree);
                if (intent.Outcome != ProcessStopOutcome.Issued) return false;
            }
            else process.Kill(entireProcessTree: true);
            // A successful syscall is not immediate death: at most one second of exit observation.
            return !OperatingSystem.IsLinux() || process.WaitForExit(1000);
        }
        catch { return false; /* already gone; never manufacture observed child exit */ }
    }

    /// <summary>
    /// Marks every "Running" session whose OS process is gone as Exited (reason ProcessVanished)
    /// and publishes the missed SessionExited event. This is the liveness backstop for exits the
    /// normal observer never saw — a session once sat "Running" on a dead PID for a week, keeping
    /// its agent badged Working in the UI with no process behind it. Returns the ids it marked.
    /// Pending herdr sessions are not Running; use
    /// <see cref="SweepVanishedSessionsAsync"/> so the sweep can re-run the adoption bar.
    /// </summary>
    public IReadOnlyList<Guid> SweepVanishedSessions(IProcessLivenessProbe probe) =>
        SweepVanishedSessions(probe, includeHolds: true);

    private IReadOnlyList<Guid> SweepVanishedSessions(IProcessLivenessProbe probe, bool includeHolds)
    {
        var marked = new List<Guid>();
        foreach (var (sessionId, session) in _sessions)
        {
            if ((includeHolds || session.PendingAdoption is null) && session.MarkVanishedIfDead(probe))
            {
                _logger.LogWarning(
                    "Liveness sweep marked session {SessionId} as Exited: its process vanished without an exit event",
                    sessionId);
                marked.Add(sessionId);
            }
        }

        return marked;
    }

    /// <summary>
    /// CARD-0186 S3: the OS-pid vanish sweep plus the herdr pending arm. For each pending session,
    /// re-run the §5 bar (R1 adopt in place + SessionAdopted; R2–R5 / R7 publish SessionExited).
    /// Running herdr sessions keep the existing OS-pid check from S2.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> SweepVanishedSessionsAsync(
        IProcessLivenessProbe probe, CancellationToken ct)
    {
        var marked = SweepVanishedSessions(probe, includeHolds: false).ToList();
        var released = await Task.WhenAll(_sessions.Values.Where(s => s.PendingAdoption is not null)
            .Select(s => RetryAdoptionAsync(s, probe, ct)));
        foreach (var id in released)
            if (id.HasValue) marked.Add(id.Value);
        await _herdr.RetryPendingAsync(marked, probe, ct);
        return marked;
    }

    /// <summary>
    /// Detaches from every host WITHOUT killing anything - sessions keep running in their
    /// detached hosts and are re-adopted by the next runner via <see cref="AdoptOrphanedHostsAsync"/>.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        _terminalSeatQualifications.Clear();
        foreach (var (sessionId, session) in _sessions)
        {
            _sessions.TryRemove(sessionId, out _);
            await session.DisposeAsync();
        }
        _stopIntents?.Dispose();
    }

    private RunnerSession GetSession(Guid sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
            throw new KeyNotFoundException($"Session '{sessionId}' was not found.");
        session.StopIntents = StopIntents;
        return session;
    }
}
