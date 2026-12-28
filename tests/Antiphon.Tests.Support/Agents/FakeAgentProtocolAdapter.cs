using System.Text;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.SessionRunner.Contracts;
using SessionGeneration = Antiphon.SessionRunner.Contracts.SessionGeneration;

namespace Antiphon.Tests.Agents;

internal sealed class FakeAgentProtocolAdapter : IAgentProtocolAdapter, IAttachableProtocolAdapter
{
    // When set, StartAsync registers this adapter in the runtime under spec.SessionId — launch-path
    // tests need the adapter reachable (queue delivery, snapshots) BEFORE the launch code delivers
    // launch notes, which happens inside the launch itself.
    public AgentSessionRuntime? RegisterOnStart { get; set; }

    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly StringBuilder _rawOutput = new();
    private TaskCompletionSource _firstPromptOutput = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<int> Exited => _exit.Task;
    public int? Pid { get; set; } = 1234;
    public AgentExitReason ExitReason { get; set; } = AgentExitReason.Unknown;
    public int ExitCode { get; set; }
    public string? AuditDirectory => null;
    public string StartupOutput { get; set; } = string.Empty;
    public string NoiseDuringSendPrompt { get; set; } = string.Empty;
    public string PromptOutput { get; set; } = string.Empty;
    public string? RenderedScreenOverride { get; set; }
    // A captured frame already includes its composer; do not append the simulated input.
    public bool RenderedScreenIncludesComposer { get; set; }
    public Action? BeforeRenderedSnapshot { get; set; }

    /// <summary>
    /// CARD-0650 S4 repair 5: rendered frames served one per <see cref="SnapshotRenderedScreen"/>
    /// call, ahead of <see cref="RenderedScreenOverride"/>. The last frame stays on screen once the
    /// others are used. Models a ghost frame that shows for one snapshot and is gone at the next.
    /// </summary>
    public Queue<string> RenderedScreenFrames { get; } = new();

    // Composer simulation for delivery verification (ComposerDeliveryEvidence): typed input is
    // echoed into the rendered screen like a real TUI composer, and a lone "\r" clears it and
    // emits SubmitAck (advancing the output sequence, like a real submit redraw). Turn either off
    // to simulate a WEDGED terminal: EchoTypedInputToScreen=false → typed text never appears;
    // SubmitAck="" → the submitting Enter produces no output.
    public bool EchoTypedInputToScreen { get; set; } = true;
    public string SubmitAck { get; set; } = "\n";
    /// <summary>
    /// Extra renderer frames emitted after a body becomes visible. Models Codex finishing a paste
    /// over several frames after composer evidence first appears.
    /// </summary>
    public IReadOnlyList<string> ComposerFramesAfterEvidence { get; set; } = [];
    public int ComposerFrameDelayMs { get; set; } = 10;
    /// <summary>
    /// CARD-0299: after a submitting Enter, the next N <see cref="SnapshotRenderedScreen"/>
    /// calls omit the composer (empty / ghost frame) and then return to echoing
    /// <c>_composer</c>. Combined with <see cref="SwallowSubmits"/> the body stays held;
    /// a single empty snapshot must not latch emptied-composer.
    /// </summary>
    public int EmptyComposerSnapshotsAfterEnter { get; set; }
    private int _emptyComposerSnapshotsRemaining;
    private readonly StringBuilder _composer = new();
    public string ComposerText => _composer.ToString();

    /// <summary>
    /// CARD-0650 S4 repair 3: render the composer the way current Claude does, between two
    /// full-width rules above the hint bar, instead of as a bare <c>"> "</c> row appended to the
    /// output. Everything emitted, echoes of submitted prompts included, stays above the box.
    /// </summary>
    public bool ClaudeComposerChrome { get; set; }
    public bool CodexComposerChrome { get; set; }
    public static readonly string ClaudeRule = new('─', 60);
    public const string ClaudeHintBar = "  ⏵⏵ bypass permissions on (shift+tab to cycle)";

