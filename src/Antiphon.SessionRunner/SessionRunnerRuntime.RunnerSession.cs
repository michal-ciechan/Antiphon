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

public sealed partial class SessionRunnerRuntime
{
    /// <summary>Per-session state. Internal so <see cref="HerdrEventPumpService"/> can verify/apply status.</summary>
    internal sealed class RunnerSession : IAsyncDisposable, IHerdrRunnerSession
    {
        private ProcessStopIntentStore? _stopIntents;
        internal ProcessStopIntentStore? StopIntents
        {
            get => _stopIntents;
            set { _stopIntents = value; if (_herdrChild is HerdrPaneChild child) child.StopIntents = value; }
        }
        internal string? CheckoutPath { get; private set; }
        internal void RetainCheckout(string? cwd) => CheckoutPath = string.IsNullOrWhiteSpace(cwd)
            ? null : RunnerWorkspaceService.TryResolveFinal(cwd);
        internal GrokRulesReceipt? GrokRulesReceipt { get; set; }
        internal VerificationExecutionBinding? VerificationBinding { get; private set; }
        private RunnerCustodyLedger? _custodyLedger;
        private readonly SemaphoreSlim _custodyReadGate = new(1, 1);
        private readonly CancellationTokenSource _custodyLifetime = new();
        private readonly TaskCompletionSource _launchFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _custodyShutdown;

        internal void SetCustody(RunnerCustodyLedger ledger, VerificationExecutionBinding binding)
        {
            ledger.Store.RequireBinding(binding);
            VerificationBinding = binding;
            _custodyLedger = ledger;
        }

        /// <summary>Production leaves this null. Tests return a non-final status without a live host pipe.</summary>
        internal Func<VerificationExecutionBinding, CancellationToken, Task<VerificationCustodyStatus>>? CustodyObserveOverride { get; set; }

        /// <summary>
        /// Test seam. When set, stands in for the live host client and receives the seal flag
        /// the Linux or Windows formula computed. Production leaves it unset.
        /// </summary>
        internal Func<bool, CancellationToken, Task<VerificationCustodyStatus>>? CustodySealProbeForTests { get; set; }

        internal void MarkLaunchFinishedForTests() => _launchFinished.TrySetResult();

        internal Task StartCustodyObserverForTests()
        {
            lock (_gate)
                _custodyShutdown ??= Task.Run(ObserveCustodyThenShutdownAsync);
            return _custodyShutdown;
        }

        internal Task ShutdownForTests() => ShutdownHostAsync();
        private readonly Guid _sessionId;
        internal Guid SessionId => _sessionId;
        private readonly SessionRunnerSettings _settings;
        private readonly SessionRunnerEventHub _events;
        private readonly ILogger _logger;
        private readonly object _gate = new();
        private readonly StringBuilder _liveBuffer = new();
        // Completes true once the pty-host pipe is connected and the child launched; false once
        // the session is dead (failed start, exit, vanish, dispose). Input that arrives during
        // the cold-start window waits on this instead of failing (live miss 2026-08-09: the boot
        // prompt landed ~1s before the host process existed and was lost as an unhandled 500).
        private readonly TaskCompletionSource<bool> _clientReady =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _exited =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TranscriptClaimRegistry? _transcriptClaims;
        private readonly IProcessLivenessProbe _processLiveness;
        // Everything typed into this session, normalized and bounded — the evidence rule C4 needs
        // to prove a candidate transcript is ours (CARD-0006).
        private readonly SessionInputLog _inputLog = new();

        private PtyHostClient? _client;
        private bool _linuxTrackedLaunchMayHaveBeenSent;
        private ISessionChild? _herdrChild;
        private string? _herdrAgentStatus;
        private DateTime? _herdrAgentStatusSinceUtc;
        private Action? _onHerdrPaneSetChanged;
        private int _hostPid;
        private DateTime? _hostStartTimeUtc;
        private string? _pwshCache;
        // CARD-1653: a held pending row keeps the manifest host's start and manifest path so the
        // vanish sweep can release it once that exact host is dead.
        private DateTime _retainedHostStartTimeUtc;
        private string? _retainedManifestPath;
        private int? _childPid;
        private DateTime _startedAt;
        private TerminalScreen? _screen;
        private string? _ansiLogPath;
        private ITranscriptTailer? _tailer;
        // CARD-1764. A new id for every tailer this session binds; since cursors name it.
        private string? _transcriptStream;
        private TranscriptSidecar? _sidecar;
        private long _lastSequence;
        private string _status = "Starting";
        private int? _exitCode;
        private int? _exitSignal;
        private ProcessStopIntentDto? _exitStopIntent;
        private string _exitReason = PtyExitReason.Unknown.ToString();
        private string? _exitReasonOverride;
        private bool _adopted;
        private string _backend = SessionBackends.PtyHost;
        public string Backend => _backend;
        private string? _pendingReason;
        private HerdrPaneSidecar? _pendingSidecar;
        private DateTime? _herdrVerifiedAtUtc;
        private string? _herdrOrigin;
        private DateTime? _acceptedStartedAt;
        private int _terminalInputWriters;
        private bool _terminalInputUncertain;
        private long _inputRevision;
        private long _ptyContentEpoch;
        internal int AnsiLogReads;
        internal int LiveBufferMaterializations;
        private long _dialogSequence = -1;
        private ClaudeDialogObservation? _dialogObservation;
        private readonly ClaudeSubmittedInputHistory _submittedInput = new();

        internal void WithScreenLock(Action action) { lock (_gate) action(); }

        private ProviderDialogObservation ObserveDialog(Guid runtimeEpoch, TimeProvider? clock = null)
        {
            // A sequence belongs to this object only. Cache parsing, never write authority.
            if (_dialogSequence != _lastSequence || _dialogObservation is null)
            {
                _dialogObservation = ClaudeDialogObservation.Observe(_screen?.GetScreenText());
                _dialogSequence = _lastSequence;
            }
            var classified = _dialogObservation.State switch
            {
                ClaudeDialogState.Clear => ProviderDialogState.Clear,
                ClaudeDialogState.Blocked => ProviderDialogState.Blocked,
                _ => ProviderDialogState.Unknown
            };
            var known = !_adopted && !_terminalInputUncertain && _backend == SessionBackends.PtyHost;
            var state = known ? classified : ProviderDialogState.Unknown;
            if (clock is not null)
                _submittedInput.ObserveEmpty(_screen?.GetScreenText() ?? "", _inputRevision,
                    clock.GetUtcNow(), known && _terminalInputWriters == 0);
            var proof = _submittedInput.Read(_inputRevision, _acceptedStartedAt, _tailer?.NativeBindingIdentity,
                _submittedInput.HasSubmittedCapture ? _tailer?.Snapshot() : null,
                known && _terminalInputWriters == 0 && !_terminalComposerPending);
            return new(_sessionId, runtimeEpoch, _acceptedStartedAt, _lastSequence, _inputRevision,
                state, _dialogObservation.Kind.ToString(), _dialogObservation.CanCancel, known, proof,
                _adopted, _terminalInputUncertain, classified);
        }

        internal string? CheckDialogInput(RunnerConditionalInputRequest request, Guid runtimeEpoch)
        {
            if (request.ExpectedRuntimeEpoch != runtimeEpoch || request.ExpectedInputRevision != _inputRevision)
                return ConditionalInputOutcomes.StaleObservation;
            var observation = ObserveDialog(runtimeEpoch);
            if (request.DialogIntent != ClaudeDialogInputIntent.None)
            {
                if (!observation.InputHistoryKnown) return ConditionalInputOutcomes.ObservationUnknown;
                var screen = _screen?.GetScreenText() ?? "";
                var allowed = request.DialogIntent switch
                {
                    ClaudeDialogInputIntent.UnsafeDeleteNo => request.Input == "2" && ClaudeDialogActions.IsUnsafeDeleteApproval(screen),
                    ClaudeDialogInputIntent.StartupTrust => ClaudeDialogActions.AllowsTrustKey(screen, request.Input),
                    ClaudeDialogInputIntent.StartupEffortKeep => ClaudeDialogActions.AllowsEffortKey(screen, request.Input, ClaudeEffortOption.Keep),
                    ClaudeDialogInputIntent.StartupEffortSwitch => ClaudeDialogActions.AllowsEffortKey(screen, request.Input, ClaudeEffortOption.Switch),
                    ClaudeDialogInputIntent.RemoteControlDismiss => request.Input == "\u001b" && ClaudeRemoteControlMenu.AllowsDismiss(screen),
                    _ => false
                };
                return allowed ? null : ConditionalInputOutcomes.ModalBlocked;
            }
            return observation.State switch
            {
                ProviderDialogState.Clear => null,
                ProviderDialogState.Blocked => ConditionalInputOutcomes.ModalBlocked,
                _ => ConditionalInputOutcomes.ObservationUnknown
            };
        }
        private bool _terminalComposerPending;
        private readonly TerminalSeatDeliveryEvidence _deliveryEvidence = new();
        private long _deliveryEvidenceVersion;
        private bool _deliveryDisposed;
        internal TerminalSeatDeliverySnapshot DeliveryEvidence
        {
            get { lock (_gate) return _deliveryEvidence.Snapshot; }
        }
        internal bool TerminalReleaseInProgress { get; set; }

        internal TerminalSeatReleaseOutcome? TerminalReleaseCustodyHold
        {
            get
            {
                lock (_gate)
                {
                    if (VerificationBinding is not null) return TerminalSeatReleaseOutcome.Owned;
                    if (_status != "Running" || _pendingReason is not null || _backend != SessionBackends.PtyHost
                        || !_clientReady.Task.IsCompletedSuccessfully || !_clientReady.Task.Result)
                        return TerminalSeatReleaseOutcome.Unknown;
                    if (_terminalInputWriters != 0 || _terminalInputUncertain || _terminalComposerPending)
                        return TerminalSeatReleaseOutcome.PendingDelivery;
                    return null;
                }
            }
        }

        public DateTime? AcceptedStartedAt => _acceptedStartedAt;

        internal long LastSequence
        {
            get
            {
                lock (_gate)
                    return _lastSequence;
            }
        }

        internal ConcurrentQueue<string> BackendInput { get; } = new();

        public void BindAcceptedGeneration(DateTime? value)
        {
            lock (_gate)
            {
                ClearDeliveryEvidence();
                _submittedInput.Clear();
                _dialogObservation = null;
                _acceptedStartedAt = value is { } v ? SessionGeneration.Normalize(v) : null;
            }
        }

        // Caller holds the monitor; the revision fences clears during the awaited read.
        private void ClearDeliveryEvidence(bool preserveComposer = false)
        {
            _deliveryEvidenceVersion++;
            if (preserveComposer) _deliveryEvidence.ClearCapture();
            else _deliveryEvidence.Clear();
        }

        internal bool BeginDeliveryWrite(string input)
        {
            lock (_gate)
            {
                if (_deliveryDisposed) return false;
                var first = _deliveryEvidence.BeginWrite(input);
                if (first) _deliveryEvidenceVersion++;
                return first;
            }
        }

        internal async Task CaptureDeliveryEvidenceAsync(Guid runtimeEpoch, Guid runnerStoreId, CancellationToken ct)
        {
            ITranscriptTailer? tailer;
            DateTime? generation;
            long version;
            lock (_gate)
            {
                tailer = _tailer;
                generation = _acceptedStartedAt;
                version = _deliveryEvidenceVersion;
                if (_deliveryDisposed || _deliveryEvidence.Snapshot.State != TerminalSeatDeliveryState.Missing) return;
            }
            if (tailer is null) return;

            TerminalTranscriptObservation observation;
            try
            {
                // Never hold _gate across a native read. Claim revocation, replacement or
                // disposal may clear the capture while the read is suspended.
                observation = await tailer.ObserveTerminalSeatAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                observation = new(TerminalTranscriptReadStatus.Unavailable, TerminalTranscriptVerdict.Unknown);
            }
            lock (_gate)
            {
                if (_deliveryDisposed || version != _deliveryEvidenceVersion
                    || !ReferenceEquals(tailer, _tailer) || generation != _acceptedStartedAt) return;
                if (observation.Status == TerminalTranscriptReadStatus.Unbound) return;
                if (generation is null || observation.Status != TerminalTranscriptReadStatus.Success
                    || string.IsNullOrEmpty(observation.BindingIdentity) || observation.TranscriptRevision < 0)
                {
                    _deliveryEvidence.Invalidate();
                    return;
                }
                _deliveryEvidence.Prepare(new(Guid.NewGuid(), runtimeEpoch, runnerStoreId, this, _sessionId,
                    generation.Value, observation.BindingIdentity, observation.TranscriptRevision));
            }
        }

        internal void CompleteDeliveryWrite(string input)
        {
            lock (_gate) _deliveryEvidence.CompleteWrite(input);
        }

        internal void InvalidateDeliveryEvidence()
        {
            lock (_gate) _deliveryEvidence.Invalidate();
        }

        private RunnerSessionExitedEvent ExitEnvelope(int? exitCode, string reason, long lastSequence, int? exitSignal = null, ProcessStopIntentDto? exitStopIntent = null) =>
            new(_sessionId, exitCode, reason, lastSequence, AcceptedStartedAt: _acceptedStartedAt, ExitSignal: exitSignal, ExitStopIntent: exitStopIntent);

        public RunnerSession(
            Guid sessionId,
            SessionRunnerSettings settings,
            SessionRunnerEventHub events,
            ILogger logger,
            TranscriptClaimRegistry? transcriptClaims = null,
            IProcessLivenessProbe? processLiveness = null)
        {
            _sessionId = sessionId;
            _settings = settings;
            _events = events;
            _logger = logger;
            _transcriptClaims = transcriptClaims;
            _processLiveness = processLiveness ?? new SystemProcessLivenessProbe();
        }

        public DateTime StartedAt => _startedAt;

