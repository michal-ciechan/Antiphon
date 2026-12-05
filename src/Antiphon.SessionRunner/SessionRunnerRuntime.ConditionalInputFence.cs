using Antiphon.Agents.Pty;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

public sealed partial class SessionRunnerRuntime
{
    public async Task<RunnerConditionalInputFenceResult> FenceConditionalInputAsync(
        Guid sessionId, RunnerConditionalInputFenceRequest request, CancellationToken ct)
    {
        var result = new RunnerConditionalInputFenceResult(request.Version, request.SessionId,
            SessionGeneration.Normalize(request.AcceptedStartedAt), request.RuntimeEpoch, request.ArmId,
            request.ClaimInputRevision, ConditionalInputFenceOutcomes.Stale, "binding-mismatch");
        if (request.Version != RunnerConditionalInputFenceRequest.CurrentVersion)
            return result with { Outcome = ConditionalInputFenceOutcomes.Unsupported, Reason = "unsupported-version" };
        if (sessionId != request.SessionId || sessionId == Guid.Empty
            || request.ArmId == Guid.Empty || request.ClaimInputRevision < 0)
            return result;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        if (!_launchLocks.TryGetValue(sessionId, out var gate))
        {
            if (!_sessions.ContainsKey(sessionId)) return result;
            gate = _launchLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        }
        if (!await gate.WaitAsync(0, budget.Token))
            return result with { Outcome = ConditionalInputFenceOutcomes.Busy, Reason = "write-gate-busy" };

        var advanced = false;
        try
        {
            if (!_sessions.TryGetValue(sessionId, out var session)) return result;
            return session.ObserveConditionalInputFence(result, _labelClock, budget.Token,
                () => _sessions.TryGetValue(sessionId, out var current) && ReferenceEquals(session, current),
                out advanced);
        }
        finally
        {
            if (advanced && _terminalSeatQualifications.TryGetValue(sessionId, out var qualification))
                qualification.Discard();
            gate.Release();
        }
    }

    internal sealed partial class RunnerSession
    {
        private const string AutomaticArmCommand = "/remote-control";
        private static readonly TimeSpan ArmComposerSettle = TimeSpan.FromMilliseconds(500);

        // Dialog custody names this live object. A replacement can reuse a generation or
        // start its sequence/revision at the same numbers, even on the same runner.
        private readonly Guid _dialogRuntimeEpoch = Guid.NewGuid();
        private AutomaticArmWriteHistory? _automaticArm;

        private sealed record ArmNativeBinding(ITranscriptTailer Tailer, string Identity, string? Stream);
        private sealed record ArmWrite(long InputRevision, long PriorOutputSequence);
        private sealed record ArmTranscriptFloor(long Sequence, string ReadinessBinding);
        private sealed record ArmEmptySample(string Screen, DateTimeOffset At);

        private sealed class AutomaticArmWriteHistory(RunnerAutomaticArmInput claim, ArmNativeBinding native)
        {
            public RunnerAutomaticArmInput Claim { get; } = claim;
            public ArmNativeBinding Native { get; } = native;
            public ArmWrite? Body { get; set; }
            public ArmWrite? Enter { get; set; }
            public ArmTranscriptFloor? EnterFloor { get; set; }
            public bool DraftObserved { get; set; }
            public long? FenceRevision { get; set; }
            public ArmEmptySample? EmptySample { get; set; }
            public long LastWriteRevision => Enter?.InputRevision ?? Body?.InputRevision ?? Claim.ClaimInputRevision;
        }

        // Called under the screen monitor, both before any delivery-side work and immediately
        // before the backend write. Untagged callers keep their existing dialog policy.
        internal string? CheckConditionalInput(RunnerConditionalInputRequest request)
        {
            if ((request.RequireClaudeDialogClear || request.AutomaticArm is not null
                    || _automaticArm?.FenceRevision is not null)
                && (request.ExpectedRuntimeEpoch != _dialogRuntimeEpoch
                    || request.ExpectedInputRevision != _inputRevision || _inputRevision == long.MaxValue))
                return ConditionalInputOutcomes.StaleObservation;

            if (request.AutomaticArm is { } claim)
                return CheckAutomaticArmInput(request, claim);
            return request.RequireClaudeDialogClear ? CheckDialogInput(request) : null;
        }