    /// <summary>
    /// CARD-0137: an open overlay discards typed bytes (the composer is deaf) until Esc
    /// (<c>\u001b</c>) closes it. <see cref="SnapshotRenderedScreen"/> shows
    /// <see cref="OverlayScreen"/> while open so S6's fragment detector can match.
    /// </summary>
    public bool OverlayOpen { get; set; }
    public string OverlayScreen { get; set; } =
        "Weekly limit (SuperGrok)\nc copy session ID  |  Esc close";

    /// <summary>
    /// CARD-0292 S2: the /remote-control management menu. Snapshot shows
    /// <see cref="RemoteControlMenuScreenText"/> while open; a bare Esc closes it.
    /// </summary>
    public bool RemoteControlMenuOpen { get; set; }
    public const string RemoteControlMenuScreenText =
        """
          Remote Control

          This session is available in the Claude mobile app and at
          https://claude.ai/code/session_SYNTHETIC_C514_FIXTURE.

            Disconnect this session
            Show QR code  Scan with your phone to open this session
          > Continue

          Enter to select . Esc to continue
        """;

    // ---- CARD-0055: what happens to a submitted prompt AFTER the Enter --------------------------
    //
    // Real Claude writes the submitted prompt into its JSONL, the tailer ingests it and the server
    // persists a UserPrompt row — that record is the ground truth a delivery is now confirmed
    // against. Harnesses wire this to insert the row so the fake models a whole delivery, not just
    // the composer half. Awaited inside SendInputAsync, so the row is committed by the time the
    // confirm loop's first poll runs.
    public Func<string, Task>? OnSubmitted { get; set; }

    // The measured ea2feb92 composer state: the Enter is SWALLOWED — the screen still redraws (so
    // "output advanced" is satisfied, which is exactly why the old verdict was wrong) but nothing
    // is submitted and the composer keeps holding the body. A later Enter pushes it in.
    public int SwallowSubmits { get; set; }

    // The measured 15c9150e shape: the first Enter submits the PREVIOUS delivery's stale body. A
    // new UserPrompt record really does appear — with the wrong text — while our body stays in the
    // composer waiting for an Enter that the old code never sent.
    public string? StaleSubmitBody { get; set; }
    private bool _staleSubmitUsed;
    public int PromptOutputDelayMs { get; set; } = 10;
    // Opt-in for fixtures about turn state rather than output scheduling.
    public bool SynchronousPromptOutput { get; set; }
    // Withhold asynchronous output deterministically without occupying a pool thread.
    public Task? PromptOutputGate { get; set; }
    public bool ReadyResult { get; set; } = true;
    /// <summary>
    /// When set, <see cref="WaitForReadyAsync"/> waits on this instead of returning
    /// <see cref="ReadyResult"/> immediately. Used to pin launch ownership across the in-flight window.
    /// </summary>
    public TaskCompletionSource<bool>? ReadyHold { get; set; }
    /// <summary>GitHub #187: what <see cref="WaitForResumedReadyAsync"/> reports (a resumed conversation on screen).</summary>
    public bool ResumedReadyResult { get; set; } = true;
    public int ReadyWaits { get; private set; }
    public int ResumedReadyWaits { get; private set; }
    public bool Attached { get; private set; }
    public bool AttachResult { get; set; } = true;
    public AgentLaunchBlock? LaunchBlock { get; set; }

    /// <summary>CARD-1508. Set by a test when the fake should name a fatal pre-prompt frame.</summary>
    public string? StartupFailureOutcome { get; set; }
    public bool TurnCompleted { get; set; } = true;
    public string? TurnStopReason { get; set; }
    public bool ThrowOnRenderedSnapshot { get; set; }
    public string SentInput { get; private set; } = string.Empty;
    private readonly List<string> _inputs = [];
    // Every SendInputAsync call, in order — lets tests assert the SHAPE of delivery, not just the
    // concatenated bytes. Critical for the queue's two-write submit (body, then a separate "\r"):
    // SentInput alone can't distinguish one write of "body\r" from two writes "body" + "\r".
    public IReadOnlyList<string> Inputs => _inputs;

    /// <summary>
    /// Put <paramref name="body"/> in the composer without recording a queue write. Used to
    /// pin CARD-0340 S3 Enter-only recovery: the stranded sweep must press Enter and never
    /// re-type a body that is already on screen.
    /// </summary>
    public void PrimeComposer(string body)
    {
        _composer.Clear();
        _composer.Append(StripBracketedPasteMarkers(body));
    }

