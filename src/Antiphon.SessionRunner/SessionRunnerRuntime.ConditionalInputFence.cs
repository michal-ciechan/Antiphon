using System.Text.RegularExpressions;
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
        private const string AutomaticArmCommand = ClaudeNativeArmReceipts.Command;
        private static readonly TimeSpan ArmComposerSettle = TimeSpan.FromMilliseconds(500);
        private static readonly Regex ClaudeStartupVersion = new(
            @"\bClaude Code v([0-9]+\.[0-9]+\.[0-9]+(?:[-+][0-9A-Za-z.-]+)?)(?:[ \t\r\n│]|$)",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

        // Dialog custody names this live object. A replacement can reuse a generation or
        // start its sequence/revision at the same numbers, even on the same runner.
        private readonly Guid _dialogRuntimeEpoch = Guid.NewGuid();
        private AutomaticArmWriteHistory? _automaticArm;
        private string? _claudeLaunchVersion;

        private sealed record ArmNativeBinding(ITranscriptTailer Tailer, string Identity, string? Stream);
        private sealed record ArmWrite(long InputRevision, long PriorOutputSequence);
        private sealed record ArmEnter(ArmWrite Write, ArmTranscriptFloor Floor);
        private sealed record ArmEmptySample(string Screen, DateTimeOffset At);

        private enum ArmDraftOwner { None, Arm, Operator }

        private sealed record ArmTranscriptFloor(long Ordinal, string ReadinessBinding, NativeArmReceiptBinding Binding);

        private void ObserveClaudeLaunchVersion()
        {
            // Read the live child's startup banner before input can alter the screen.
            // An absent banner leaves the CLI-stamped receipt rows as the version evidence.
            if (_claudeLaunchVersion is not null || _inputRevision != 0 || _adopted || _screen is null)
                return;
            var match = ClaudeStartupVersion.Match(_screen.GetScreenText());
            if (match.Success)
                _claudeLaunchVersion = match.Groups[1].Value;
        }

        private sealed class AutomaticArmWriteHistory(RunnerAutomaticArmInput claim, ArmNativeBinding native)
        {
            public RunnerAutomaticArmInput Claim { get; } = claim;
            public ArmNativeBinding Native { get; } = native;
            public ArmWrite? Body { get; set; }
            public ArmEnter? Enter { get; set; }
            public ArmDraftOwner DraftOwner { get; set; }
            public ArmWrite? OperatorClear { get; set; }
            public long AccountedRevision { get; set; } = claim.ClaimInputRevision;
            public long? FenceRevision { get; set; }
            public ArmEmptySample? EmptySample { get; set; }
        }

        // Called under the screen monitor, both before any delivery-side work and immediately
        // before the backend write.
        internal string? CheckConditionalInput(RunnerConditionalInputRequest request)
        {
            var requiresCustody = request.ExpectedRuntimeEpoch is not null || request.ExpectedInputRevision is not null
                || request.RequireClaudeDialogClear || request.AutomaticArm is not null
                || _automaticArm?.FenceRevision is not null;
            if (_inputRevision == long.MaxValue || (requiresCustody
                && (request.ExpectedRuntimeEpoch != _dialogRuntimeEpoch || request.ExpectedInputRevision != _inputRevision)))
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
                _automaticArm = new(claim, native) { Body = write, AccountedRevision = write.InputRevision };
                return;
            }

            var arm = _automaticArm!;
            if (native != arm.Native)
                throw new DialogInputRefusedException(ConditionalInputOutcomes.StaleObservation);
            if (_acceptedStartedAt is not { } generation)
                throw new DialogInputRefusedException(ConditionalInputOutcomes.ObservationUnknown);
            var enterBinding = new NativeArmReceiptBinding(_sessionId, generation, _dialogRuntimeEpoch, claim,
                native.Identity);
            var transcript = ReadBoundArmTranscript(native, enterBinding: enterBinding);
            if (transcript is not { RawOrdinal: >= 0, Readiness.BindingId: { } binding })
                throw new DialogInputRefusedException(ConditionalInputOutcomes.ObservationUnknown);
            arm.Enter = new(write, new(transcript.RawOrdinal, binding, enterBinding));
            arm.AccountedRevision = write.InputRevision;
        }

        // Only the raw input path can account for the provider's single-line erase key.
        // Observe the draft again at handoff so modal keys and other drafts never inherit it.
        internal void RecordOperatorArmClear()
        {
            if (!HasAutomaticArmCustody
                || _automaticArm is not { Body: not null, Enter: null } arm
                || arm.AccountedRevision != _inputRevision || ReadArmNativeBinding() != arm.Native)
                return;

            var screen = _screen?.GetScreenText() ?? "";
            var dialog = ClaudeDialogObservation.Observe(screen);
            ObserveAutomaticArmDraft(arm, dialog, screen);
            if (arm.DraftOwner != ArmDraftOwner.Arm || !IsArmDraft(dialog, screen)) return;

            var erase = new ArmWrite(checked(_inputRevision + 1), _lastSequence);
            arm.DraftOwner = ArmDraftOwner.Operator;
            arm.OperatorClear = erase;
            arm.AccountedRevision = erase.InputRevision;
            arm.EmptySample = null;
        }

        private void ObserveAutomaticArmDraft(AutomaticArmWriteHistory arm, ClaudeDialogObservation dialog, string screen)
        {
            if (arm.DraftOwner == ArmDraftOwner.None && arm.Body is { } body
                && _inputRevision == arm.AccountedRevision
                && _lastSequence > body.PriorOutputSequence && ReadArmNativeBinding() == arm.Native
                && IsArmDraft(dialog, screen))
                arm.DraftOwner = ArmDraftOwner.Arm;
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
            if (arm.Enter is not { } enter || _lastSequence <= enter.Write.PriorOutputSequence
                || ReadArmNativeBinding() != arm.Native
                || _claudeLaunchVersion is not (null or ClaudeNativeArmReceipts.QualifiedVersion))
                return false;

            var floor = enter.Floor;
            return ReadBoundArmTranscript(arm.Native, floor.ReadinessBinding)
                is { Receipt: { } pair } transcript
                && pair.Binding == floor.Binding
                && pair.CommandOrdinal > floor.Ordinal && pair.StdoutOrdinal > pair.CommandOrdinal
                && pair.StdoutOrdinal <= transcript.RawOrdinal;
        }

        private NativeArmTranscriptObservation? ReadBoundArmTranscript(ArmNativeBinding native,
            string? readinessBinding = null, NativeArmReceiptBinding? enterBinding = null)
        {
            var transcript = native.Tailer.ObserveNativeArmTranscript(enterBinding);
            return transcript is { } observation && observation.SessionId == _sessionId
                && observation.Readiness is { Status: "Ready", BindingId: { Length: > 0 } binding } readiness
                && (readinessBinding is null || binding == readinessBinding)
                && readiness.ParsedThrough >= 0 && readiness.ParsedThrough == readiness.ObservedLength
                && ReadArmNativeBinding() == native ? observation : null;
        }

        private bool HasObservedArmConsumption(AutomaticArmWriteHistory arm, string screen)
        {
            if (arm.Enter is not null) return HasObservedArmEnter(arm);
            if (arm.Body is null) return true;

            ObserveAutomaticArmDraft(arm, ClaudeDialogObservation.Observe(screen), screen);
            return arm.DraftOwner != ArmDraftOwner.None
                && (arm.OperatorClear is not { } erase || _lastSequence > erase.PriorOutputSequence);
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
                if (arm.Native != native || _inputRevision != arm.AccountedRevision)
                    return Held("input-history-unknown");

                if (arm.FenceRevision is null)
                {
                    if (_inputRevision == long.MaxValue) return Held("input-revision-exhausted");
                    _inputRevision = checked(_inputRevision + 1);
                    arm.FenceRevision = _inputRevision;
                    arm.AccountedRevision = _inputRevision;
                    _automaticArm = arm;
                    _submittedInput.Clear();
                    ClearDeliveryEvidence(preserveComposer: true);
                    advanced = true;
                }

                var screen = _screen?.GetScreenText() ?? "";
                if (!HasObservedArmConsumption(arm, screen))
                {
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