        private string? CheckAutomaticArmInput(RunnerConditionalInputRequest request, RunnerAutomaticArmInput claim)
        {
            if (claim.ArmId == Guid.Empty || claim.ClaimInputRevision < 0
                || request.DialogIntent != ClaudeDialogInputIntent.None || request.TaskLaunch is not null)
                return ConditionalInputOutcomes.StaleObservation;
            if (_automaticArm?.FenceRevision is not null)
                return ConditionalInputOutcomes.StaleObservation;
            if (!HasAutomaticArmCustody || ReadArmNativeBinding() is not { } native)
                return ConditionalInputOutcomes.ObservationUnknown;
            if (CheckDialogInput(request) is { } dialogRefusal)
                return dialogRefusal;

            var screen = _screen?.GetScreenText() ?? "";
            if (request.Input == AutomaticArmCommand && CanBeginAutomaticArm(claim))
                return HasClearArmComposer(screen) ? null : ConditionalInputOutcomes.ModalBlocked;

            if (request.Input == "\r" && _automaticArm is { Body: { } body, Enter: null } arm
                && arm.Claim == claim && arm.Native == native && body.InputRevision == _inputRevision)
            {
                ObserveAutomaticArmDraft(arm, _dialogObservation!, screen);
                return IsArmDraft(_dialogObservation!, screen) && _lastSequence > body.PriorOutputSequence
                    ? null : ConditionalInputOutcomes.ModalBlocked;
            }
            return ConditionalInputOutcomes.StaleObservation;
        }

        private bool HasAutomaticArmCustody => _backend == SessionBackends.PtyHost && !_adopted
            && !_terminalInputUncertain && _status == "Running" && _pendingReason is null
            && _clientReady.Task.IsCompletedSuccessfully && _clientReady.Task.Result;

        private ArmNativeBinding? ReadArmNativeBinding() =>
            _tailer is { NativeBindingIdentity: { Length: > 0 } identity } tailer
                ? new(tailer, identity, _transcriptStream) : null;

        // A completed earlier arm can be replaced by a new submission. An interrupted or
        // fenced arm retains the generation's one active binding.
        private bool CanBeginAutomaticArm(RunnerAutomaticArmInput claim) =>
            claim.ClaimInputRevision == _inputRevision
            && (_automaticArm is null || (_automaticArm.Claim.ArmId != claim.ArmId
                && _automaticArm.FenceRevision is null && HasObservedArmEnter(_automaticArm)));

        internal void RecordAutomaticArmWrite(RunnerAutomaticArmInput claim, string input)
        {
            var native = ReadArmNativeBinding()
                ?? throw new DialogInputRefusedException(ConditionalInputOutcomes.ObservationUnknown);
            var write = new ArmWrite(checked(_inputRevision + 1), _lastSequence);
            if (input == AutomaticArmCommand)
            {
                _automaticArm = new(claim, native) { Body = write };
                return;
            }

            var arm = _automaticArm!;
            if (native != arm.Native)
                throw new DialogInputRefusedException(ConditionalInputOutcomes.StaleObservation);
            var page = native.Tailer.SnapshotPage(long.MaxValue, default);
            if (page.SessionId == _sessionId && page.LastSequence >= 0
                && page.Readiness is { Status: "Ready", BindingId: { Length: > 0 } binding } readiness
                && readiness.ParsedThrough == readiness.ObservedLength && ReadArmNativeBinding() == native)
                arm.EnterFloor = new(page.LastSequence, binding);
            arm.Enter = write;
        }

        private void ObserveAutomaticArmDraft(AutomaticArmWriteHistory arm, ClaudeDialogObservation dialog, string screen)
        {
            if (!arm.DraftObserved && arm.Body is { } body
                && _inputRevision == (arm.FenceRevision ?? body.InputRevision)
                && _lastSequence > body.PriorOutputSequence && ReadArmNativeBinding() == arm.Native
                && IsArmDraft(dialog, screen))
                arm.DraftObserved = true;
        }

        private static bool IsArmDraft(ClaudeDialogObservation dialog, string screen) =>
            dialog.AllowsRemoteControlSubmit && ClaudeRemoteControlMenu.IsClear(screen)
            && ClaudeScreen.TryReadComposer(screen, out var composer) && composer == AutomaticArmCommand;

        private static bool HasClearArmComposer(string screen) =>
            ClaudeDialogObservation.Observe(screen).State == ClaudeDialogState.Clear
            && ClaudeRemoteControlMenu.IsClear(screen)
            && ClaudeScreen.TryReadComposer(screen, out var composer) && ClaudeScreen.ComposerContentIsEmpty(composer);