    /// <summary>
    /// CARD-0186 S3: throw this from <see cref="SendInputAsync"/> before any composer work —
    /// models a 503 herdr_unreachable from the runner.
    /// </summary>
    public Exception? ThrowOnSend { get; set; }

    /// <summary>
    /// CARD-0679: awaited first in <see cref="SendInputAsync"/>, before any composer work, so a
    /// test can carry each write over a real transport; whatever it throws is the write's failure.
    /// </summary>
    public Func<string, CancellationToken, Task>? BeforeInput { get; set; }
    public string SentPrompt { get; private set; } = string.Empty;
    private readonly List<string> _prompts = [];
    // Every prompt sent, in order — lets tests assert the /rename + /remote-control sequence
    // that precedes the work prompt. SentPrompt still holds the last prompt for older tests.
    public IReadOnlyList<string> Prompts => _prompts;
    public IReadOnlyList<string> StartedArgs { get; private set; } = [];
    public string? StartedCwd { get; private set; }
    public string? StartedExe { get; private set; }
    public HerdrLaunchOptions? StartedHerdr { get; private set; }
    public IReadOnlyDictionary<string, string> StartedEnv { get; private set; } =
        new Dictionary<string, string>();
    // The session StartAsync was asked to run (null until then). Lets a factory-made fake record its
    // prompts against the RIGHT session without knowing the id up front (CARD-0201).
    public Guid? StartedSessionId { get; private set; }
    public int Cols { get; private set; }
    public int Rows { get; private set; }
    public int MemoryLimitMb { get; private set; }
    public bool Started { get; private set; }
    public DateTime? StartedAcceptedGeneration { get; set; }

    /// <summary>
    /// CARD-1190: the real runner adapter returns before its exit watcher copies a cause.
    /// When set, <see cref="KillGenerationAsync"/> reports a kill with a null cause and leaves
    /// <see cref="ExitReason"/> and <see cref="Exited"/> for the watcher.
    /// </summary>
    public bool DelayExitWatcher { get; set; }
    public List<DateTime> KillGenerationCalls { get; } = [];
    public bool Killed { get; private set; }
    public bool Disposed { get; private set; }
    public bool KillResult { get; set; } = true;

    /// <summary>CARD-0691: when set, KillAsync throws this — a runner call that never landed.</summary>
    public Exception? ThrowOnKill { get; set; }
    public Action? BeforeKill { get; set; }

    /// <summary>
    /// Runs inside <see cref="KillGenerationAsync"/> after the kill is recorded and before it
    /// returns. Launch-failure tests use it to start the exit observer while the kill is still
    /// the caller's current step (CARD-1190).
    /// </summary>
    public Func<Task>? OnKillGeneration { get; set; }

    // ---- CARD-0056: teardown ORDER, not just teardown ------------------------------------------
    //
    // A failed launch must KILL the process before disposing: DisposeAsync on the production
    // RunnerClaudeAdapter is `=> ValueTask.CompletedTask` (the agent lives in a detached pty-host),
    // so a catch that only disposed left a live agent behind a Failed row. "Kill"/"Dispose" in call
    // order; KillCount also counts the harmless second kill of an already-dead process.
    private readonly List<string> _lifecycle = [];
    public IReadOnlyList<string> Lifecycle => _lifecycle;
    public int KillCount { get; private set; }

    // Returns the exception a given prompt should fail with (null = it lands normally). Models
    // VerifiedPromptSubmitter throwing PromptDeliveryException when no composer evidence ever
    // appears for the body it typed.
    public Func<string, Exception?>? PromptFailure { get; set; }
    // When set, StartAsync throws this — simulates a spawn failure (missing exe, runner 500) so
    // tests can assert the launch-failure paths (session Failed + agent rolled back from Working).
    public Exception? ThrowOnStart { get; set; }
    /// <summary>CARD-0384: factory form so a StartRefusal hook can mint a fresh exception per call.</summary>
    public Func<Exception?>? ThrowOnStartFactory { get; set; }
    public TaskCompletionSource? StartGate { get; set; }

    public event Action<string>? OnTextDelta;