        public void OnTranscriptClaimRevoked(string path, Guid newOwner)
        {
            lock (_gate) { ClearDeliveryEvidence(preserveComposer: true); _submittedInput.Clear(); }
            _tailer?.NotifyClaimRevoked(path, newOwner);
        }

        /// <summary>CARD-0162: pane id when this session is on the herdr lane.</summary>
        private HerdrPaneSidecar? _retiredHerdrSidecar;
        private HerdrPlacementCoordinator? _herdrPlacement;
        public HerdrPaneChild? LabelChild => _herdrChild as HerdrPaneChild;
        public HerdrPaneSidecar? HerdrLocator => (_herdrChild as HerdrPaneChild)?.Sidecar ?? _retiredHerdrSidecar;
        public string? HerdrPaneId => (_herdrChild as HerdrPaneChild)?.PaneId ?? _retiredHerdrSidecar?.PaneId;

        /// <summary>CARD-0213: <see cref="HerdrPaneOrigins"/> once known.</summary>
        public string? HerdrOrigin => _herdrOrigin;

        /// <summary>CARD-0186 S3: adoption is waiting on herdr.</summary>
        public bool IsPendingHerdr => _pendingReason is not null;

        /// <summary>CARD-0186 S3: sidecar retained while pending (herdr might come back).</summary>
        public HerdrPaneSidecar? PendingSidecar => _pendingSidecar;

        /// <summary>
        /// CARD-0161 / CARD-0164: fold pane.get revision AND the runner content-delta counter into
        /// LastSequence; capture AgentStatus. Herdr's own revision is sticky on 0.8.2 — the
        /// content counter is the real advance signal.
        /// </summary>
        public async Task RefreshHerdrSurfaceAsync(CancellationToken ct)
        {
            if (_herdrChild is not HerdrPaneChild herdr)
                return;

            try
            {
                var (revision, contentSequence, status) = await herdr.RefreshStatusAsync(ct);
                lock (_gate)
                {
                    _lastSequence = Math.Max(_lastSequence, Math.Max(revision, contentSequence));
                }

                if (status is not null)
                    ApplyHerdrAgentStatus(status, DateTime.UtcNow, publishEvent: false);
            }
            catch (Exception ex) when (ex is HerdrApiException or HerdrBackendUnavailableException)
            {
                _logger.LogDebug(ex, "Herdr pane.get refresh failed for session {SessionId}", _sessionId);
            }
        }

        /// <summary>
        /// CARD-0162: update the herdr status cache. <paramref name="publishEvent"/> is true for
        /// pump-driven changes (SSE to server); GET refresh updates the cache silently.
        /// </summary>
        public void ApplyHerdrAgentStatus(string status, DateTime observedAtUtc, bool publishEvent = true)
        {
            string? previous;
            lock (_gate)
            {
                previous = _herdrAgentStatus;
                if (string.Equals(previous, status, StringComparison.Ordinal))
                {
                    // Same value — since does not move (hysteresis).
                    return;
                }

                _herdrAgentStatus = status;
                _herdrAgentStatusSinceUtc = observedAtUtc;
            }

            if (publishEvent)
            {
                _events.Publish(
                    SessionRunnerEventNames.SessionAgentStatus,
                    new RunnerAgentStatusEvent(_sessionId, status, previous, observedAtUtc));
            }
        }

        /// <summary>
        /// CARD-0162 / CARD-0186 S2: §6A evidence bar as a runtime check. Events are triggers only.
        /// OS-pid axis is consulted before any PaneClosed verdict so a herdr restart that left our
        /// child alive is the orphan case (kill by pid, RestartPresumedDead), not a clean close.
        /// Unreachable → no verdict (true). R13: healthy pane + replayed pane_closed → bar passes.
        /// </summary>
        public async Task<bool> VerifyHerdrLivenessAsync(HerdrClient client, CancellationToken ct)
        {
            if (_herdrChild is not HerdrPaneChild herdr || herdr.PaneId is null || herdr.Sidecar is null)
                return true;

            var sidecar = herdr.Sidecar;
            await using var paneLease = _herdrPlacement is null ? null : await _herdrPlacement.LockPaneAsync(sidecar.PaneId, ct);
            try
            {
                try
                {
                    _ = await client.PaneGetAsync(sidecar.PaneId, ct);
                }
                catch (HerdrApiException)
                {
                    CloseHerdrAfterBarFailed(herdr, sidecar);
                    return false;
                }

                if (sidecar.ChildPid is int childPid)
                {
                    var proc = await client.PaneProcessInfoAsync(sidecar.PaneId, ct);
                    var childPresent = proc.ForegroundProcesses?.Any(p => p.Pid == childPid) == true;
                    if (!childPresent)
                    {
                        CloseHerdrAfterBarFailed(herdr, sidecar);
                        return false;
                    }
                }

                // ChildPid null: pane existence alone (weaker bar, stated honestly).
                return true;
            }
            catch (HerdrBackendUnavailableException)
            {
                // Unreachable is never evidence of death.
                return true;
            }
        }

        private void CloseHerdrAfterBarFailed(HerdrPaneChild herdr, HerdrPaneSidecar sidecar)
        {
            if (string.Equals(sidecar.Origin, HerdrPaneOrigins.Attached, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "HerdrOrphanNotOurs: pane {PaneId} session {SessionId} pid {Pid} was OS-alive but the sidecar is attached-origin; dropping sidecar, not killing",
                    sidecar.PaneId, sidecar.SessionId, sidecar.ChildPid);
                herdr.RaiseVerifiedClosed(HerdrExitReasons.RestartPresumedDead);
                return;
            }

            if (sidecar.ChildPid is int pid && _processLiveness.IsAlive(pid, sidecar.LaunchedAtUtc))
            {
                var killed = KillPidBestEffort(pid, StopIntents, sidecar.SessionId, sidecar.AcceptedStartedAt ?? DateTime.MinValue,
                    ProcessStopTarget.Child, sidecar.ChildStartedAtUtc, sidecar.ChildLinuxIdentity, _logger);
                _logger.LogWarning(killed
                    ? "HerdrOrphanedChildKilled: pane {PaneId} session {SessionId} pid {Pid}; kill issued and exit observed"
                    : "HerdrOrphanedChildStopUnconfirmed: pane {PaneId} session {SessionId} pid {Pid}; stop refused, failed or exit unobserved",
                    sidecar.PaneId, sidecar.SessionId, pid);
                if (OperatingSystem.IsLinux() && !killed && _processLiveness.IsAlive(pid, sidecar.LaunchedAtUtc)) return;
                herdr.RaiseVerifiedClosed(HerdrExitReasons.RestartPresumedDead);
                return;
            }

            herdr.RaiseVerifiedClosed(HerdrExitReasons.PaneClosed);
        }

        /// <summary>CARD-0160 herdr lane — shares transcript/input-log machinery with the pty path.</summary>
        public async Task StartHerdrAsync(
            RunnerLaunchRequest request,
            HerdrClient herdrClient,
            Func<IReadOnlyList<HerdrPaneAllocator.LivePane>> liveAntiphonPanes,
            Action onPaneSetChanged,
            HerdrPlacementCoordinator placement,
            Func<string, Guid?, PaneBinding?> findBound,
            CancellationToken ct)
        {
            Directory.CreateDirectory(_settings.SessionLogPath);
            _ansiLogPath = Path.Combine(_settings.SessionLogPath, $"{_sessionId:N}.ansi.log");
            _screen = new TerminalScreen(request.Cols > 0 ? request.Cols : 120, request.Rows > 0 ? request.Rows : 30);
            _onHerdrPaneSetChanged = onPaneSetChanged;
            _herdrPlacement = placement;
            RememberTranscriptBeforeLaunch(request);

            try
            {
                _backend = SessionBackends.Herdr;
                _herdrChild = new HerdrPaneChild(
                    herdrClient, _settings, _logger, liveAntiphonPanes, _processLiveness,
                    placement,
                    findBound) { StopIntents = StopIntents };
                _herdrChild.Exited += exit =>
                {
                    lock (_gate)
                    {
                        if (_status == "Exited") return;
                        _status = "Exited";
                        SealTaskTranscript();
                        _exitCode = exit.ExitCode;
                        _exitSignal = exit.ExitSignal;
                        _exitStopIntent = exit.ExitStopIntent;
                        _exitReason = exit.Reason;
                    }

                    _clientReady.TrySetResult(false);
                    _exited.TrySetResult();
                    _events.Publish(
                        SessionRunnerEventNames.SessionExited,
                        ExitEnvelope(exit.ExitCode, exit.Reason, 0, exit.ExitSignal, exit.ExitStopIntent));
                    _onHerdrPaneSetChanged?.Invoke();
                };

                var started = await _herdrChild.LaunchAsync(request, ct);
                _childPid = started.ChildPid;
                _startedAt = started.ChildStartUtc;
                _herdrOrigin = (_herdrChild as HerdrPaneChild)?.Sidecar?.Origin ?? HerdrPaneOrigins.Launched;
                lock (_gate)
                    _status = "Running";
                _clientReady.TrySetResult(true);

                _events.Publish(
                    SessionRunnerEventNames.SessionStarted,
                    new RunnerSessionStartedEvent(_sessionId, _childPid, _startedAt, _acceptedStartedAt));

                // Same transcript binding as pty — format selected from request.TranscriptFormat
                // (CARD-0187: herdr no longer forces Claude).
                StartTailerFor(request, started.ChildStartUtc);
            }
            catch
            {
                _clientReady.TrySetResult(false);
                if (_herdrChild is not null)
                {
                    try { await _herdrChild.KillAsync(CancellationToken.None); }
                    catch { /* tear-down must not replace the launch exception */ }
                    await _herdrChild.DisposeAsync();
                    _herdrChild = null;
                }

                throw;
            }
        }

        /// <summary>
        /// CARD-0213: bind a pane Antiphon did not launch. Mirrors <see cref="AdoptHerdrAsync"/>
        /// with <c>_adopted = false</c> and a <see cref="SessionRunnerEventNames.SessionStarted"/>
        /// publish, not SessionAdopted.
        /// </summary>
        public async Task AttachHerdrAsync(
            HerdrAttachRequest request,
            HerdrClient herdrClient,
            Func<IReadOnlyList<HerdrPaneAllocator.LivePane>> liveAntiphonPanes,
            Action onPaneSetChanged,
            HerdrPlacementCoordinator placement,
            Func<string, Guid?, PaneBinding?> findBound,
            string? checkout,
            CancellationToken ct)
        {
            Directory.CreateDirectory(_settings.SessionLogPath);
            _ansiLogPath = Path.Combine(_settings.SessionLogPath, $"{_sessionId:N}.ansi.log");
            _screen = new TerminalScreen(120, 30);
            _onHerdrPaneSetChanged = onPaneSetChanged;
            _herdrPlacement = placement;

            try
            {
                _adopted = false;
                _backend = SessionBackends.Herdr;
                _herdrOrigin = HerdrPaneOrigins.Attached;
                _herdrChild = new HerdrPaneChild(
                    herdrClient, _settings, _logger, liveAntiphonPanes, _processLiveness,
                    placement,
                    findBound) { RequiredWorkspacePath = checkout, StopIntents = StopIntents };
                _herdrChild.Exited += exit =>
                {
                    lock (_gate)
                    {
                        if (_status == "Exited") return;
                        _status = "Exited";
                        SealTaskTranscript();
                        _exitCode = exit.ExitCode;
                        _exitSignal = exit.ExitSignal;
                        _exitStopIntent = exit.ExitStopIntent;
                        _exitReason = exit.Reason;
                    }

                    _clientReady.TrySetResult(false);
                    _exited.TrySetResult();
                    _events.Publish(
                        SessionRunnerEventNames.SessionExited,
                        ExitEnvelope(exit.ExitCode, exit.Reason, 0, exit.ExitSignal, exit.ExitStopIntent));
                    _onHerdrPaneSetChanged?.Invoke();
                };

                var attached = await ((HerdrPaneChild)_herdrChild).AttachAsync(request, ct);
                _childPid = attached.Started.ChildPid;
                _startedAt = attached.Started.ChildStartUtc;
                lock (_gate)
                    _status = "Running";
                _clientReady.TrySetResult(true);

                _events.Publish(
                    SessionRunnerEventNames.SessionStarted,
                    new RunnerSessionStartedEvent(_sessionId, _childPid, _startedAt, _acceptedStartedAt));

                StartAttachedTailer(request, attached);
            }
            catch
            {
                _clientReady.TrySetResult(false);
                if (_herdrChild is not null)
                {
                    try { await _herdrChild.KillAsync(CancellationToken.None); }
                    catch { /* tear-down must not replace the attach exception */ }
                    await _herdrChild.DisposeAsync();
                    _herdrChild = null;
                }

                throw;
            }
        }