        private bool HasObservedArmEnter(AutomaticArmWriteHistory arm)
        {
            if (arm.Enter is not { } enter || arm.EnterFloor is not { } floor
                || _lastSequence <= enter.PriorOutputSequence || ReadArmNativeBinding() != arm.Native)
                return false;

            var page = arm.Native.Tailer.SnapshotPage(floor.Sequence, default);
            return page.SessionId == _sessionId && page.PageRefusal is null
                && page.Readiness is { Status: "Ready" } readiness
                && readiness.BindingId == floor.ReadinessBinding && readiness.ParsedThrough == readiness.ObservedLength
                && ReadArmNativeBinding() == arm.Native
                && page.Entries.Any(entry => entry.SessionId == _sessionId && entry.Sequence > floor.Sequence
                    && entry.Sequence <= page.LastSequence && !string.IsNullOrEmpty(entry.Uuid)
                    && TranscriptKinds.TryReadLocalCommandName(entry.Kind, entry.Text) == AutomaticArmCommand);
        }

        internal RunnerConditionalInputFenceResult ObserveConditionalInputFence(
            RunnerConditionalInputFenceResult result, TimeProvider clock, CancellationToken ct,
            Func<bool> isCurrent, out bool advanced)
        {
            advanced = false;
            if (!Monitor.TryEnter(_gate))
                return result with { Outcome = ConditionalInputFenceOutcomes.Busy, Reason = "screen-busy" };
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!isCurrent() || _dialogRuntimeEpoch != result.RuntimeEpoch
                    || !SessionGeneration.Equal(_acceptedStartedAt, result.AcceptedStartedAt) || HasExited)
                    return result;
                if (_backend != SessionBackends.PtyHost)
                    return result with { Outcome = ConditionalInputFenceOutcomes.Unsupported, Reason = "unsupported-backend" };
                if (!HasAutomaticArmCustody || _terminalInputWriters != 0 || TerminalReleaseInProgress
                    || ReadArmNativeBinding() is not { } native)
                    return Held("input-history-unknown");

                var claim = new RunnerAutomaticArmInput(result.ArmId, result.ClaimInputRevision);
                var arm = _automaticArm;
                if (arm is null || arm.Claim != claim)
                {
                    // The request with no backend handoff has no prior tag on the runner.
                    // Its exact current revision is the evidence that no input interposed.
                    if (!CanBeginAutomaticArm(claim)) return result;
                    arm = new(claim, native);
                }
                if (arm.Native != native || _inputRevision != (arm.FenceRevision ?? arm.LastWriteRevision))
                    return Held("input-history-unknown");

                if (arm.FenceRevision is null)
                {
                    if (_inputRevision == long.MaxValue) return Held("input-revision-exhausted");
                    _inputRevision = checked(_inputRevision + 1);
                    arm.FenceRevision = _inputRevision;
                    _automaticArm = arm;
                    _submittedInput.Clear();
                    ClearDeliveryEvidence(preserveComposer: true);
                    advanced = true;
                }

                var screen = _screen?.GetScreenText() ?? "";
                if (arm.Enter is not null ? !HasObservedArmEnter(arm) : arm.Body is not null && !arm.DraftObserved)
                {
                    ObserveAutomaticArmDraft(arm, ClaudeDialogObservation.Observe(screen), screen);
                    arm.EmptySample = null;
                    return Held("arm-consumption-unproven");
                }
                if (!HasClearArmComposer(screen))
                {
                    arm.EmptySample = null;
                    return Held("composer-not-clear");
                }

                var now = clock.GetUtcNow();
                if (arm.EmptySample is not { } empty || !ClaudeScreen.IsSettled(empty.Screen, screen))
                {
                    arm.EmptySample = new(screen, now);
                    return Held("composer-settling");
                }
                if (now - empty.At < ArmComposerSettle) return Held("composer-settling");
                ct.ThrowIfCancellationRequested();
                if (!isCurrent() || ReadArmNativeBinding() != native) return Held("input-history-unknown");

                return result with
                {
                    Outcome = ConditionalInputFenceOutcomes.Clear, Reason = null,
                    FenceInputRevision = arm.FenceRevision, InputRevision = _inputRevision, OutputSequence = _lastSequence
                };
            }
            finally { Monitor.Exit(_gate); }

            RunnerConditionalInputFenceResult Held(string reason) =>
                result with { Outcome = ConditionalInputFenceOutcomes.Held, Reason = reason };
        }
    }
}