    /// <summary>The Herdr placement of the last StartAsync call, recorded even when the start throws.</summary>
    public HerdrLaunchOptions? AttemptedHerdr { get; private set; }

    public async Task StartAsync(AgentLaunchSpec spec, CancellationToken ct)
    {
        AttemptedHerdr = spec.Herdr;
        if (ThrowOnStartFactory?.Invoke() is { } refusal)
            throw refusal;
        if (StartGate is not null)
            await StartGate.Task.WaitAsync(ct);
        if (ThrowOnStart is not null)
            throw ThrowOnStart;

        Started = true;
        StartedAcceptedGeneration = spec.AcceptedStartedAt;
        AcceptedStartedAt = spec.AcceptedStartedAt;
        StartedArgs = spec.Args.ToArray();
        StartedCwd = spec.Cwd;
        StartedExe = spec.Exe;
        StartedHerdr = spec.Herdr;
        StartedEnv = new Dictionary<string, string>(spec.Env, StringComparer.Ordinal);
        StartedSessionId = spec.SessionId;
        Cols = spec.Cols;
        Rows = spec.Rows;
        MemoryLimitMb = spec.MemoryLimitMb;
        if (RegisterOnStart is not null && spec.SessionId is Guid sessionId)
            RegisterOnStart.Register(sessionId, this);
        Emit(StartupOutput);
    }

    public Task AttachAsync(Guid sessionId, CancellationToken ct)
    {
        if (!AttachResult)
            throw new InvalidOperationException("Attach failed.");

        Attached = true;
        Started = true;
        StartedSessionId = sessionId;
        if (RegisterOnStart is not null)
        {
            try
            {
                RegisterOnStart.Register(sessionId, this);
            }
            catch (ConflictException)
            {
                // A different adapter is already registered. The same instance returns from
                // Register without throwing, so this catch is only the other-adapter case.
            }
        }
        Emit(StartupOutput);
        return Task.CompletedTask;
    }

    public Task<bool> KillAsync(TimeSpan timeout, CancellationToken ct)
    {
        BeforeKill?.Invoke();
        Killed = true;
        KillCount++;
        _lifecycle.Add("Kill");
        if (ThrowOnKill is not null)
            return Task.FromException<bool>(ThrowOnKill);
        if (KillResult)
            _exit.TrySetResult(ExitCode);

        return Task.FromResult(KillResult);
    }

    public async Task<AdapterGenerationKill> KillGenerationAsync(DateTime expectedAcceptedStartedAt, TimeSpan timeout, CancellationToken ct)
    {
        KillGenerationCalls.Add(expectedAcceptedStartedAt);
        if (StartedAcceptedGeneration is { } started
            && !SessionGeneration.Equal(started, expectedAcceptedStartedAt))
        {
            return new AdapterGenerationKill(false, null);
        }

        BeforeKill?.Invoke();
        Killed = true;
        _lifecycle.Add("KillGeneration");
        if (ThrowOnKill is not null) throw ThrowOnKill;
        if (OnKillGeneration is not null)
            await OnKillGeneration();
        // The watcher has not reported a cause yet. A boolean kill is not KilledByRequest.
        if (DelayExitWatcher)
            return new AdapterGenerationKill(KillResult, null);
        // A kill that did not observe a reason of its own is the request that ended the process.
        // A callback that already recorded ProcessExited (or any other reason) keeps it, so a
        // natural crash inside the kill window is not relabeled KilledByRequest.
        if (KillResult && ExitReason == AgentExitReason.Unknown)
            ExitReason = AgentExitReason.KilledByRequest;
        if (KillResult)
            _exit.TrySetResult(ExitCode);
        var cause = ExitReason == AgentExitReason.Unknown ? (AgentExitReason?)null : ExitReason;
        return new AdapterGenerationKill(KillResult, cause);
    }

    /// <summary>
    /// Runs at the start of <see cref="SendPromptAsync"/>, before the prompt is recorded.
    /// Cancelled-turn tests persist the launch UserPrompt here, while StartAsync is still
    /// before the input wait.
    /// </summary>
    public Func<string, CancellationToken, Task>? OnPrompt { get; set; }