        /// <summary>
        /// CARD-0213: Grok uses the GUID-located path (offset 0); Claude exact-or-discovery;
        /// Codex discovery. Conversation predates us so resumeLaunch is true (C3 waived).
        /// </summary>
        private void StartAttachedTailer(HerdrAttachRequest request, HerdrAttachResult attached)
        {
            var cwd = attached.Sidecar.Cwd ?? "";
            RetainCheckout(cwd);
            var childStartUtc = attached.Started.ChildStartUtc;
            var format = string.IsNullOrWhiteSpace(request.TranscriptFormat)
                ? TranscriptFormats.Claude
                : request.TranscriptFormat;

            if (string.Equals(format, TranscriptFormats.Grok, StringComparison.OrdinalIgnoreCase)
                && attached.GrokUpdatesPath is { } grokPath)
            {
                SaveSidecar(new TranscriptSidecar
                {
                    SessionId = _sessionId,
                    Cwd = cwd,
                    ChildStartUtc = childStartUtc,
                    ResumeLaunch = true,
                    TranscriptPath = grokPath,
                    How = TranscriptBindMethods.Deterministic,
                    Format = TranscriptFormats.Grok,
                });
                Tailer = new GrokTranscriptTailer(
                    _sessionId, grokPath, _events, _logger, inputLog: _inputLog);
                _tailer.Start();
                return;
            }

            if (string.Equals(format, TranscriptFormats.Codex, StringComparison.OrdinalIgnoreCase))
            {
                SaveSidecar(new TranscriptSidecar
                {
                    SessionId = _sessionId,
                    Cwd = cwd,
                    ChildStartUtc = childStartUtc,
                    ResumeLaunch = true,
                    TranscriptPath = null,
                    How = null,
                    Format = TranscriptFormats.Codex,
                });
                Tailer = new CodexTranscriptTailer(
                    _sessionId, cwd, _events, _logger,
                    claims: _transcriptClaims,
                    inputLog: _inputLog,
                    firstInputUtc: null,
                    childStartUtc: childStartUtc,
                    resumeLaunch: true,
                    sessionsRoot: CodexTranscriptTailer.ResolveSessionsRoot(null),
                    apiErrorTimeZoneId: null,
                    onBound: RecordTranscriptBinding,
                    onUnbound: RecordTranscriptUnbinding);
                _tailer.Start();
                return;
            }

            string? knownPath = null;
            if (!string.IsNullOrEmpty(cwd))
            {
                try
                {
                    var configDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
                    var root = string.IsNullOrWhiteSpace(configDir)
                        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude")
                        : configDir;
                    var candidate = Path.Combine(
                        root,
                        "projects",
                        Uri.EscapeDataString(Path.GetFullPath(cwd)),
                        $"{_sessionId:D}.jsonl");
                    if (File.Exists(candidate))
                        knownPath = candidate;
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
                {
                    _logger.LogDebug(ex, "Could not resolve Claude exact transcript path for attached session {SessionId}", _sessionId);
                }
            }

            SaveSidecar(new TranscriptSidecar
            {
                SessionId = _sessionId,
                Cwd = cwd,
                ChildStartUtc = childStartUtc,
                ResumeLaunch = true,
                TranscriptPath = knownPath,
                How = knownPath is null ? null : TranscriptBindMethods.Exact,
                Format = TranscriptFormats.Claude,
            });
            Tailer = new TranscriptTailer(
                _sessionId, cwd, _events, _logger,
                claims: _transcriptClaims,
                inputLog: _inputLog,
                firstInputUtc: null,
                childStartUtc: childStartUtc,
                resumeLaunch: true,
                knownTranscriptPath: knownPath,
                onBound: RecordTranscriptBinding,
                onUnbound: RecordTranscriptUnbinding,
                knownSessions: new SidecarKnownSessionProbe(_settings.SessionLogPath));
            _tailer.Start();
        }

        private TranscriptSidecar? _previousTranscript;
        private long? _previousTranscriptLength;
        private string? _resumeSourcePath;

        private void RememberTranscriptBeforeLaunch(RunnerLaunchRequest request)
        {
            if (!request.TranscriptEnabled) return;
            var previous = ReadTranscriptSidecar(_settings, _sessionId);
            _previousTranscript = previous?.SealOpenRange();
            if (_previousTranscript is { } closed && !ReferenceEquals(previous, closed))
                SaveSidecar(closed);
            var source = _previousTranscript;
            if (source?.TranscriptPath is null && request.Herdr?.ReusePaneOfSessionId is { } previousSession)
                source = ReadTranscriptSidecar(_settings, previousSession);

            _resumeSourcePath = source?.TranscriptPath;
            _previousTranscriptLength = NativeTranscriptRanges.Length(_resumeSourcePath);
        }

        /// <summary>Shares native tailer selection between pty and herdr launches.</summary>
        private void StartTailerFor(RunnerLaunchRequest request, DateTime childStartUtc)
        {
            if (!request.TranscriptEnabled)
                return;

            var transcriptTailer = request.TranscriptFormat is { } requestedFormat
                ? TryResolveTranscriptTailer(requestedFormat, out var resolvedTailer)
                    ? resolvedTailer
                    : throw new UnsupportedTranscriptFormatException(requestedFormat, SupportedTranscriptFormats)
                : TranscriptTailerKind.Claude;
            if (transcriptTailer == TranscriptTailerKind.Grok)
            {
                // Grok's transcript path is DETERMINISTIC (we pass --session-id and grok
                // honours it — measured 1.0.5, CARD-0080 S1; CARD-0187 K1: the dir exists on
                // herdr before the first prompt), so the sidecar records the bound path up
                // front and none of the Claude discovery/claim machinery runs.
                var updatesPath = GrokTranscriptTailer.ResolveUpdatesPath(
                    request.Env, request.Cwd, _sessionId);
                SaveLaunchSidecar(new TranscriptSidecar
                {
                    SessionId = _sessionId,
                    Cwd = request.Cwd,
                    ChildStartUtc = childStartUtc,
                    ResumeLaunch = IsResumeLaunch(request.Args),
                    TranscriptPath = updatesPath,
                    How = TranscriptBindMethods.Deterministic,
                    Format = TranscriptFormats.Grok,
                }, request);

                Tailer = new GrokTranscriptTailer(
                    _sessionId, updatesPath, _events, _logger, inputLog: _inputLog);
                _tailer.Start();
            }
            else if (transcriptTailer == TranscriptTailerKind.Codex)
            {
                SaveLaunchSidecar(new TranscriptSidecar
                {
                    SessionId = _sessionId,
                    Cwd = request.Cwd,
                    ChildStartUtc = childStartUtc,
                    ResumeLaunch = IsCodexResumeLaunch(request.Args),
                    TranscriptPath = null,
                    How = null,
                    Format = TranscriptFormats.Codex,
                    ApiErrorTimeZoneId = CodexTranscriptTailer.ResolveApiErrorTimeZoneId(request.Env),
                }, request);

                Tailer = new CodexTranscriptTailer(
                    _sessionId, request.Cwd, _events, _logger,
                    claims: _transcriptClaims,
                    inputLog: _inputLog,
                    firstInputUtc: null,
                    childStartUtc: childStartUtc,
                    resumeLaunch: IsCodexResumeLaunch(request.Args),
                    sessionsRoot: CodexTranscriptTailer.ResolveSessionsRoot(request.Env),
                    apiErrorTimeZoneId: CodexTranscriptTailer.ResolveApiErrorTimeZoneId(request.Env),
                    onBound: RecordTranscriptBinding,
                    onUnbound: RecordTranscriptUnbinding);
                _tailer.Start();
            }
            else
            {
                var agentName = FindArgValue(request.Args, "--name");
                var resumeLaunch = IsResumeLaunch(request.Args);
                SaveLaunchSidecar(new TranscriptSidecar
                {
                    SessionId = _sessionId,
                    Cwd = request.Cwd,
                    AgentName = agentName,
                    ChildStartUtc = childStartUtc,
                    ResumeLaunch = resumeLaunch,
                    TranscriptPath = null,
                    How = null,
                }, request);

                Tailer = new TranscriptTailer(
                    _sessionId, request.Cwd, _events, _logger,
                    claims: _transcriptClaims,
                    inputLog: _inputLog,
                    firstInputUtc: null,
                    childStartUtc: childStartUtc,
                    agentName: agentName,
                    resumeLaunch: resumeLaunch,
                    onBound: RecordTranscriptBinding,
                    onUnbound: RecordTranscriptUnbinding,
                    knownSessions: new SidecarKnownSessionProbe(_settings.SessionLogPath),
                    projectsRoot: TranscriptTailer.ResolveProjectsRoot(request.Env));
                _tailer.Start();
            }
        }

        public async Task StartAsync(RunnerLaunchRequest request, PtyHostLauncher launcher,
            string backendRequest, string pipeName, CancellationToken ct)
        {
            Directory.CreateDirectory(_settings.SessionLogPath);
            Directory.CreateDirectory(_settings.PtyHostLogDir);
            RememberTranscriptBeforeLaunch(request);
            _ansiLogPath = Path.Combine(_settings.SessionLogPath, $"{_sessionId:N}.ansi.log");
            _screen = new TerminalScreen(request.Cols, request.Rows);

            try
            {
                _hostPid = await launcher.LaunchDetachedAsync(
                    _sessionId,
                    _settings.PtyHostManifestDir,
                    hostLogFile: Path.Combine(_settings.PtyHostLogDir, $"{_sessionId:N}.log"),
                    pipeName: pipeName,
                    launchTimeout: TimeSpan.FromSeconds(_settings.PtyHostLaunchTimeoutSec),
                    lingerTtl: TimeSpan.FromHours(_settings.PtyHostLingerHours),
                    ringCapChars: Math.Max(1, _settings.ReplayBufferMaxChars),
                    // Carry the runtime's frozen effective request, including explicit empty.
                    ptyBackend: backendRequest,
                    custodyStoreRoot: _custodyLedger?.Store.Root,
                    // CARD-0604 D-17: the runner's probe result, which PrepareStart has already
                    // required to equal this binding's backend -- so the binding is the same
                    // answer, reachable from inside the per-session state.
                    custodyBackend: VerificationBinding?.Backend,
                    acceptedStartedAt: _acceptedStartedAt,
                    ct: ct);

                using (var host = System.Diagnostics.Process.GetProcessById(_hostPid))
                    _hostStartTimeUtc = host.StartTime.ToUniversalTime();
                var linuxCustodyHost = VerificationBinding?.Backend == VerificationCustodyBackends.LinuxCgroup
                    ? LinuxProcessIdentity.TryRead(_hostPid)
                        ?? throw new VerificationCustodyException("verification_custody_identity_mismatch")
                    : null;
                if (_pwshCache is { } pwshCache)
                    Antiphon.Hosting.PwshPrivateCache.AssignOwner(pwshCache, _hostPid, _hostStartTimeUtc);
                // CARD-1653 S2: the peer must be the host this launch spawned (proven by spawn), so a
                // refusal tears that host down below and Launch never reaches the peer.
                var policy = PeerPolicy(_hostPid, _hostStartTimeUtc, _processLiveness);
                PtyHostPeerPolicy.ConnectPolicyObserver.Value?.Invoke(policy);
                try
                {
                    _client = await PtyHostClient.ConnectAsync(
                        pipeName,
                        TimeSpan.FromSeconds(_settings.PtyHostConnectTimeoutSec),
                        ct, policy);
                }
                catch (PtyHostPeerRefusedException)
                {
                    _logger.LogWarning("pty_host_peer_mismatch: launch refused for session {SessionId}", _sessionId);
                    throw;
                }
                // CARD-1653 (G2): Launch carries the session's environment and its secrets, so it
                // goes only to a peer whose hello names this session, carries a host instance and
                // is still waiting for launch. Custody checks its own binding below. A refusal tears
                // down the host this launch spawned (proven by spawn) and names the session only.
                if (VerificationBinding is null && !HelloIsFreshHostForThisSession(_client.Hello, _sessionId))
                {
                    _logger.LogWarning("pty_host_identity_mismatch: launch refused for session {SessionId}", _sessionId);
                    throw new PtyHostIdentityRefusedException(PtyHostIdentityRefusedException.MismatchCode);
                }
                _client.OnOutput += HandleOutput;
                _client.OnExited += HandleExited;
                _client.OnDisconnected += HandleDisconnected;

                if (VerificationBinding is { } binding)
                {
                    using var hostProcess = System.Diagnostics.Process.GetProcessById(_hostPid);
                    if (_client.Hello.SessionId != _sessionId || _client.Hello.HostInstanceId is not { } hostInstance
                        || _client.Hello.Features?.Contains("verificationCustodyV1") != true
                        || (OperatingSystem.IsLinux() && binding.Backend == VerificationCustodyBackends.LinuxCgroup &&
                            _client.Hello.Features?.Contains(LinuxPlacementLaunch.Feature) != true))
                        throw new VerificationCustodyException("verification_custody_unsupported_backend");
                    _custodyLedger!.RecordConnectedHost(binding,
                        new(hostInstance, _hostPid, hostProcess.StartTime.ToUniversalTime())
                        {
                            LinuxIdentity = linuxCustodyHost,
                        });
                }

                _linuxTrackedLaunchMayHaveBeenSent = OperatingSystem.IsLinux() &&
                    VerificationBinding?.Backend == VerificationCustodyBackends.LinuxCgroup;
                var launched = await _client.LaunchAsync(
                    new LaunchMessage(
                        request.Exe,
                        request.Args,
                        request.Env,
                        request.Cwd,
                        request.Cols,
                        request.Rows,
                        request.MemoryLimitMb,
                        request.TranscriptEnabled,
                        _ansiLogPath,
                        GrokRulesReceipt, VerificationBinding, _custodyLedger?.Store.StoreId,
                        request.AcceptedStartedAt),
                    ct);

                _childPid = launched.ChildPid;
                _startedAt = launched.ChildStartTimeUtc;
                lock (_gate)
                {
                    _status = "Running";
                }
                _clientReady.TrySetResult(true);

                _events.Publish(
                    SessionRunnerEventNames.SessionStarted,
                    new RunnerSessionStartedEvent(_sessionId, _childPid, _startedAt, _acceptedStartedAt));

                if (await _client.AttachAsync(0, ct) is { } resync)
                {
                    // Impossible on a fresh host (nothing can have left the ring yet) — but if it
                    // ever happens, the ansi log still has everything; log and continue live.
                    _logger.LogWarning(
                        "Fresh session {SessionId} answered attach with resync ({First}..{Last})",
                        _sessionId, resync.FirstAvailableSeq, resync.LastSeq);
                    await _client.AttachAsync(resync.LastSeq, ct);
                }

                StartTailerFor(request, _startedAt);
            }
            catch
            {
                // Never leave an orphaned empty host behind a failed start.
                _clientReady.TrySetResult(false);
                TearDownFailedLaunch();
                throw;
            }
            finally { _launchFinished.TrySetResult(); }
        }

        /// <summary>
        /// CARD-0086: kill the host a failed <see cref="StartAsync"/> spawned. DisposeAsync is
        /// detach-not-kill (pty-host split); this is the runner analogue of
        /// <c>AgentSessionService.KillAndDisposeAsync</c>. Never throws — a kill failure must
        /// not replace the launch exception. Double-kill is harmless.
        /// </summary>
        /// <summary>
        /// CARD-1793: the runner's own XDG_CACHE_HOME would be shared by every agent's pwsh. Each
        /// pty-host session gets its own cache unless the launch names one; the host owns it once
        /// its pid and start time are known, and the session's exit deletes it.
        /// </summary>
        internal RunnerLaunchRequest WithPwshCache(RunnerLaunchRequest request)
        {
            var env = request.Env ?? new Dictionary<string, string>();
            if (env.Keys.Any(key => string.Equals(key, Antiphon.Hosting.PwshPrivateCache.VariableName, StringComparison.OrdinalIgnoreCase)))
                return request;
            _pwshCache = Antiphon.Hosting.PwshPrivateCache.CreateOwned("session-" + _sessionId.ToString("N"), Environment.ProcessId);
            var withCache = new Dictionary<string, string>(env, StringComparer.Ordinal)
            {
                [Antiphon.Hosting.PwshPrivateCache.VariableName] = _pwshCache,
            };
            return request with { Env = withCache };
        }

        internal string? PwshCacheDirectory => _pwshCache;

        internal void ReleasePwshCache()
        {
            if (Interlocked.Exchange(ref _pwshCache, null) is { } directory)
                Antiphon.Hosting.PwshPrivateCache.DeleteOwned(directory);
        }

        public void TearDownFailedLaunch()
        {
            if (_hostPid <= 0 || _linuxTrackedLaunchMayHaveBeenSent)
                return;

            try
            {
                KillHostIfStillOurs();
            }
            catch
            {
                // Already gone / pid reuse / access denied.
            }
        }

        /// <summary>
        /// Re-attach to a host that survived a runner restart. Rebuilds runner-side interpretation
        /// (screen, live buffer) from the ansi log tail, resumes live streaming at the host's
        /// sequence, and - if the child exited while the runner was down - publishes the missed
        /// SessionExited and acks Shutdown. Returns true if the session is still running.
        /// </summary>
        public async Task<bool> AdoptAsync(PtyHostManifest manifest, IProcessLivenessProbe probe, CancellationToken ct)
        {
            try { return await AdoptCoreAsync(manifest, probe, ct); }
            finally { _launchFinished.TrySetResult(); }
        }

        private async Task<bool> AdoptCoreAsync(PtyHostManifest manifest, IProcessLivenessProbe probe, CancellationToken ct)
        {
            RetainCheckout(manifest.Cwd ?? TranscriptSidecar.TryLoad(TranscriptSidecar.PathFor(_settings.SessionLogPath, _sessionId))?.Cwd);
            if (manifest.GrokRulesReceipt is { } receipt
                && await new GrokRulesFileStore(_settings.SessionLogPath, _settings.GrokRules)
                    .VerifyAsync(_sessionId, receipt, ct))
                GrokRulesReceipt = receipt;
            _hostPid = manifest.HostPid;
            _hostStartTimeUtc = null;
            _childPid = manifest.ChildPid;
            _adopted = true;
            _startedAt = manifest.ChildStartTimeUtc ?? manifest.CreatedAtUtc;
            _ansiLogPath = manifest.AnsiLogPath
                ?? Path.Combine(_settings.SessionLogPath, $"{_sessionId:N}.ansi.log");
            _screen = new TerminalScreen(
                manifest.Cols > 0 ? manifest.Cols : 120,
                manifest.Rows > 0 ? manifest.Rows : 30);

            // CARD-1653 S2: a host launched before Owned keeps its /tmp path and gets the same checks.
            // No setting may throw here (D-1): this runs before the proof, and a throw would reach the
            // sweep arm that kills. A setting that names no directory is not the legacy comparison.
            if (_settings.PtyHostSocketDirMode == PtyHostSocketDirMode.Owned && OperatingSystem.IsLinux()
                && _settings.TryResolvePtyHostSocketDir(out var ownedDir)
                && !string.Equals(Path.GetDirectoryName(manifest.PipeName), ownedDir, StringComparison.Ordinal))
                _logger.LogInformation("pty_host_legacy_socket_path: session {SessionId}", _sessionId);
            var policy = PeerPolicy(manifest.HostPid, manifest.HostStartTimeUtc, probe);
            PtyHostPeerPolicy.ConnectPolicyObserver.Value?.Invoke(policy);
            try
            {
                _client = await PtyHostClient.ConnectAsync(manifest.PipeName, TimeSpan.FromSeconds(5), ct, policy);
            }
            catch (PtyHostPeerRefusedException)
            {
                _logger.LogWarning("pty_host_peer_mismatch: adoption refused for session {SessionId}", _sessionId);
                throw;
            }
            // CARD-1636: the pipe name is not a peer identity. Custody adoption compares the
            // binding below; every other host must name this session and, when its manifest
            // recorded one, this host instance. The log names the session only, never the ids
            // the peer claimed.
            if (VerificationBinding is null && !HelloNamesManifestHost(_client.Hello, manifest))
            {
                _logger.LogWarning("pty_host_identity_mismatch: adoption refused for session {SessionId}", _sessionId);
                throw new PtyHostIdentityRefusedException(PtyHostIdentityRefusedException.MismatchCode);
            }
            if (OperatingSystem.IsLinux())
            {
                using var connectedHost = System.Diagnostics.Process.GetProcessById(_hostPid);
                _hostStartTimeUtc = connectedHost.StartTime.ToUniversalTime();
            }
            if (VerificationBinding is { } binding)
            {
                var identity = manifest.VerificationHost
                    ?? throw new VerificationCustodyException("verification_custody_identity_mismatch");
                _custodyLedger!.RequireHost(binding, identity);
                if (_client.Hello.SessionId != binding.Generation.SessionId
                    || _client.Hello.HostInstanceId != identity.HostInstanceId
                    || _client.Hello.Features?.Contains("verificationCustodyV1") != true)
                    throw new VerificationCustodyException("verification_custody_identity_mismatch");
            }
            var runnerVersion = RunnerBuildIdentity.Resolve().InformationalVersion;
            if (!string.Equals(_client.Hello.HostVersion, runnerVersion, StringComparison.Ordinal))
            {
                _logger.LogInformation(
                    "Adopted pty-host for session {SessionId} was built as {HostVersion}, while this session runner is {RunnerVersion}",
                    _sessionId, _client.Hello.HostVersion, runnerVersion);
            }
            _client.OnOutput += HandleOutput;
            _client.OnExited += HandleExited;
            _client.OnDisconnected += HandleDisconnected;

            var status = await _client.GetStatusAsync(ct);
            _childPid = status.ChildPid ?? _childPid;
            RebuildInterpretationFromAnsiLog(status.LastSeq);

            if (status.Status == PtyHostStatus.Exited)
            {
                // HandleExited publishes the missed event and acks Shutdown.
                HandleExited(new ExitedMessage(status.ExitCode, status.ExitReason ?? "Unknown", status.LastSeq, status.ExitSignal, status.ExitStopIntent));
                return false;
            }

            lock (_gate)
            {
                _status = "Running";
            }

            var attachAt = status.LastSeq;
            for (var attempt = 0; ; attempt++)
            {
                if (await _client.AttachAsync(attachAt, ct) is not { } resync)
                    break;

                // Output flooded past the ring between Status and Attach; the ansi log has it all.
                if (attempt >= 3)
                    throw new InvalidOperationException(
                        $"Session {_sessionId}: attach kept resyncing (ring {resync.FirstAvailableSeq}..{resync.LastSeq}).");
                RebuildInterpretationFromAnsiLog(resync.LastSeq);
                attachAt = resync.LastSeq;
            }

            _clientReady.TrySetResult(true);
            _events.Publish(
                SessionRunnerEventNames.SessionAdopted,
                new RunnerSessionAdoptedEvent(_sessionId, _childPid, _startedAt, status.LastSeq, _acceptedStartedAt));

            if (manifest.TranscriptEnabled
                && (VerificationBinding is null || _custodyLedger!.ReadFinal(VerificationBinding) is null))
            {
                // Re-tail the file we already knew about instead of re-running discovery: after a
                // restart the input log is empty, so nothing could prove ownership of a candidate,
                // and the heuristic that used to fill that gap is what bound an agent to the
                // operator's own conversation (CARD-0006).
                var sidecar = TranscriptSidecar.TryLoad(
                    TranscriptSidecar.PathFor(_settings.SessionLogPath, _sessionId));
                var cwd = manifest.Cwd ?? sidecar?.Cwd ?? "";
                RestoreTailerFromSidecar(sidecar, cwd, manifest.ChildStartTimeUtc ?? sidecar?.ChildStartUtc);
            }

            return true;
        }

        // A manifest written before hosts recorded their instance id is matched on the session
        // alone, so a host that outlived the upgrade is not refused and killed on adoption.
        private bool HelloNamesManifestHost(HelloAckMessage hello, PtyHostManifest manifest) =>
            hello.SessionId == _sessionId && manifest.SessionId == _sessionId
            && (manifest.HostInstanceId is not { } hostInstance || hello.HostInstanceId == hostInstance);

        /// <summary>Persists the transcript binding so the next runner re-tails it without guessing.</summary>
        internal void RecordTranscriptBinding(string transcriptPath, string how)
        {
            lock (_gate)
            {
                ClearDeliveryEvidence(preserveComposer: true);
                _submittedInput.Clear();
                var current = _sidecar ?? new TranscriptSidecar { SessionId = _sessionId, ChildStartUtc = _startedAt };
                var persistedHow = how == TranscriptBindMethods.Sidecar
                    && current.TranscriptPath is { } existing
                    && string.Equals(existing, transcriptPath, StringComparison.OrdinalIgnoreCase)
                    && current.How is not null
                        ? current.How
                        : how;
                var bound = current with { TranscriptPath = transcriptPath, How = persistedHow };
                SaveSidecar(bound.WithNativeConversation(_acceptedStartedAt ?? _startedAt));
            }
        }

        internal void RecordTranscriptUnbinding()
        {
            lock (_gate)
            {
                ClearDeliveryEvidence(preserveComposer: true);
                _submittedInput.Clear();
                var current = _sidecar ?? new TranscriptSidecar { SessionId = _sessionId, ChildStartUtc = _startedAt };
                SaveSidecar(current.SealOpenRange() with { TranscriptPath = null, How = null });
            }
        }

        internal void SaveLaunchSidecar(TranscriptSidecar sidecar, RunnerLaunchRequest request)
        {
            lock (_gate)
            {
                var previous = _previousTranscript ?? _sidecar ?? ReadTranscriptSidecar(_settings, _sessionId);
                var launch = sidecar with
                {
                    TaskConversations = previous?.SealOpenRange().TaskConversations,
                    ResumePath = _resumeSourcePath ?? previous?.TranscriptPath,
                    ResumeStartOffset = _previousTranscriptLength ?? NativeTranscriptRanges.Length(previous?.TranscriptPath),
                    ChildExited = _status == "Exited",
                };
                SaveSidecar(launch.WithTaskLaunch(request, _acceptedStartedAt ?? _startedAt));
            }
        }

        internal void SealTaskRange(RunnerTranscriptRangeRequest request)
        {
            if (_sidecar is { TaskConversations.Count: > 0 } current
                && current.TaskConversations[^1] is { EndOffset: null } owner
                && owner.TaskId == request.TaskId && owner.Attempt == request.Attempt && owner.RangeId == request.RangeId)
                SaveSidecar(current.SealOpenRange() with { TaskSettled = true });
        }

        internal void RecordTaskHandoff(RunnerTaskLaunch task)
        {
            var current = _sidecar;
            if (current is null) return;
            var next = current.Handoff(task, _acceptedStartedAt ?? _startedAt);
            if (!ReferenceEquals(current, next))
                SaveSidecar(next);
        }

        private void SealTaskTranscript()
        {
            if (_sidecar is { TaskConversations.Count: > 0 } current)
                SaveSidecar(current.SealOpenRange() with { ChildExited = true });
        }

        private static TranscriptSidecar? ReadTranscriptSidecar(SessionRunnerSettings settings, Guid sessionId) =>
            TranscriptSidecar.TryLoad(TranscriptSidecar.PathFor(settings.SessionLogPath, sessionId));

        private void SaveSidecar(TranscriptSidecar sidecar)
        {
            _sidecar = sidecar with { UpdatedAtUtc = DateTime.UtcNow };
            try
            {
                _sidecar.SaveAtomic(TranscriptSidecar.PathFor(_settings.SessionLogPath, _sessionId));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort: losing the sidecar costs this session its no-guess restart path, not
                // its transcript. It is never a reason to fail a launch.
                _logger.LogWarning(ex, "Could not write the transcript sidecar for session {SessionId}", _sessionId);
            }
        }

        private static string? FindArgValue(IReadOnlyList<string> args, string name)
        {
            for (var i = 0; i < args.Count; i++)
            {
                if (args[i] == name && i + 1 < args.Count)
                    return args[i + 1];
                if (args[i].StartsWith(name + "=", StringComparison.Ordinal))
                    return args[i][(name.Length + 1)..];
            }

            return null;
        }

        // --resume/--continue replay a conversation whose records legitimately predate this launch,
        // which is exactly what rule C3 would otherwise reject.
        /// <summary>
        /// Codex's own resume vocabulary: <c>codex resume</c> / <c>codex fork</c> (subcommands, not
        /// flags — <c>codex --help</c>, 0.147.0). Deliberately separate from
        /// <see cref="IsResumeLaunch"/>: Codex's <c>-c</c> is <c>--config</c>, not <c>--continue</c>,
        /// so reusing the Claude predicate would waive C3 on every configured launch.
        /// </summary>
        private static bool IsCodexResumeLaunch(IReadOnlyList<string> args) =>
            args.Any(a => a is "resume" or "fork");

        private static bool IsResumeLaunch(IReadOnlyList<string> args) =>
            args.Any(a =>
                a is "--resume" or "-r" or "--continue" or "-c"
                || a.StartsWith("--resume=", StringComparison.Ordinal));

        /// <summary>
        /// Registers a session whose host is gone: the fate is whatever the manifest recorded
        /// (a real exit while the runner was down, or ProcessVanished when the host died cold).
        /// Publishes the missed SessionExited so late subscribers reconcile off the registry.
        /// </summary>
        public static RunnerSession CreateAdoptedExited(
            PtyHostManifest manifest,
            SessionRunnerSettings settings,
            SessionRunnerEventHub events,
            ILogger logger,
            ProcessStopIntentDto? liveHostStop = null)
        {
            var session = new RunnerSession(manifest.SessionId, settings, events, logger)
            {
                _sidecar = ReadTranscriptSidecar(settings, manifest.SessionId),
                CheckoutPath = RunnerWorkspaceService.TryResolveFinal(manifest.Cwd ?? TranscriptSidecar.TryLoad(TranscriptSidecar.PathFor(settings.SessionLogPath, manifest.SessionId))?.Cwd ?? ""),
                _hostPid = manifest.HostPid,
                _childPid = manifest.ChildPid,
                _startedAt = manifest.ChildStartTimeUtc ?? manifest.CreatedAtUtc,
                _ansiLogPath = manifest.AnsiLogPath,
                _adopted = true,
                _status = "Exited",
                _exitCode = manifest.ExitCode,
                _exitSignal = manifest.ExitSignal,
                _exitStopIntent = liveHostStop ?? ProcessStopIntent.Recovered(manifest.ExitStopIntent)
                    ?? (manifest.AcceptedStartedAt is { } gen ? ProcessStopIntentStore.ReadRecovered(
                        Path.Combine(settings.SessionLogPath, "pty-hosts", "stop-intents"), manifest.SessionId, gen) : null),
                _exitReason = manifest.ExitReason ?? "ProcessVanished",
                _acceptedStartedAt = manifest.AcceptedStartedAt is { } accepted
                    ? SessionGeneration.Normalize(accepted) : null,
            };
            session.SealTaskTranscript();
            session._clientReady.TrySetResult(false);
            session._exited.TrySetResult();
            session._launchFinished.TrySetResult();

            events.Publish(
                SessionRunnerEventNames.SessionExited,
                session.ExitEnvelope(session._exitCode, session._exitReason, 0, session._exitSignal, session._exitStopIntent));
            return session;
        }

        /// <summary>
        /// A live pty host this runner observed but did not adopt: a workspace ownership conflict
        /// or (CARD-1653) a peer that did not prove the manifest's identity. Listed as Starting +
        /// Adopted with the reason in Pending, no client, the host left running and its manifest
        /// retained. Only the identity and peer reasons are released by the vanish sweep.
        /// </summary>
        public static RunnerSession CreatePendingConflict(PtyHostManifest manifest,
            SessionRunnerSettings settings, SessionRunnerEventHub events, ILogger logger, string pendingReason)
        {
            var session = new RunnerSession(manifest.SessionId, settings, events, logger)
            {
                _sidecar = ReadTranscriptSidecar(settings, manifest.SessionId),
                CheckoutPath = RunnerWorkspaceService.TryResolveFinal(manifest.Cwd ?? ""),
                _hostPid = manifest.HostPid, _childPid = manifest.ChildPid,
                _hostStartTimeUtc = manifest.HostStartTimeUtc,
                _startedAt = manifest.ChildStartTimeUtc ?? manifest.CreatedAtUtc,
                _adopted = true, _status = "Starting", _pendingReason = pendingReason,
                _acceptedStartedAt = manifest.AcceptedStartedAt,
                _retainedHostStartTimeUtc = manifest.HostStartTimeUtc,
                _retainedManifestPath = PtyHostManifest.PathFor(settings.PtyHostManifestDir, manifest.SessionId),
            };
            session._clientReady.TrySetResult(false);
            session._launchFinished.TrySetResult();
            return session;
        }

        public static RunnerSession CreateAdoptedHerdrExited(
            HerdrPaneSidecar sidecar,
            SessionRunnerSettings settings,
            SessionRunnerEventHub events,
            ILogger logger,
            string reason)
        {
            var session = new RunnerSession(sidecar.SessionId, settings, events, logger)
            {
                _sidecar = ReadTranscriptSidecar(settings, sidecar.SessionId),
                CheckoutPath = RunnerWorkspaceService.TryResolveFinal(sidecar.Cwd ?? ""),
                _childPid = sidecar.ChildPid,
                _startedAt = sidecar.LaunchedAtUtc,
                _adopted = true,
                _status = "Exited",
                _exitCode = null,
                _exitReason = reason,
                _backend = SessionBackends.Herdr,
                _retiredHerdrSidecar = sidecar,
                _herdrOrigin = sidecar.Origin ?? HerdrPaneOrigins.Launched,
                _acceptedStartedAt = sidecar.AcceptedStartedAt is { } accepted
                    ? SessionGeneration.Normalize(accepted) : null,
            };
            session.SealTaskTranscript();
            session._clientReady.TrySetResult(false);
            session._exited.TrySetResult();
            events.Publish(
                SessionRunnerEventNames.SessionExited,
                session.ExitEnvelope(null, reason, 0));
            return session;
        }

        /// <summary>
        /// CARD-0186 S3 R6: herdr unreachable at runner restart and the sidecar's child is still
        /// OS-alive. Listed as Starting + Adopted with Pending=HerdrUnreachable; sidecar retained.
        /// </summary>
        public static RunnerSession CreatePendingHerdr(
            HerdrPaneSidecar sidecar,
            SessionRunnerSettings settings,
            SessionRunnerEventHub events,
            ILogger logger,
            IProcessLivenessProbe processLiveness,
            HerdrPlacementCoordinator? placement = null,
            string pendingReason = HerdrPendingReasons.Unreachable)
        {
            return new RunnerSession(sidecar.SessionId, settings, events, logger, processLiveness: processLiveness)
            {
                _sidecar = ReadTranscriptSidecar(settings, sidecar.SessionId),
                CheckoutPath = RunnerWorkspaceService.TryResolveFinal(sidecar.Cwd ?? ""),
                _childPid = sidecar.ChildPid,
                _startedAt = sidecar.LaunchedAtUtc,
                _adopted = true,
                _status = "Starting",
                _backend = SessionBackends.Herdr,
                _pendingReason = pendingReason,
                _pendingSidecar = sidecar,
                _herdrPlacement = placement,
                _herdrOrigin = sidecar.Origin ?? HerdrPaneOrigins.Launched,
                _acceptedStartedAt = sidecar.AcceptedStartedAt is { } accepted
                    ? SessionGeneration.Normalize(accepted) : null,
            };
        }

        /// <summary>
        /// CARD-0186 S3: a pending session reached a death verdict (R2–R5 / R7). Sidecar deletion
        /// is the caller's job so the bar's orphan-kill side effects stay in one place.
        /// </summary>
        public bool CompletePendingAsExited(string reason, int? exitCode = null)
        {
            lock (_gate)
            {
                if (_status == "Exited")
                    return false;
                _status = "Exited";
                SealTaskTranscript();
                _exitCode = exitCode;
                _exitReason = reason;
                _pendingReason = null;
            }

            _clientReady.TrySetResult(false);
            _exited.TrySetResult();
            _events.Publish(
                SessionRunnerEventNames.SessionExited,
                ExitEnvelope(exitCode, reason, 0));
            return true;
        }

        /// <summary>
        /// CARD-0186 S3: stamp <see cref="RunnerSessionDto.HerdrVerifiedAtUtc"/> only on a
        /// positive bar pass. Unreachable / pending / not-herdr never stamp — "I could not ask"
        /// is not evidence of liveness.
        /// </summary>
        public async Task<bool> TryStampHerdrVerifiedAsync(HerdrClient client, CancellationToken ct)
        {
            if (_pendingReason is not null)
                return false;
            if (_herdrChild is not HerdrPaneChild herdr || herdr.PaneId is null || herdr.Sidecar is null)
                return false;

            await using var paneLease = _herdrPlacement is null ? null : await _herdrPlacement.LockPaneAsync(herdr.PaneId, ct);

            var sidecar = herdr.Sidecar;
            try
            {
                try
                {
                    _ = await client.PaneGetAsync(sidecar.PaneId, ct);
                }
                catch (HerdrApiException)
                {
                    CloseHerdrAfterBarFailed(herdr, sidecar);
                    return false;
                }

                if (sidecar.ChildPid is int childPid)
                {
                    var proc = await client.PaneProcessInfoAsync(sidecar.PaneId, ct);
                    var childPresent = proc.ForegroundProcesses?.Any(p => p.Pid == childPid) == true;
                    if (!childPresent)
                    {
                        CloseHerdrAfterBarFailed(herdr, sidecar);
                        return false;
                    }
                }

                lock (_gate)
                    _herdrVerifiedAtUtc = DateTime.UtcNow;
                return true;
            }
            catch (HerdrBackendUnavailableException)
            {
                return false;
            }
        }

        /// <summary>Re-attach a surviving herdr pane after a runner restart (CARD-0160 §6A positive arm).</summary>
        public async Task AdoptHerdrAsync(
            HerdrPaneSidecar sidecar,
            HerdrClient client,
            Action onPaneSetChanged,
            HerdrPlacementCoordinator placement,
            Func<string, Guid?, PaneBinding?> findBound,
            CancellationToken ct,
            Func<Task>? beforePublication = null)
        {
            if (sidecar.GrokRulesReceipt is { } receipt
                && await new GrokRulesFileStore(_settings.SessionLogPath, _settings.GrokRules)
                    .VerifyAsync(_sessionId, receipt, ct))
                GrokRulesReceipt = receipt;
            _adopted = true;
            _backend = SessionBackends.Herdr;
            RetainCheckout(sidecar.Cwd);
            if (_acceptedStartedAt is null)
                BindAcceptedGeneration(sidecar.AcceptedStartedAt);
            var herdrChild = new HerdrPaneChild(
                client,
                _settings,
                _logger,
                liveAntiphonPanes: () => Array.Empty<HerdrPaneAllocator.LivePane>(),
                _processLiveness,
                placement,
                findBound) { StopIntents = StopIntents };
            // Re-bind the existing pane without re-launching: reconstruct the child's identity fields.
            await herdrChild.AttachExistingAsync(sidecar, ct);
            herdrChild.Exited += exit =>
            {
                lock (_gate)
                {
                    if (_status == "Exited") return;
                    _status = "Exited";
                    SealTaskTranscript();
                    _exitCode = exit.ExitCode;
                    _exitSignal = exit.ExitSignal;
                        _exitStopIntent = exit.ExitStopIntent;
                    _exitReason = exit.Reason;
                }

                _clientReady.TrySetResult(false);
                _exited.TrySetResult();
                _events.Publish(
                    SessionRunnerEventNames.SessionExited,
                    ExitEnvelope(exit.ExitCode, exit.Reason, 0, exit.ExitSignal, exit.ExitStopIntent));
                _onHerdrPaneSetChanged?.Invoke();
            };
            if (beforePublication is not null)
                await beforePublication();
            lock (_gate)
            {
                _childPid = sidecar.ChildPid;
                _startedAt = sidecar.LaunchedAtUtc;
                _herdrOrigin = sidecar.Origin ?? HerdrPaneOrigins.Launched;
                _onHerdrPaneSetChanged = onPaneSetChanged;
                _herdrPlacement = placement;
                _herdrChild = herdrChild;
                _pendingReason = null;
                _pendingSidecar = null;
                _status = "Running";
            }
            _clientReady.TrySetResult(true);
            _events.Publish(
                SessionRunnerEventNames.SessionAdopted,
                new RunnerSessionAdoptedEvent(_sessionId, _childPid, _startedAt, LastSequence: 0, _acceptedStartedAt));

            // Re-tail via existing TranscriptSidecar if present — format from the sidecar, not Claude.
            var transcript = TranscriptSidecar.TryLoad(TranscriptSidecar.PathFor(_settings.SessionLogPath, _sessionId));
            if (transcript is not null)
            {
                RestoreTailerFromSidecar(
                    transcript,
                    transcript.Cwd ?? sidecar.Cwd ?? "",
                    transcript.ChildStartUtc ?? sidecar.LaunchedAtUtc);
            }
        }

        /// <summary>
        /// CARD-0187: the pty adopt switch, extracted so herdr re-adopt restores Grok/Codex too.
        /// No sidecar / no path ⇒ Claude discovery under sidecar rules (same as pty).
        /// </summary>
        private void RestoreTailerFromSidecar(TranscriptSidecar? sidecar, string cwd, DateTime? childStartUtc)
        {
            if (string.Equals(sidecar?.Format, TranscriptFormats.Grok, StringComparison.OrdinalIgnoreCase))
            {
                _sidecar = sidecar;
                var updatesPath = sidecar!.TranscriptPath
                    ?? GrokTranscriptTailer.ResolveUpdatesPath(null, cwd, _sessionId);
                Tailer = new GrokTranscriptTailer(
                    _sessionId, updatesPath, _events, _logger, inputLog: _inputLog);
                _tailer.Start();
                return;
            }

            if (string.Equals(sidecar?.Format, TranscriptFormats.Codex, StringComparison.OrdinalIgnoreCase))
            {
                _sidecar = sidecar;
                Tailer = new CodexTranscriptTailer(
                    _sessionId, cwd, _events, _logger,
                    claims: _transcriptClaims,
                    inputLog: _inputLog,
                    firstInputUtc: sidecar!.FirstInputAtUtc,
                    childStartUtc: childStartUtc ?? sidecar!.ChildStartUtc,
                    resumeLaunch: sidecar!.ResumeLaunch,
                    knownTranscriptPath: sidecar.TranscriptPath,
                    apiErrorTimeZoneId: sidecar.ApiErrorTimeZoneId,
                    onBound: RecordTranscriptBinding,
                    onUnbound: RecordTranscriptUnbinding);
                _tailer.Start();
                return;
            }

            _sidecar = sidecar ?? new TranscriptSidecar
            {
                SessionId = _sessionId,
                Cwd = cwd,
                ChildStartUtc = childStartUtc,
            };

            Tailer = new TranscriptTailer(
                _sessionId, cwd, _events, _logger,
                claims: _transcriptClaims,
                inputLog: _inputLog,
                firstInputUtc: sidecar?.FirstInputAtUtc,
                childStartUtc: childStartUtc ?? sidecar?.ChildStartUtc,
                agentName: sidecar?.AgentName,
                resumeLaunch: sidecar?.ResumeLaunch ?? false,
                knownTranscriptPath: sidecar?.TranscriptPath,
                onBound: RecordTranscriptBinding,
                onUnbound: RecordTranscriptUnbinding,
                knownSessions: new SidecarKnownSessionProbe(_settings.SessionLogPath));
            _tailer.Start();
        }

        private void RebuildInterpretationFromAnsiLog(long lastSeq)
        {
            // ReadAnsiLog already bounds itself to ReplayBufferMaxChars.
            var replay = ReadAnsiLog();

            lock (_gate)
            {
                _liveBuffer.Clear();
                _liveBuffer.Append(replay);
                _screen?.Feed(replay);
                _lastSequence = Math.Max(_lastSequence, lastSeq);
                _ptyContentEpoch++;
            }
        }

        /// <summary>
        /// Evict from the front so the runner's mirror of the session stays bounded — the pty-host
        /// bounds its own ring the same way and to the same cap (see <c>HostSession</c>). Without
        /// this the mirror grew for the life of the session, and every snapshot payload built from
        /// it grew with it. Trimming only once the buffer is over twice the cap amortises the
        /// memmove to roughly one per <c>cap</c> chars appended instead of one per chunk.
        /// Caller must hold <see cref="_gate"/>.
        /// </summary>
        private void TrimLiveBuffer()
        {
            var cap = Math.Max(1, _settings.ReplayBufferMaxChars);
            if (_liveBuffer.Length > cap * 2L)
                _liveBuffer.Remove(0, _liveBuffer.Length - cap);
        }

        internal ITranscriptTailer? Tailer
        {
            get => _tailer;
            private set
            {
                lock (_gate)
                {
                    if (!ReferenceEquals(_tailer, value))
                    {
                        ClearDeliveryEvidence(preserveComposer: true);
                        _submittedInput.Clear();
                        _transcriptStream = value is null ? null : Guid.NewGuid().ToString("N");
                    }
                    _tailer = value;
                }
            }
        }

        internal void DetachTailerForTest() => Tailer = null;

        internal void AttachTailerForTest(ITranscriptTailer tailer) => Tailer = tailer;

        internal Task<CompactionTailObservation> ObserveCompactionAsync(CancellationToken ct) =>
            _tailer?.ObserveCompactionSilenceAsync(ct) ?? Task.FromResult(CompactionTailObservation.Unbound());

        public bool HasExited
        {
            get
            {
                lock (_gate)
                    return _status == "Exited";
            }
        }

        /// <summary>Test seam: a child whose kill throws or never exits.</summary>
        internal void BindChildForTest(ISessionChild child) => _herdrChild = child;

        /// <summary>Fake child I/O with a real provider tailer; supplies no qualification verdict.</summary>
        internal void BindChildForTest(ISessionChild child, ITranscriptTailer tailer, DateTime acceptedStartedAt, int? childPid = null)
        {
            _herdrChild = child;
            _childPid = childPid ?? _childPid;
            child.Exited += exit => HandleExited(new ExitedMessage(exit.ExitCode, exit.Reason, LastSequence, exit.ExitSignal, exit.ExitStopIntent));
            Tailer = tailer;
            _sidecar = TranscriptSidecar.TryLoad(TranscriptSidecar.PathFor(_settings.SessionLogPath, _sessionId));
            BindAcceptedGeneration(acceptedStartedAt);
            _startedAt = acceptedStartedAt;
            _status = "Running";
            _clientReady.TrySetResult(true);
        }

        internal void OutputForTest(long sequence) => HandleOutput(sequence, "fixture output");

        // Controlled child I/O plus rendered bytes; no eligibility verdict is injected.
        internal void BindDialogChildForTest(ISessionChild child, DateTime generation, string screen, bool adopted = false)
        {
            _herdrChild = child;
            BindAcceptedGeneration(generation);
            _startedAt = generation;
            _status = "Running";
            _adopted = adopted;
            _clientReady.TrySetResult(true);
            RenderDialogScreenForTest(screen);
        }

        internal void RenderDialogScreenForTest(string screen)
        {
            lock (_gate)
            {
                _screen = new TerminalScreen(120, 40);
                _screen.Feed(screen.ReplaceLineEndings("\r\n"));
                _lastSequence++;
            }
        }

        internal void ArmPtyReadForTest(DateTime generation, string? ansiLogPath)
        {
            BindAcceptedGeneration(generation);
            _startedAt = generation;
            _status = "Running";
            _backend = SessionBackends.PtyHost;
            _pendingReason = null;
            _ansiLogPath = ansiLogPath;
            lock (_gate)
                _screen = new TerminalScreen(120, 40);
            _clientReady.TrySetResult(true);
        }

        internal void NoteInputForTest()
        {
            lock (_gate)
                _inputRevision++;
        }

        // Supplies concrete backend state, never a qualification verdict.
        internal void SetTerminalBackendStateForTest(string status = "Running", string? pendingReason = null,
            string backend = SessionBackends.PtyHost)
        {
            _status = status;
            _pendingReason = pendingReason;
            _backend = backend;
        }

        public RunnerSessionDto ToDto()
        {
            lock (_gate)
            {
                var boundPath = _tailer?.BoundTranscriptPath;
                return new RunnerSessionDto(
                    _sessionId,
                    _childPid,
                    _startedAt,
                    _status,
                    _exitCode,
                    _exitReason,
                    _lastSequence,
                    _hostPid > 0 ? _hostPid : null,
                    _adopted,
                    _herdrAgentStatus,
                    _herdrAgentStatusSinceUtc,
                    TranscriptBound: _tailer is null ? null : boundPath is not null,
                    TranscriptBindHow: boundPath is not null ? _tailer!.BindHow : null,
                    TranscriptUnboundReason: boundPath is null ? _tailer?.UnboundReason : null,
                    Backend: _backend,
                    Pending: _pendingReason,
                    HerdrVerifiedAtUtc: _herdrVerifiedAtUtc,
                    HerdrOrigin: _herdrOrigin,
                        GrokRulesReceipt: GrokRulesReceipt,
                        VerificationBinding: VerificationBinding,
                        AcceptedStartedAt: _acceptedStartedAt,
                        ExitSignal: _exitSignal, ExitStopIntent: _exitStopIntent,
                        TaskConversations: _sidecar?.TaskConversations);
            }
        }

        public RunnerBufferDto GetBuffer() => ReadBuffer(null).Body!;

        public PtyRead<RunnerBufferDto> ReadBuffer(string? ifNoneMatch)
        {
            if (!CanConditionalPtyRead())
            {
                long sequence;
                lock (_gate)
                    sequence = _lastSequence;
                return new(false, null, new RunnerBufferDto(_sessionId, ReadAnsiLog(), sequence));
            }

            // Stamp before the lock. A file that grows after a 304 is the next poll's 200.
            // A file that grows between this stamp and the miss read is returned once under the
            // older stamp; the following poll mismatches and sends the tail again.
            var stamp = ReadAnsiStamp();
            long lastSequence;
            string etag;
            lock (_gate)
            {
                lastSequence = _lastSequence;
                etag = PtyObservationMatch.Buffer(_acceptedStartedAt, lastSequence, stamp.Length, stamp.WriteTicks);
            }

            if (PtyObservationMatch.Matches(ifNoneMatch, etag))
                return new(true, etag, null);

            return new(false, etag, new RunnerBufferDto(_sessionId, ReadAnsiLog(), lastSequence));
        }

        private bool CanConditionalPtyRead() =>
            _herdrChild is null && _pendingReason is null && _backend == SessionBackends.PtyHost;

        private readonly record struct AnsiFileStamp(long Length, long WriteTicks);

        private AnsiFileStamp ReadAnsiStamp()
        {
            if (_ansiLogPath is null)
                return new(-1, 0);
            var info = new FileInfo(_ansiLogPath);
            return info.Exists ? new(info.Length, info.LastWriteTimeUtc.Ticks) : new(-1, 0);
        }

        /// <summary>
        /// CARD-1365 D-1..D-3: a herdr snapshot serves one on-demand <c>pane.read</c> asynchronously
        /// under <paramref name="paneReadTimeout"/> on <paramref name="clock"/>. A read that exceeds
        /// the bound is the herdr-unreachable class (never the mirror, which a herdr session never
        /// feeds); a cancelled caller token rethrows unchanged. The pty-host branch never awaits.
        /// </summary>
        public Task<RunnerSnapshotDto> GetSnapshotAsync(
            TimeProvider clock, TimeSpan paneReadTimeout, CancellationToken ct, Guid runtimeEpoch = default) =>
            Unwrap(ReadSnapshotAsync(clock, paneReadTimeout, ct, runtimeEpoch, null));

        private static async Task<RunnerSnapshotDto> Unwrap(Task<PtyRead<RunnerSnapshotDto>> pending)
        {
            var read = await pending;
            return read.Body ?? throw new InvalidOperationException("A snapshot without a match key has a body.");
        }

        public async Task<PtyRead<RunnerSnapshotDto>> ReadSnapshotAsync(
            TimeProvider clock, TimeSpan paneReadTimeout, CancellationToken ct, Guid runtimeEpoch = default,
            string? ifNoneMatch = null)
        {
            if (_pendingReason is not null)
                throw new HerdrBackendUnavailableException(
                    "Herdr is unreachable; session is pending adoption.");

            // Herdr has no push stream in S2 — serve an on-demand pane.read when asked.
            // A herdr session never 304s, including when pane.read falls through to the mirror.
            var herdrLane = false;
            if (_herdrChild is { } herdr)
            {
                herdrLane = true;
                using var deadline = new CancellationTokenSource(paneReadTimeout, clock);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
                try
                {
                    var screen = await herdr.ReadScreenAsync(linked.Token);
                    if (screen is not null)
                    {
                        lock (_gate)
                        {
                            // CARD-0164: fold content-delta counter alongside herdr revision.
                            _lastSequence = Math.Max(
                                _lastSequence, Math.Max(screen.Revision, screen.ContentSequence));
                            return new PtyRead<RunnerSnapshotDto>(false, null, new RunnerSnapshotDto(
                                _sessionId,
                                screen.Text,
                                screen.Text,
                                _lastSequence,
                                _startedAt,
                                _acceptedStartedAt,
                                new ProviderDialogObservation(_sessionId, runtimeEpoch, _acceptedStartedAt,
                                    _lastSequence, _inputRevision, ProviderDialogState.Unknown)));
                        }
                    }
                }
                catch (HerdrBackendUnavailableException)
                {
                    throw;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    throw new HerdrBackendUnavailableException(
                        $"Herdr pane.read for session {_sessionId:D} exceeded {paneReadTimeout.TotalMilliseconds:N0} ms.");
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Herdr pane.read failed for snapshot of {SessionId}", _sessionId);
                }
            }

            lock (_gate)
            {
                var dialog = ObserveDialog(runtimeEpoch, clock);
                var conditional = !herdrLane && CanConditionalPtyRead();
                var etag = conditional
                    ? PtyObservationMatch.Snapshot(
                        _acceptedStartedAt, _startedAt, _lastSequence, _inputRevision, _ptyContentEpoch, dialog)
                    : null;
                if (conditional && PtyObservationMatch.Matches(ifNoneMatch, etag!))
                    return new(true, etag, null);

                Interlocked.Increment(ref LiveBufferMaterializations);
                return new(false, etag, new RunnerSnapshotDto(
                    _sessionId,
                    _liveBuffer.ToString(),
                    _screen?.GetScreenText() ?? "",
                    _lastSequence,
                    _startedAt,
                    _acceptedStartedAt,
                    dialog));
            }
        }

        public TranscriptWorkingState.WorkingVerdict GetWorkingVerdict() =>
            _tailer?.WorkingVerdict ?? TranscriptWorkingState.WorkingVerdict.Unknown;

        public RunnerTranscriptDto GetTranscript() => GetTranscript(0, null);

        /// <summary>
        /// CARD-1764. The rows after <paramref name="since"/> when <paramref name="stream"/> names the
        /// tailer bound now; the full transcript otherwise. The answer always carries the current stream.
        /// </summary>
        public RunnerTranscriptDto GetTranscript(long since, string? stream, bool paged = false, bool phoneHome = false)
        {
            ITranscriptTailer? tailer;
            string? current;
            lock (_gate)
            {
                tailer = _tailer;
                current = _transcriptStream;
            }

            if (tailer is null)
                return new RunnerTranscriptDto(_sessionId, Array.Empty<RunnerTranscriptEvent>(), 0)
                    with { AcceptedStartedAt = _acceptedStartedAt, PageStart = paged ? 0 : null };
            var delta = TranscriptSince.IsCursor(since, stream) && string.Equals(stream, current, StringComparison.Ordinal);
            var start = delta ? since : 0;
            var format = new TranscriptPageFormat(_acceptedStartedAt, current, phoneHome);
            var read = paged ? tailer.SnapshotPage(start, format) : tailer.SnapshotAfter(start);
            // A stale cursor restarts at zero in the same read mode.
            if (delta && read.LastSequence < since)
                read = paged ? tailer.SnapshotPage(0, format) : tailer.Snapshot();
            return paged ? read : read with { AcceptedStartedAt = _acceptedStartedAt, Stream = current };
        }

        public async Task WriteAsync(string input, CancellationToken ct, Action? beforeBackendWrite = null)
        {
            lock (_gate) _terminalInputWriters++;
            try
            {
                await WriteCoreAsync(input, ct, beforeBackendWrite);
                lock (_gate) _terminalComposerPending = input != "\r";
            }
            catch (DialogInputRefusedException) { throw; }
            catch
            {
                lock (_gate)
                {
                    _terminalInputUncertain = true;
                    _submittedInput.Clear();
                }
                throw;
            }
            finally { lock (_gate) _terminalInputWriters--; }
        }

        private async Task WriteCoreAsync(string input, CancellationToken ct, Action? beforeBackendWrite)
        {
            if (VerificationBinding is { } binding
                && _custodyLedger!.Store.ReadRecord<CustodyStamp>(binding, "runner-seal.json") is not null)
                throw new VerificationCustodyException("verification_custody_sealed");
            if (_pendingReason is not null)
                throw new HerdrBackendUnavailableException(
                    "Herdr is unreachable; session is pending adoption.");
            if (_herdrChild is { } herdr)
            {
                // Wait for LaunchAsync to finish (same _clientReady gate the pty path uses).
                if (!await _clientReady.Task.WaitAsync(ct))
                    throw new InvalidOperationException("Herdr session ended before it was ready for input.");
                await WriteBackendAsync(() => herdr.WriteAsync(input, ct));
                BackendInput.Enqueue(input);
                return;
            }

            var client = await AwaitClientAsync(ct);
            await WriteBackendAsync(() => client.InputAsync(input, ct));
            BackendInput.Enqueue(input);

            Task WriteBackendAsync(Func<Task> write)
            {
                lock (_gate)
                {
                    ct.ThrowIfCancellationRequested();
                    beforeBackendWrite?.Invoke();
                    // Advance before invoking the backend, including a synchronous exception.
                    // A modal refusal reaches neither the input log nor the backend.
                    _inputRevision++;
                    _submittedInput.BeforeWrite(input, _inputRevision, _acceptedStartedAt,
                        _tailer?.NativeBindingIdentity, _tailer?.Snapshot().LastSequence ?? -1,
                        !_adopted && !_terminalInputUncertain && _backend == SessionBackends.PtyHost);
                    _inputLog.Append(input);
                    if (_sidecar?.FirstInputAtUtc is null)
                    {
                        var current = _sidecar ?? new TranscriptSidecar { SessionId = _sessionId, ChildStartUtc = _startedAt };
                        SaveSidecar(current with { FirstInputAtUtc = DateTime.UtcNow });
                    }
                    return write();
                }
            }
        }

        public async Task ClearLiveBufferAsync(CancellationToken ct)
        {
            lock (_gate)
            {
                _liveBuffer.Clear();
                _ptyContentEpoch++;
            }
            if (_client is { } client)
                await client.ClearLiveBufferAsync(ct);
        }

        public async Task ResizeAsync(int cols, int rows, CancellationToken ct)
        {
            if (_pendingReason is not null)
                throw new HerdrBackendUnavailableException(
                    "Herdr is unreachable; session is pending adoption.");
            if (_herdrChild is { } herdr)
            {
                await herdr.ResizeAsync(cols, rows, ct);
                return;
            }

            var client = await AwaitClientAsync(ct);
            await client.ResizeAsync(cols, rows, ct);
        }

        public async Task KillAsync(TimeSpan timeout, CancellationToken ct, string? exitReasonOverride = null)
        {
            HerdrPaneSidecar? pendingSidecar;
            lock (_gate)
            {
                if (_status == "Exited" && VerificationBinding is null)
                    return;
                if (exitReasonOverride is not null)
                    _exitReasonOverride = exitReasonOverride;
                pendingSidecar = _pendingReason is null ? null : _pendingSidecar;
            }

            if (pendingSidecar is not null)
            {
                // The pane lease serializes us against RetryPendingHerdrAsync, which holds it for
                // the whole adoption — so waiting for it can mean adoption already finished and
                // the session is live. Re-evaluate under the lease, then fall through to the live
                // path instead of returning: returning would leave a running session unstopped.
                if (await TryKillPendingUnderPaneLeaseAsync(pendingSidecar, ct))
                    return;
                if (HasExited)
                    return;
                // pendingLease is released inside the helper; the live paths below take the pane
                // lease themselves and the lease is not reentrant.
            }

            ISessionChild? herdr;
            lock (_gate)
                herdr = _herdrChild;
            if (herdr is not null)
            {
                await herdr.KillAsync(ct);
                await Task.WhenAny(_exited.Task, Task.Delay(timeout + TimeSpan.FromSeconds(2), ct));
                return;
            }

            if (_client is not { } client)
                return;

            await client.KillAsync(timeout, ct);
            // Parity with the old in-proc KillAsync: wait for the exit (with a grace margin for
            // the pipe round-trip); the liveness sweep is the backstop if it never arrives.
            await Task.WhenAny(_exited.Task, Task.Delay(timeout + TimeSpan.FromSeconds(2), ct));
        }

        /// <summary>
        /// Kills a pending herdr session under its pane lease. Returns false when the session is no
        /// longer pending by the time the lease is granted — adoption won the race and the caller
        /// must finish Stop through the live path rather than returning a still-running session.
        /// The lease is released before returning either way: it is not reentrant, and every live
        /// stop path acquires it again for itself.
        /// </summary>
        private async Task<bool> TryKillPendingUnderPaneLeaseAsync(HerdrPaneSidecar pendingSidecar, CancellationToken ct)
        {
            // The caller snapshots the sidecar under the publication gate before adoption can clear it.
            await using var pendingLease = _herdrPlacement is null ? null
                : await _herdrPlacement.LockPaneAsync(pendingSidecar.PaneId, ct);
            bool stillPending;
            lock (_gate)
                stillPending = _pendingReason is not null;
            if (!stillPending)
                return false;
            KillPendingHerdr();
            return true;
        }

        /// <summary>
        /// CARD-0186 S3: operator kill of a pending session. Delete the sidecar, kill the child
        /// by pid if OS-alive (positive identity), Exited(PaneLeftOpen) — the pane, if it still
        /// exists when herdr comes back, is not ours to close blind.
        /// </summary>
        private void KillPendingHerdr()
        {
            var sidecar = _pendingSidecar;
            var attached = string.Equals(sidecar?.Origin, HerdrPaneOrigins.Attached, StringComparison.OrdinalIgnoreCase);
            if (!attached
                && sidecar?.ChildPid is int pid
                && _processLiveness.IsAlive(pid, sidecar.LaunchedAtUtc))
            {
                var killed = KillPidBestEffort(pid, StopIntents, sidecar.SessionId, sidecar.AcceptedStartedAt ?? DateTime.MinValue,
                    ProcessStopTarget.Child, sidecar.ChildStartedAtUtc, sidecar.ChildLinuxIdentity, _logger);
                if (OperatingSystem.IsLinux() && !killed && _processLiveness.IsAlive(pid, sidecar.LaunchedAtUtc))
                {
                    _logger.LogWarning("Pending session {SessionId} stop remains unobserved; retaining owner and sidecar", _sessionId);
                    return;
                }
            }

            HerdrPaneSidecar.TryDelete(_settings.SessionLogPath, _sessionId);
            CompletePendingAsExited(
                attached ? HerdrExitReasons.Detached : HerdrExitReasons.PaneLeftOpen,
                attached ? 0 : null);
        }

        /// <summary>
        /// Liveness backstop: if this session claims Running but its OS process is gone, transition
        /// to Exited and publish the SessionExited event the normal observer missed. Idempotent and
        /// race-safe: re-checks the status under the gate before transitioning.
        /// </summary>
        public bool MarkVanishedIfDead(IProcessLivenessProbe probe)
        {
            if (ReleaseUnprovenHostIfDead(probe))
                return true;
            using var paneLease = _herdrPlacement is null || HerdrPaneId is null ? null : _herdrPlacement.LockPane(HerdrPaneId);
            int? pid;
            DateTime startedAt;
            lock (_gate)
            {
                if (_status != "Running")
                    return false;
                pid = _childPid;
                startedAt = _startedAt;
            }

            if (pid is int livePid && probe.IsAlive(livePid, startedAt))
                return false;

            long lastSequence;
            int? exitCode;
            lock (_gate)
            {
                if (_status != "Running")
                    return false; // a real exit event won the race — keep its verdict
                _status = "Exited";
                SealTaskTranscript();
                // No native wait status exists for a vanished process; keep the code unknown.
                _exitReason = "ProcessVanished";
                exitCode = _exitCode;
                lastSequence = _lastSequence;
            }

            _events.Publish(
                SessionRunnerEventNames.SessionExited,
                ExitEnvelope(exitCode, "ProcessVanished", lastSequence));
            _clientReady.TrySetResult(false);
            _exited.TrySetResult();
            _tailer?.NotifyChildExited();

            if (_herdrChild is not null)
            {
                // CARD-0224: the pane is still standing — retire to last-pane so the next
                // launch of this id can target it. KillAsync's pane.close / PaneLeftOpen
                // paths still plain-delete.
                if (_herdrChild is HerdrPaneChild herdr) herdr.RetireLabelSnapshot("ProcessVanished");
                _onHerdrPaneSetChanged?.Invoke();
                return true;
            }

            // The session is declared dead; the host (if any survives) has no further purpose.
            _ = Task.Run(ShutdownHostAsync);
            return true;
        }

        /// <summary>
        /// CARD-1653 D-5 (and S2's peer refusal): a row held because its peer did not prove the manifest's identity is
        /// released only by evidence. Once the manifest's host pid is dead at its recorded start,
        /// the row exits as ProcessVanished, SessionExited is published once and the retained
        /// manifest is deleted. Workspace and Herdr pending rows are not touched.
        /// </summary>
        private bool ReleaseUnprovenHostIfDead(IProcessLivenessProbe probe)
        {
            int hostPid;
            DateTime hostStart;
            string? manifestPath;
            lock (_gate)
            {
                if (_pendingReason is not (PtyHostIdentityRefusedException.UnprovenPendingReason
                    or PtyHostPeerPolicy.UnprovenPendingReason))
                    return false;
                hostPid = _hostPid;
                hostStart = _retainedHostStartTimeUtc;
                manifestPath = _retainedManifestPath;
            }

            if (probe.IsAlive(hostPid, hostStart))
                return false;
            if (!CompletePendingAsExited("ProcessVanished"))
                return false;
            if (manifestPath is not null)
                TryDeleteFile(manifestPath);
            return true;
        }

        /// <summary>CARD-1653 S2: null under Off; otherwise the peer must be <paramref name="expectedPid"/> at its start.</summary>
        private PtyHostConnectPolicy? PeerPolicy(int expectedPid, DateTime? expectedStart, IProcessLivenessProbe probe) =>
            PtyHostPeerPolicy.Create(_settings.PtyHostPeerCheck, OperatingSystem.IsWindows(), OperatingSystem.IsLinux(),
                expectedPid, expectedStart, probe, PtyHostPeerPolicy.FileProbe,
                PtyHostPeerPolicy.PeerReaderOverride.Value ?? PtyHostPeerCredentials.Read,
                _ => _logger.LogWarning("pty_host_peer_mismatch (observe): session {SessionId}", _sessionId));

        private static bool HelloIsFreshHostForThisSession(HelloAckMessage hello, Guid sessionId) =>
            hello.SessionId == sessionId && hello.HostInstanceId is not null
            && hello.Status == PtyHostStatus.WaitingForLaunch;

        public async ValueTask DisposeAsync()
        {
            lock (_gate)
            {
                _deliveryDisposed = true;
                ClearDeliveryEvidence();
                if (_sidecar is { TaskConversations.Count: > 0 } current
                    && current.TaskConversations[^1] is { EndOffset: null, TranscriptPath: { } path } owner
                    && NativeTranscriptRanges.Length(path) is { } offset)
                {
                    // Detached processes can outlive the runner. Preserve their shutdown high
                    // water mark while leaving the range available for the next runner to adopt.
                    SaveSidecar(current with
                    {
                        TaskConversations = [.. current.TaskConversations.Take(current.TaskConversations.Count - 1),
                            owner with { ShutdownOffset = offset }],
                    });
                }
            }
            _custodyLifetime.Cancel();
            _launchFinished.TrySetResult();
            if (_custodyShutdown is not null) await _custodyShutdown;
            _clientReady.TrySetResult(false);
            // Dispose detaches from the host — it must NOT kill it: surviving the runner's own
            // teardown is the entire point of the pty-host split.
            if (_client is { } client)
            {
                _client = null;
                client.OnOutput -= HandleOutput;
                client.OnExited -= HandleExited;
                client.OnDisconnected -= HandleDisconnected;
                await client.DisposeAsync();
            }

            if (_tailer is not null)
                await _tailer.DisposeAsync();
            if (_herdrChild is { } herdr)
                await herdr.DisposeAsync();
        }

        private void HandleOutput(long seq, string chunk)
        {
            if (string.IsNullOrEmpty(chunk))
                return;

            lock (_gate)
            {
                _lastSequence = Math.Max(_lastSequence, seq);
                _liveBuffer.Append(chunk);
                TrimLiveBuffer();
                _screen?.Feed(chunk);
                _ptyContentEpoch++;
            }

            _events.Publish(
                SessionRunnerEventNames.SessionOutput,
                new RunnerOutputEvent(_sessionId, seq, chunk));
        }

        private void HandleExited(ExitedMessage exited)
        {
            if (exited.ExitStopIntent is { Provenance: ProcessStopProvenance.LiveIssuer } intent
                && (intent.SessionId != _sessionId || _acceptedStartedAt is not { } generation
                    || !SessionGeneration.Equal(intent.AcceptedStartedAt, generation)
                    || intent.HostInstanceId == Guid.Empty || intent.HostInstanceId != _client?.Hello.HostInstanceId
                    || intent.Target is not (ProcessStopTarget.Child or ProcessStopTarget.Custody)
                    || intent.TargetPid != _childPid || intent.TargetStartedAtUtc is not { } childStart
                    || !SessionGeneration.Equal(childStart, _startedAt)))
                exited = exited with { ExitStopIntent = ProcessStopIntent.Recovered(intent) };
            bool transitioned;
            string exitReason;
            lock (_gate)
            {
                transitioned = _status != "Exited";
                // The override only applies when OUR kill is what ended the child (the host says
                // KilledByRequest) — a natural exit that races the kill keeps its real reason.
                exitReason = _exitReasonOverride is { } requested
                    && exited.ExitReason == PtyExitReason.KilledByRequest.ToString()
                        ? requested
                        : exited.ExitReason;
                if (transitioned)
                {
                    _status = "Exited";
                    SealTaskTranscript();
                    _exitCode = exited.ExitCode;
                    _exitSignal = exited.ExitSignal;
                    _exitStopIntent = exited.ExitStopIntent;
                    _exitReason = exitReason;
                    _lastSequence = Math.Max(_lastSequence, exited.LastSeq);
                }
            }

            if (transitioned)
            {
                _events.Publish(
                    SessionRunnerEventNames.SessionExited,
                    ExitEnvelope(exited.ExitCode, exitReason, exited.LastSeq, exited.ExitSignal, exited.ExitStopIntent));
            }

            _clientReady.TrySetResult(false);
            _exited.TrySetResult();
            ReleasePwshCache();
            // A dead child writes no more transcript: stop hunting for one (and say so if input was
            // delivered and nothing ever bound).
            _tailer?.NotifyChildExited();
            // Fate is recorded — ack so the host deletes its manifest and exits. Run outside the
            // client's read loop (this handler IS the read loop).
            _ = Task.Run(ShutdownHostAsync);
        }

        private void HandleDisconnected(Exception? failure)
        {
            if (HasExited)
                return;

            // The host outlives us by design; a dropped pipe on a running session means the runner
            // is shutting down (adoption reconnects on next start) or the host died (the liveness
            // sweep will mark the vanished child). Nothing to do here but record it.
            _logger.LogWarning(
                failure,
                "pty-host pipe for running session {SessionId} disconnected (host pid {HostPid})",
                _sessionId, _hostPid);
        }

        /// <summary>
        /// Relaunch prerequisite (CARD-0050): waits until this EXITED session's pty-host process is
        /// really gone, so a new host for the same session id cannot lose the pipe-name race to it.
        /// Ack-first (the normal path — the host deletes its manifest and exits), bounded wait,
        /// then a verified kill: with the child already exited the host protects nothing, and a
        /// lingering one only exists to reject the relaunch. Never throws.
        /// </summary>
        public async Task EnsureExitedHostGoneAsync(TimeSpan bound, CancellationToken ct)
        {
            if (VerificationBinding is { } binding && _custodyLedger!.ReadFinal(binding) is null)
                throw new VerificationCustodyException("verification_custody_session_fenced");
            if (!HasExited || _hostPid <= 0)
                return;

            await ShutdownHostAsync();
            if (VerificationBinding is not null && _custodyShutdown is not null)
                await _custodyShutdown.WaitAsync(ct);

            var deadline = DateTime.UtcNow + bound;
            var killed = false;
            while (DateTime.UtcNow < deadline)
            {
                if (!HostProcessStillAlive())
                    return;
                if (!killed && DateTime.UtcNow + TimeSpan.FromSeconds(2) >= deadline)
                {
                    if (VerificationBinding is not null)
                        throw new VerificationCustodyException("verification_custody_host_still_present");
                    // The ack did not take (host wedged, or the ack raced its own pipe teardown) —
                    // escalate once, then keep waiting for the exit inside the same bound.
                    KillHostIfStillOurs();
                    killed = true;
                }

                try
                {
                    await Task.Delay(50, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            _logger.LogWarning(
                "Exited session {SessionId}'s pty-host (pid {HostPid}) survived shutdown + kill within "
                + "{Bound}; the relaunch may race its pipe",
                _sessionId, _hostPid, bound);
        }

        // Linux TASK_COMM_LEN is 15 chars, so "Antiphon.PtyHost" becomes "Antiphon.PtyHos"
        // and a Contains("PtyHost") check never matches the live host.
        private static bool IsPtyHostProcessName(string name) =>
            name.Contains("PtyHost", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Antiphon.Pty", StringComparison.OrdinalIgnoreCase);

        private bool HostProcessStillAlive()
        {
            try
            {
                using var host = System.Diagnostics.Process.GetProcessById(_hostPid);
                // Pid reuse by an unrelated process counts as "gone" — never wait on a stranger.
                return !host.HasExited && IsPtyHostProcessName(host.ProcessName);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void KillHostIfStillOurs()
        {
            try
            {
                using var host = System.Diagnostics.Process.GetProcessById(_hostPid);
                if (!host.HasExited && IsPtyHostProcessName(host.ProcessName)
                    && (!OperatingSystem.IsLinux() || _hostStartTimeUtc is null || SessionGeneration.Equal(host.StartTime.ToUniversalTime(), _hostStartTimeUtc.Value)))
                {
                    if (OperatingSystem.IsLinux() && StopIntents is { } intents)
                    {
                        var intent = intents.StopProcess(host, _sessionId, _acceptedStartedAt ?? DateTime.MinValue,
                            ProcessStopTarget.Host, ProcessStopPath.OwnerShutdown, _client?.Hello.HostInstanceId ?? Guid.Empty);
                        lock (_gate) _exitStopIntent ??= intent;
                    }
                    else host.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Already gone.
            }
        }

        private async Task ShutdownHostAsync()
        {
            if (VerificationBinding is not null)
            {
                lock (_gate)
                    _custodyShutdown ??= Task.Run(ObserveCustodyThenShutdownAsync);
                return;
            }
            var client = _client;
            if (client is null)
                return;

            try
            {
                await client.ShutdownAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex,
                    "Shutdown ack to pty-host for session {SessionId} failed (host likely already gone)",
                    _sessionId);
            }
        }

        internal async Task<VerificationCustodyStatus> CollectCustodyAsync(bool explicitSeal, CancellationToken ct)
        {
            var binding = VerificationBinding
                ?? throw new VerificationCustodyException("verification_custody_binding_required");
            await _launchFinished.Task.WaitAsync(ct);
            await _custodyReadGate.WaitAsync(ct);
            try
            {
                if (_custodyLedger!.ReadFinal(binding) is { } final) return final;
                var observed = _custodyLedger.ReadProducer(binding);
                if (observed is null)
                {
                    if (CustodyObserveOverride is { } observe)
                        observed = await observe(binding, ct);
                    else if (_client is null && CustodySealProbeForTests is null)
                    {
                        // A prior runner-seal.json is not a request. Recovery runs once per
                        // explicit seal, never from an ordinary read or the observer.
                        if (explicitSeal && binding.Backend == VerificationCustodyBackends.LinuxCgroup)
                            return _custodyLedger.ReleaseDeadHost(binding);
                        return _custodyLedger.ReadUnavailable(binding);
                    }
                    else
                    {
                        var linux = binding.Backend == VerificationCustodyBackends.LinuxCgroup;
                        var runnerSeal = RunnerSealPresent(binding);
                        // Linux must not treat root exit as a seal. Windows still does.
                        var seal = linux ? explicitSeal && runnerSeal : HasExited || runnerSeal;
                        try
                        {
                            if (CustodySealProbeForTests is { } probe)
                                observed = await probe(seal, ct);
                            else
                                observed = await _client!.GetCustodyAsync(binding, seal, ct);
                        }
                        catch (Exception ex) when (explicitSeal && linux
                            && ex is not OperationCanceledException and not VerificationCustodyException)
                        {
                            return _custodyLedger.ReleaseDeadHost(binding);
                        }
                    }
                }
                if (observed.Receipt is not null && _tailer is { } tailer)
                {
                    await tailer.DisposeAsync();
                    Tailer = null;
                }
                return _custodyLedger.Accept(observed);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                return new(binding, VerificationCustodyState.Unknown,
                    ct.IsCancellationRequested ? "observation_canceled" : "custody_observer_unavailable");
            }
            finally { _custodyReadGate.Release(); }
        }

        private async Task ObserveCustodyThenShutdownAsync()
        {
            var ct = _custodyLifetime.Token;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (ReleaseDispositionMatched())
                        return;
                    var custody = await CollectCustodyAsync(explicitSeal: false, ct);
                    if (ReleaseDispositionMatched())
                        return;
                    if (custody.Receipt is not null && _client is { } client)
                    {
                        await client.ShutdownAsync(ct);
                        return;
                    }
                    if (custody.Reason == "custody_observer_unavailable") return;
                    // No client and no receipt is a dead host. Stop. Do not kill. Draining
                    // with a live override keeps polling until the disposition matches.
                    if (_client is null && custody.Receipt is null
                        && custody.State == VerificationCustodyState.Unknown)
                        return;
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Custody remains unresolved for {ExecutionId}", VerificationBinding!.ExecutionId);
                    return;
                }
            }
        }

        private bool RunnerSealPresent(VerificationExecutionBinding binding) =>
            _custodyLedger!.Store.ReadRecord<CustodyStamp>(binding, "runner-seal.json") is not null;

        private bool ReleaseDispositionMatched() =>
            VerificationBinding is { } binding && _custodyLedger!.MatchesReleaseDisposition(binding);

        /// <summary>
        /// The connected client, waiting out the cold-start window when necessary. On a cold
        /// launch the pty-host pipe takes ~a second to appear AFTER the session is registered, so
        /// input that raced the launch used to die as "Session has no live pty-host connection"
        /// and the boot prompt was silently lost (CARD-0018). Bounded by the same budget the
        /// launch itself gets; a session that dies first fails fast with the reason.
        /// </summary>
        private async Task<PtyHostClient> AwaitClientAsync(CancellationToken ct)
        {
            if (_client is { } live)
                return live;

            var timeout = TimeSpan.FromSeconds(
                _settings.PtyHostLaunchTimeoutSec + _settings.PtyHostConnectTimeoutSec + 5);
            var completed = await Task.WhenAny(_clientReady.Task, Task.Delay(timeout, ct));
            ct.ThrowIfCancellationRequested();

            if (completed != _clientReady.Task)
            {
                throw new InvalidOperationException(
                    $"Session has no live pty-host connection after waiting {timeout.TotalSeconds:0}s for the host to start.");
            }

            if (!await _clientReady.Task || _client is not { } client)
                throw new InvalidOperationException("Session ended before its pty-host connection was ready.");

            return client;
        }

        /// <summary>
        /// The tail of the ANSI log, bounded to <see cref="SessionRunnerSettings.ReplayBufferMaxChars"/>.
        /// Never reads the whole file: these logs reach tens of MB, and both callers (replay-on-adopt
        /// and the /buffer endpoint the server polls every 50ms) only ever wanted the tail. Reading
        /// the lot each time churned the LOH hard enough to strand multi-GB ArrayPool buckets for the
        /// life of the process.
        /// </summary>
        private string ReadAnsiLog()
        {
            Interlocked.Increment(ref AnsiLogReads);
            if (_ansiLogPath is null || !File.Exists(_ansiLogPath))
                return "";

            var cap = Math.Max(1, _settings.ReplayBufferMaxChars);

            // The host appends concurrently; open shared so reads never fail or block it.
            using var stream = new FileStream(
                _ansiLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            // UTF-8 is at most 4 bytes/char, so this window always yields at least `cap` chars.
            var window = cap * 4L;
            if (stream.Length > window)
            {
                stream.Seek(-window, SeekOrigin.End);

                // That lands mid-file and possibly mid-character. Continuation bytes are 10xxxxxx:
                // skip them so the decoder starts on a real character boundary.
                for (var i = 0; i < 3; i++)
                {
                    var b = stream.ReadByte();
                    if (b < 0)
                        break;
                    if ((b & 0xC0) != 0x80)
                    {
                        stream.Seek(-1, SeekOrigin.Current);
                        break;
                    }
                }
            }

            // The host writes UTF-8 with no BOM (File.AppendAllText), and we may be mid-file, so
            // don't let a stray byte triple be mistaken for one.
            using var reader = new StreamReader(
                stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                detectEncodingFromByteOrderMarks: false);
            var text = reader.ReadToEnd();

            return text.Length > cap ? text[^cap..] : text;
        }
    }

    // Herdr extraction slice 8: the IHerdrRunnerHost session factories, beside the RunnerSession factories
    // they wrap, with the runtime's settings, events, logger and liveness probe (what HerdrRunnerBackend
    // passed before the project split).

    RunnerSession IHerdrRunnerHost<RunnerSession>.NewPendingHerdrSession(
        HerdrPaneSidecar sidecar, HerdrPlacementCoordinator placement, string pendingReason) =>
        RunnerSession.CreatePendingHerdr(sidecar, _settings, _events, _logger, _processLiveness, placement, pendingReason);

    RunnerSession IHerdrRunnerHost<RunnerSession>.NewAdoptedHerdrExitedSession(HerdrPaneSidecar sidecar, string reason) =>
        RunnerSession.CreateAdoptedHerdrExited(sidecar, _settings, _events, _logger, reason);
}