    public async Task SendPromptAsync(string prompt, CancellationToken ct)
    {
        if (OnPrompt is { } onPrompt)
            await onPrompt(prompt, ct);

        // Injected delivery failure. Recorded in Prompts BEFORE throwing, because that is what
        // really happens: VerifiedPromptSubmitter types the body and only then fails to find
        // composer evidence for it (CARD-0056: a 15-char "/remote-control" that never surfaced).
        if (PromptFailure?.Invoke(prompt) is { } failure)
        {
            SentPrompt = prompt;
            _prompts.Add(prompt);
            throw failure;
        }

        _firstPromptOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Emit(NoiseDuringSendPrompt);
        SentPrompt = prompt;
        _prompts.Add(prompt);
        if (!string.IsNullOrEmpty(PromptOutput))
        {
            if (SynchronousPromptOutput)
            {
                Emit(PromptOutput);
                _firstPromptOutput.TrySetResult();
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    if (PromptOutputGate is { } gate)
                        await gate.WaitAsync(ct);
                    await Task.Delay(Math.Max(0, PromptOutputDelayMs), ct);
                    Emit(PromptOutput);
                    _firstPromptOutput.TrySetResult();
                }
                catch (OperationCanceledException)
                {
                    _firstPromptOutput.TrySetCanceled(ct);
                }
            }, CancellationToken.None);
        }
    }

    public async Task<bool> WaitForFirstPromptOutputAsync(TimeSpan timeout, CancellationToken ct)
    {
        var delay = Task.Delay(timeout, ct);
        var completed = await Task.WhenAny(_firstPromptOutput.Task, delay);
        if (completed == delay)
            ct.ThrowIfCancellationRequested();

        return completed == _firstPromptOutput.Task && _firstPromptOutput.Task.IsCompletedSuccessfully;
    }

    // Every body actually SUBMITTED (composer content at the moment a lone "\r" landed), in order.
    // Batching tests assert the delivered body's shape here — Inputs can't, because a batched
    // delivery is one multi-line write whose composer content is what matters.
    // Bracketed-paste markers (\e[200~..\e[201~) are stripped from the composer: real TUIs treat
    // them as control sequences, not typed text. Inputs/SentInput still record the raw wire bytes
    // so Multi-line delivery-wrap tests can pin the markers.
    private readonly List<string> _submittedBodies = [];
    public IReadOnlyList<string> SubmittedBodies => _submittedBodies;

    public DateTime? AcceptedStartedAt { get; set; }
    public bool DialogGuardEnabled { get; set; }
    public bool DialogAdopted { get; set; }
    public bool DialogInputUncertain { get; set; }
    private readonly Guid _dialogEpoch = Guid.NewGuid();
    private long _dialogInputRevision;

    /// <summary>CARD-2488: every dialog read, counted before <see cref="ObserveDialogFailure"/>.</summary>
    public int ObserveDialogCalls { get; private set; }

    /// <summary>
    /// CARD-2488. Asked on every dialog read with the 1-based call number; a returned exception
    /// is thrown as that read's failure (a saturated runner read limiter, a slow snapshot).
    /// </summary>
    public Func<int, Exception?>? ObserveDialogFailure { get; set; }

    /// <summary>
    /// CARD-2742 S1. The runner's screen reader, for both the dialog read and the conditional-input
    /// guard. Null is this build's <see cref="ClaudeDialogObservation.Observe"/>; a test sets an
    /// older runner's reader to prove a mixed server and runner rollout.
    /// </summary>
    public Func<string, ClaudeDialogObservation>? RunnerDialogObserver { get; set; }

    private ClaudeDialogObservation ObserveRunnerDialog(string screen) =>
        RunnerDialogObserver?.Invoke(screen) ?? ClaudeDialogObservation.Observe(screen);

    public async Task<ProviderDialogObservation?> ObserveDialogAsync(Guid sessionId, CancellationToken ct) =>
        (await ObserveDialogScreenAsync(sessionId, ct)).Dialog;

    public Task<(ProviderDialogObservation? Dialog, string? Screen)> ObserveDialogScreenAsync(
        Guid sessionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ObserveDialogCalls++;
        if (ObserveDialogFailure?.Invoke(ObserveDialogCalls) is { } failure)
            return Task.FromException<(ProviderDialogObservation?, string?)>(failure);
        if (!DialogGuardEnabled) return Task.FromResult<(ProviderDialogObservation?, string?)>(default);
        var screen = SnapshotRenderedScreen();
        var observed = ObserveRunnerDialog(screen);
        var classified = observed.State switch
        {
            ClaudeDialogState.Clear => ProviderDialogState.Clear,
            ClaudeDialogState.Blocked => ProviderDialogState.Blocked,
            _ => ProviderDialogState.Unknown
        };
        var known = !DialogAdopted && !DialogInputUncertain;
        var state = known ? classified : ProviderDialogState.Unknown;
        var dialog = new ProviderDialogObservation(sessionId, _dialogEpoch, AcceptedStartedAt,
            SnapshotSequence, _dialogInputRevision, state, observed.Kind.ToString(), observed.CanCancel,
            known, null, DialogAdopted, DialogInputUncertain, classified);
        return Task.FromResult<(ProviderDialogObservation?, string?)>((dialog, screen));
    }
    public long SnapshotSequence { get; set; }
    public List<string> ConditionalInputs { get; } = [];
    public bool ConditionalUnsupported { get; set; }
    public string? ConditionalOutcomeOverride { get; set; }

    /// <summary>
    /// CARD-2399. Awaited before <see cref="ConditionalOutcomeOverride"/> and the
    /// <see cref="SnapshotSequence"/> compare. Null leaves admission unchanged, so a test
    /// can move the sequence fence without the refused write being recorded.
    /// </summary>
    public Func<RunnerConditionalInputRequest, CancellationToken, Task>? BeforeConditionalAdmission { get; set; }

    public Action? BeforeConditionalInput { get; set; }
    public Action<RunnerConditionalInputRequest>? ConditionalInputWritten { get; set; }
    public int SwallowEsc { get; set; }
    public int ManualTurnTracked { get; set; }

    public async Task<RunnerConditionalInputResult> SendConditionalInputAsync(
        RunnerConditionalInputRequest request, CancellationToken ct)
    {
        if (BeforeConditionalAdmission is { } beforeAdmission)
            await beforeAdmission(request, ct);
        if (ConditionalUnsupported)
            return new RunnerConditionalInputResult(Guid.Empty, ConditionalInputOutcomes.Unsupported, null, null);
        if (ConditionalOutcomeOverride is { } forced)
        {
            ConditionalInputs.Add(request.Input);
            return new RunnerConditionalInputResult(
                Guid.Empty, forced, AcceptedStartedAt, SnapshotSequence);
        }
        if (AcceptedStartedAt is { } bound
            && !SessionGeneration.Equal(bound, request.ExpectedAcceptedStartedAt))
        {
            return new RunnerConditionalInputResult(
                Guid.Empty, ConditionalInputOutcomes.GenerationMismatch, bound, SnapshotSequence);
        }

        if (SnapshotSequence != request.ExpectedLastSequence)
        {
            return new RunnerConditionalInputResult(
                Guid.Empty, ConditionalInputOutcomes.StaleObservation, AcceptedStartedAt, SnapshotSequence);
        }

        if (request.RequireClaudeDialogClear)
        {
            BeforeConditionalInput?.Invoke();
            if (!DialogGuardEnabled) return new(Guid.Empty, ConditionalInputOutcomes.Unsupported);
            if (request.ExpectedInputRevision != _dialogInputRevision || request.ExpectedRuntimeEpoch != _dialogEpoch)
                return new(Guid.Empty, ConditionalInputOutcomes.StaleObservation);
            var screen = SnapshotRenderedScreen();
            var observation = ObserveRunnerDialog(screen);
            if (request.DialogIntent == ClaudeDialogInputIntent.None && observation.RefusesOverflowInput(request.Input))
                return new(Guid.Empty, ConditionalInputOutcomes.ObservationUnknown);
            var allowed = request.DialogIntent switch
            {
                ClaudeDialogInputIntent.None => observation.State == ClaudeDialogState.Clear,
                ClaudeDialogInputIntent.UnsafeDeleteNo => request.Input == "2" && ClaudeDialogActions.IsUnsafeDeleteApproval(screen),
                ClaudeDialogInputIntent.RemoteControlDismiss => request.Input == "\u001b" && ClaudeRemoteControlMenu.AllowsDismiss(screen),
                _ => false
            };
            if (!allowed) return new(Guid.Empty, observation.State == ClaudeDialogState.Unknown
                ? ConditionalInputOutcomes.ObservationUnknown : ConditionalInputOutcomes.ModalBlocked);
        }

        ConditionalInputs.Add(request.Input);
        await SendInputAsync(request.Input, ct);
        ConditionalInputWritten?.Invoke(request);
        SnapshotSequence++;
        return new RunnerConditionalInputResult(
            Guid.Empty, ConditionalInputOutcomes.Written, AcceptedStartedAt, SnapshotSequence);
    }

    public async Task SendInputAsync(string input, CancellationToken ct)
    {
        _dialogInputRevision++;
        if (ThrowOnSend is { } throwOnSend)
            throw throwOnSend;
        if (BeforeInput is { } beforeInput)
            await beforeInput(input, ct);

        SentInput += input;
        _inputs.Add(input);
        if (input == "\u001b")
        {
            if (SwallowEsc > 0)
            {
                SwallowEsc--;
                return;
            }
            if (OverlayOpen)
            {
                OverlayOpen = false;
                Emit("\n");
            }
            if (RemoteControlMenuOpen)
                RemoteControlMenuOpen = false;
            return;
        }

        if (OverlayOpen)
            return;

        if (input == "\r")
        {
            if (EmptyComposerSnapshotsAfterEnter > 0)
                _emptyComposerSnapshotsRemaining = EmptyComposerSnapshotsAfterEnter;

            // Ordered so the two can compose: StaleSubmitBody claims the FIRST Enter (the measured
            // 15c9150e shape), SwallowSubmits then eats the re-presses behind it.
            if (StaleSubmitBody is { } stale && !_staleSubmitUsed)
            {
                // Someone else's body goes in; ours stays in the composer.
                _staleSubmitUsed = true;
                _submittedBodies.Add(stale);
                if (SubmitAck.Length > 0)
                    Emit(SubmitAck);
                if (OnSubmitted is { } recordStale)
                    await recordStale(stale);
                return;
            }

            if (SwallowSubmits > 0)
            {
                // Swallowed: the screen redraws, the composer keeps the body, nothing is submitted.
                SwallowSubmits--;
                if (SubmitAck.Length > 0)
                    Emit(SubmitAck);
                return;
            }

            var submitted = _composer.ToString();
            _composer.Clear();
            if (SubmitAck.Length > 0)
                Emit(SubmitAck);
            // Enter on an EMPTY composer is a no-op — the contract the whole Enter-only re-press
            // design leans on (slice 4 pins it against real Claude). Nothing submitted, no record.
            if (submitted.Length == 0)
                return;

            _submittedBodies.Add(submitted);
            if (OnSubmitted is { } record)
                await record(submitted);
        }
        else if (EchoTypedInputToScreen)
        {
            // DeliverAsync wraps multi-line bodies in bracketed paste; the markers never appear
            // as composer text on a real TUI, so strip them before echoing.
            _composer.Append(StripBracketedPasteMarkers(input));
            if (ComposerFramesAfterEvidence.Count > 0)
            {
                var frames = ComposerFramesAfterEvidence.ToArray();
                _ = Task.Run(async () =>
                {
                    foreach (var frame in frames)
                    {
                        await Task.Delay(Math.Max(0, ComposerFrameDelayMs));
                        Emit(frame);
                    }
                });
            }
        }
    }

    private static string StripBracketedPasteMarkers(string input) =>
        input.Replace("\x1b[200~", string.Empty, StringComparison.Ordinal)
             .Replace("\x1b[201~", string.Empty, StringComparison.Ordinal);

    public Task ResizeAsync(int cols, int rows, CancellationToken ct)
    {
        Cols = cols;
        Rows = rows;
        return Task.CompletedTask;
    }

    public Task<bool> WaitForReadyAsync(CancellationToken ct)
    {
        ReadyWaits++;
        return ReadyHold is not null ? ReadyHold.Task.WaitAsync(ct) : Task.FromResult(ReadyResult);
    }

    public Task<bool> WaitForResumedReadyAsync(CancellationToken ct)
    {
        ResumedReadyWaits++;
        return Task.FromResult(ResumedReadyResult);
    }

    /// <summary>
    /// Runs at the start of <see cref="WaitForTurnCompleteAsync"/>, before the turn result is
    /// returned. Cancelled-turn tests persist the cancelled TurnEnd and a follow-up here, so
    /// both rows are stored before StartAsync records the launch ceiling (CARD-1402).
    /// </summary>
    public Func<CancellationToken, Task>? OnTurnWait { get; set; }

    public async Task<AgentTurnResult> WaitForTurnCompleteAsync(CancellationToken ct)
    {
        if (OnTurnWait is { } onTurnWait)
            await onTurnWait(ct);

        if (ExitReason != AgentExitReason.Unknown)
            _exit.TrySetResult(ExitCode);

        return new AgentTurnResult(TurnCompleted, null, false, SnapshotRawOutput(), TurnStopReason);
    }

    public string SnapshotRawOutput() => _rawOutput.ToString();

    /// <summary>
    /// When true, <see cref="SnapshotRawOutputAsync"/> waits until its supplied token is canceled
    /// once <c>/remote-control</c> has been typed. Models the hung runner HTTP snapshot that
    /// CARD-0240's synchronous <c>GetResult()</c> call could not interrupt. The baseline snapshot
    /// before the RC submit still returns immediately so the command can be typed.
    /// </summary>
    public bool HangRawSnapshotUntilCanceled { get; set; }

    public async Task<string> SnapshotRawOutputAsync(CancellationToken ct)
    {
        if (HangRawSnapshotUntilCanceled
            && _prompts.Exists(p => p.StartsWith("/remote-control", StringComparison.Ordinal)))
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }

        ct.ThrowIfCancellationRequested();
        return SnapshotRawOutput();
    }

    public string SnapshotRenderedScreen()
    {
        BeforeRenderedSnapshot?.Invoke();
        if (ThrowOnRenderedSnapshot)
            throw new InvalidOperationException("Rendered snapshot is not available.");

        if (OverlayOpen)
            return OverlayScreen;

        if (RemoteControlMenuOpen)
            return RemoteControlMenuScreenText;

        string? frame = null;
        lock (RenderedScreenFrames)
        {
            if (RenderedScreenFrames.Count > 0)
                frame = RenderedScreenFrames.Count > 1 ? RenderedScreenFrames.Dequeue() : RenderedScreenFrames.Peek();
        }
        var screen = frame ?? RenderedScreenOverride ?? _rawOutput.ToString();
        if (RenderedScreenIncludesComposer)
            return screen;
        var composer = _composer.ToString();
        if (_emptyComposerSnapshotsRemaining > 0)
        {
            _emptyComposerSnapshotsRemaining--;
            composer = string.Empty;
        }

        // Explicit controlled frames are whole frames. Render a newly typed body inside a
        // readable empty box; a modal hides the composer instead of acquiring a fake idle box.
        if (DialogGuardEnabled && (frame is not null || RenderedScreenOverride is not null))
        {
            if (composer.Length > 0 && ClaudeScreen.TryReadComposer(screen, out var old)
                && ClaudeScreen.ComposerContentIsEmpty(old))
            {
                var prompt = screen.LastIndexOf('❯');
                if (prompt >= 0) return screen.Insert(prompt + 1, " " + composer.ReplaceLineEndings("\n  "));
            }
            return screen;
        }

        if (CodexComposerChrome)
        {
            return screen + "\n› " + composer.ReplaceLineEndings("\n  ")
                + "\n\n  GPT-6.1-Sol medium · " + (StartedCwd ?? "/test/cwd");
        }

        if (ClaudeComposerChrome)
        {
            return screen + "\n" + ClaudeRule + "\n❯ " + composer.ReplaceLineEndings("\n  ")
                + "\n" + ClaudeRule + "\n" + ClaudeHintBar;
        }

        return composer.Length > 0 ? screen + "\n> " + composer : screen;
    }

    public void Emit(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        _rawOutput.Append(text);
        OnTextDelta?.Invoke(text);
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        _lifecycle.Add("Dispose");
        return ValueTask.CompletedTask;
    }
}
