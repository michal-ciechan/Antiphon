using System.Collections.Concurrent;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

public sealed partial class SessionMessageQueueService
{
    private static string UnconfirmedExpectationBodyReason(Guid sessionId) =>
        "An unconfirmed expectation-watchdog prompt may still stand in this session's composer; "
        + "nothing is typed on top of it until it is confirmed, the composer is clear, or the session restarts. "
        + ExpectationHoldAudit.ReleaseHint(sessionId);

    /// <summary>
    /// CARD-0650 D-7. The watchdog's direct Now send. Under the per-session lock it rechecks the
    /// owner binding and generation, rules, herdr, modal and composer safety (held-back Pending
    /// rows, canceled typed rows, unreconciled Sent rows and earlier unconfirmed watchdog bodies), commits the attempt
    /// through <paramref name="commitAttempt"/>, then reuses <see cref="DeliverAsync"/> with its
    /// overlay arms off. It never tests IsWorking, never creates a queue row, and never calls
    /// delivery-failure, truncation or forbidden-body recovery: every outcome is returned typed.
    /// A committed attempt's outcome goes to <paramref name="recordOutcome"/> before the lock is let
    /// go (review 8adb4cd6: a release waiting on the lock must not find a finished send Attempting).
    /// </summary>
    internal async Task<ExpectationSendResult> SendExpectationNowAsync(
        Guid sessionId,
        DateTime expectedGeneration,
        Guid ownerAgentId,
        string body,
        Func<ExpectationSendAttempt, CancellationToken, Task<bool>> commitAttempt,
        CancellationToken ct,
        Func<ExpectationSendResult, CancellationToken, Task>? recordOutcome = null)
    {
        var trimmed = (body ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return ExpectationSendResult.Refuse("empty_body");
        if (!(await _runtime.ListSweepCandidatesAsync(includeUnknownRemote: false, ct)).Contains(sessionId))
            return ExpectationSendResult.Refuse("destination_not_live");

        var sessionLock = GetLock(sessionId);
        await sessionLock.WaitAsync(ct);
        try
        {
            TranscriptBaseline baseline;
            PtyDeliveryCeilings ceilings;
            DateTime generation;
            await using (var scope = _scopeFactory.CreateAsyncScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
                if (!await CanWriteResumeInputAsync(store, sessionId, ct))
                    return ExpectationSendResult.Refuse("receipt_readiness_pending");
                var session = await store.FindSessionUntrackedAsync(sessionId, ct);
                if (session is null || session.Status != SessionStatus.Running)
                    return ExpectationSendResult.Refuse("destination_not_running");
                if (session.StandingAgentId != ownerAgentId)
                    return ExpectationSendResult.Refuse("destination_not_owned");
                var pointer = await store.FindAgentPersistentSessionIdAsync(ownerAgentId, ct);
                if (!Guid.TryParse(pointer, out var currentSession) || currentSession != sessionId)
                    return ExpectationSendResult.Refuse("destination_changed");
                generation = SessionGeneration.Normalize(session.StartedAt);
                if (!SessionGeneration.Equal(generation, expectedGeneration))
                    return ExpectationSendResult.Refuse("destination_changed");
                if (await RunnerSlotService.HasDeferredKillAsync(store.RunnerSlots, session, ct))
                    return ExpectationSendResult.Refuse("destination_stopping");
                if (GrokRulesRefreshService.IsClosed(session))
                    return ExpectationSendResult.Refuse("rules_closed");
                if (TryGetForbiddenReason(session.AgentKind, trimmed, out _))
                    return ExpectationSendResult.Refuse("forbidden_body");

                ceilings = await CeilingsForSessionAsync(store, sessionId, ct);
                if (await _runtime.TryGetLiveMetadataAsync(sessionId, ct) is { } meta)
                {
                    if (ceilings.Backend == DeliveryBackend.HerdrPane
                        && string.Equals(meta.AgentStatus, "blocked", StringComparison.OrdinalIgnoreCase))
                        return ExpectationSendResult.Refuse("herdr_blocked");
                    if (Herdr.IsPendingUnreachable(meta.Pending))
                        return ExpectationSendResult.Refuse("backend_unreachable");
                }
                if (await ModalBlockReasonAsync(store, sessionId, ct) is { } dialogReason)
                    return ExpectationSendResult.Refuse(dialogReason);

                // A Sent row still awaiting reconciliation may own the composer, whatever its age.
                var windowFloor = UtcNow() - InterruptedAttemptWindow;
                if (await store.UnreconciledSentWithinAsync(sessionId, windowFloor, ct))
                    return ExpectationSendResult.Refuse("unreconciled_sent_row");

                // Every Pending row counts as held back: the watchdog delivers none of them.
                var pending = await store.ListPendingUntrackedAsync(sessionId, ct);
                if (await HeldBackTypingBlocksTheComposerAsync(sessionId, session.AgentKind, pending, [], generation, ct))
                    return ExpectationSendResult.Refuse("held_back_body_in_composer");
                if (await CanceledTypingBlocksTheComposerAsync(store, sessionId, session.AgentKind, generation, ct))
                    return ExpectationSendResult.Refuse("composer_orphan");
                if (await ExpectationBodyBlocksComposerAsync(store, sessionId, generation, ct))
                    return ExpectationSendResult.Refuse("unconfirmed_expectation_body");

                if (System.Text.Encoding.UTF8.GetByteCount(PtyInputEncoding.EncodeBody(trimmed)) > ceilings.SingleWriteMaxBytes)
                    return ExpectationSendResult.Refuse("body_over_ceiling");
                baseline = await CaptureTranscriptBaselineAsync(store, sessionId, ct);
            }

            var attempt = new ExpectationSendAttempt(
                sessionId, generation, baseline.Observable ? baseline.MaxSequence : null);
            if (!await commitAttempt(attempt, ct))
                return ExpectationSendResult.Refuse("attempt_claim_lost");

            ExpectationSendResult result;
            int? screenEnters = null;
            try
            {
                var outcome = await DeliverAsync(sessionId, trimmed, ct, baseline, ceilings, overlayRecovery: false);
                result = await ResultOfAsync(sessionId, trimmed, outcome, baseline, ct);
                screenEnters = outcome.ScreenEnters;
            }
            catch (Exception ex)
            {
                // Bytes may or may not have reached the terminal. Uncertain, never retried here.
                _logger.LogWarning(ex,
                    "Expectation prompt to session {SessionId} ended with {Error}; recorded Uncertain with no recovery",
                    sessionId, ex.GetType().Name);
                result = new ExpectationSendResult(
                    ExpectationSendOutcome.Uncertain,
                    ex is OperationCanceledException ? "cancelled" : "transport_failure:" + ex.GetType().Name,
                    AttemptCommitted: true);
            }

            // The outcome write must not be lost to the send's own cancellation.
            if (recordOutcome is not null)
                await recordOutcome(result, CancellationToken.None);
            if (screenEnters is int enters)
                await ReportScreenOnlyAsync(sessionId, enters, CancellationToken.None);
            return result;
        }
        finally
        {
            sessionLock.Release();
        }
    }

    /// <summary>The typed result of a delivery that ran after the attempt was committed.</summary>
    private async Task<ExpectationSendResult> ResultOfAsync(
        Guid sessionId, string body, DeliveryOutcome outcome, TranscriptBaseline baseline, CancellationToken ct)
    {
        (long Sequence, DateTime At)? userPrompt = null;
        if (outcome.Verdict == DeliveryVerdict.Delivered
            && outcome.ConfirmedBy == DeliveryConfirmedBy.Transcript && baseline.Observable)
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var typed = PtyInputEncoding.NormalizeBody(body.Trim());
            var prompts = await store.ListUserPromptsAfterAsync(sessionId, baseline.MaxSequence, ct);
            var match = prompts.FirstOrDefault(row => PromptSubmissionMatch.IsConfirmedBy(typed, row.Text)
                && PromptSubmissionMatch.IsCompleteIn(typed, row.Text));
            if (match is not null)
                userPrompt = (match.Sequence, match.Timestamp ?? match.CreatedAt);
        }
        // The hold follows the evidence each verdict carries. Submitted (no hold) needs a
        // submitted-prompt record carrying the body: whole past no floor, or Truncated. Its echo
        // stays in the conversation, where the screen hold cannot tell it from a standing body
        // (review D1). NoSubmitOutput, NoTranscriptRecord and a screen-only verdict are not
        // evidence the body left the composer: a swallowed Enter redraws too, and a working
        // caller already shows Working (review R1). Those hold until a record shows the prompt,
        // the body is gone from the screen, or the generation changes, and they page the operator.
        return outcome.Verdict switch
        {
            DeliveryVerdict.Delivered when userPrompt is { } receipt =>
                new ExpectationSendResult(ExpectationSendOutcome.Confirmed, "transcript", true,
                    receipt.At, ReceiptSequence: receipt.Sequence),
            DeliveryVerdict.Delivered when outcome.ConfirmedBy == DeliveryConfirmedBy.Transcript =>
                new ExpectationSendResult(ExpectationSendOutcome.Unconfirmed, "no_observable_baseline", true, Submitted: true),
            DeliveryVerdict.Delivered =>
                new ExpectationSendResult(ExpectationSendOutcome.Unconfirmed, "screen_only_submit", true),
            DeliveryVerdict.Truncated =>
                new ExpectationSendResult(ExpectationSendOutcome.Unconfirmed, Describe(outcome.Verdict), true, Submitted: true),
            DeliveryVerdict.NoTranscriptRecord or DeliveryVerdict.NoSubmitOutput =>
                new ExpectationSendResult(ExpectationSendOutcome.Unconfirmed, Describe(outcome.Verdict), true),
            DeliveryVerdict.ModalBlocked or DeliveryVerdict.ForbiddenBody or DeliveryVerdict.SpillBodyMissing =>
                new ExpectationSendResult(ExpectationSendOutcome.Refused, Describe(outcome.Verdict), true),
            DeliveryVerdict.BackendUnreachable =>
                new ExpectationSendResult(ExpectationSendOutcome.Uncertain, Describe(outcome.Verdict), true),
            _ => new ExpectationSendResult(ExpectationSendOutcome.Unconfirmed, Describe(outcome.Verdict), true),
        };
    }

    /// <summary>
    /// True when an unconfirmed watchdog attempt of this generation may still stand in the
    /// composer: Attempting, Uncertain, or Unconfirmed (Enter withheld, NoSubmitOutput,
    /// NoTranscriptRecord or a screen-only verdict). Submitted and Released attempts never hold.
    /// Release is positive evidence only, never time: a submitted-prompt record carrying the body
    /// past the attempt's floor (a full late receipt, or a partial one, since either means the
    /// composer was submitted), an empty composer, a new generation, or an operator's audited
    /// release. With no floor the transcript was empty when the attempt was committed, so every
    /// record is later than it. An unreadable snapshot holds.
    /// <para>Review 02e08ff1: where the kind's composer can be read (Claude's bottom box) only the
    /// composer counts: empty releases, anything in it holds, and an echo in the conversation above
    /// it is not evidence either way. Where it cannot be read, the body visible whole anywhere on
    /// screen holds, so a submitted echo with no record holds until the operator releases it.</para>
    /// <para>Review 8adb4cd6: for Claude an unreadable composer holds whatever else the screen shows.
    /// A long composer renders only its tail, and a dialog or a scrolled view hides the box, so the
    /// body's head being off screen is not evidence that it left. The whole-screen rule is only for
    /// kinds with no readable composer at all.</para>
    /// <para>Review 97ea55ef: an empty reading releases only when a second snapshot
    /// PostEvidenceSettleMs later reads empty too (<see cref="ComposerStaysEmptyAsync"/>).</para>
    /// </summary>
    private async Task<bool> ExpectationBodyBlocksComposerAsync(
        ISessionMessageQueueStore store, Guid sessionId, DateTime generation, CancellationToken ct)
    {
        var attempts = await store.ListHoldingNudgesAsync(sessionId, ct);
        var current = ExpectationHoldAudit.HoldingInCurrentGenerations(
            attempts, new Dictionary<Guid, DateTime> { [sessionId] = generation });
        if (current.Count == 0)
            return false;

        var unrecorded = new List<(Guid Id, string Body)>();
        foreach (var attempt in current)
        {
            var record = await TryFindConfirmingRecordAsync(
                store, sessionId, attempt.Body.Trim(), attempt.BaselineSequence ?? long.MinValue, ct);
            if (!record.Identity)
                unrecorded.Add((attempt.Id, attempt.Body));
        }
        if (unrecorded.Count == 0)
            return false;

        var kind = await store.FindSessionKindAsync(sessionId, ct);
        return await TypedBodiesBlockComposerAsync(sessionId, kind, unrecorded, "expectation nudge", ct);
    }

    private enum TypedComposerFinding
    {
        NoSnapshot,
        Clear,
        GhostEmpty,
        BoxOccupied,
        Unreadable,
        HeadOccupied,
    }

    private readonly record struct TypedComposerReading(TypedComposerFinding Finding, Guid BodyId);

    // Shared CARD-0650 screen judgement: Claude's box must read empty twice; a hidden or
    // unreadable box holds even when a collapsed paste has no visible body head. CARD-1505
    // uses the same reading for the F1 hold and for Enter-only retry.
    private async Task<TypedComposerReading> ClassifyTypedComposerAsync(
        Guid sessionId, AgentKind kind, IReadOnlyList<(Guid Id, string Body)> bodies, CancellationToken ct,
        TerminalLook? look = null)
    {
        if (bodies.Count == 0)
            return new(TypedComposerFinding.Clear, Guid.Empty);
        if (await (look?.FirstAsync(ct) ?? _runtime.TryGetLiveSnapshotAsync(sessionId, ct)) is not { } snapshot)
            return new(TypedComposerFinding.NoSnapshot, bodies[0].Id);

        if (TryReadComposerRegion(kind, snapshot.RenderedScreen, out var composer))
        {
            if (!ClaudeScreen.ComposerContentIsEmpty(composer))
                return new(TypedComposerFinding.BoxOccupied, bodies[0].Id);
            return await ComposerStaysEmptyAsync(kind, sessionId, ct, look)
                ? new(TypedComposerFinding.Clear, bodies[0].Id)
                : new(TypedComposerFinding.GhostEmpty, bodies[0].Id);
        }

        if (kind == AgentKind.ClaudeCode)
            return new(TypedComposerFinding.Unreadable, bodies[0].Id);

        foreach (var body in bodies)
        {
            if (ComposerDeliveryEvidence.HeadFragmentIsVisibleWhole(
                    snapshot.RenderedScreen, PtyInputEncoding.NormalizeBody(body.Body.Trim())))
                return new(TypedComposerFinding.HeadOccupied, body.Id);
        }

        return new(TypedComposerFinding.Clear, bodies[0].Id);
    }

    private static bool ComposerStillHoldsTypedBody(TypedComposerFinding finding) =>
        finding is TypedComposerFinding.BoxOccupied or TypedComposerFinding.HeadOccupied;

    // CARD-2742 S3: true when Claude's box is readable and not empty, false when readable and
    // empty, null with no snapshot or no readable box.
    private async Task<bool?> ClaudeBoxHoldsDraftAsync(Guid sessionId, CancellationToken ct) =>
        await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { } snapshot
        && TryReadComposerRegion(AgentKind.ClaudeCode, snapshot.RenderedScreen, out var composer)
            ? !ClaudeScreen.ComposerContentIsEmpty(composer)
            : null;

    // CARD-2809: true only when Claude's box is readable and shows this body: its head, its last lines or, for several
    // lines, a paste placeholder. Claude never collapses one line, so a placeholder there is a person's paste.
    private async Task<bool> ClaudeBoxHoldsAsync(Guid sessionId, string body, CancellationToken ct) =>
        await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { } snapshot
        && TryReadComposerRegion(AgentKind.ClaudeCode, snapshot.RenderedScreen, out var composer)
        && ComposerDeliveryEvidence.IsVisible(body.Contains('\n') ? string.Empty : composer, composer, body);

    // CARD-2822: what Claude's box shows if that is something else than this body, or something behind it. Else null.
    // A placeholder alone counts as the body, as for CARD-1505, except for a command of one line: Claude never collapses that.
    private async Task<string?> ReadOtherTextInClaudesBoxAsync(Guid sessionId, string body, CancellationToken ct, TerminalLook? look = null) =>
        await (look?.FirstAsync(ct) ?? _runtime.TryGetLiveSnapshotAsync(sessionId, ct)) is { } snapshot
        && TryReadComposerRegion(AgentKind.ClaudeCode, snapshot.RenderedScreen, out var composer)
        && !ClaudeScreen.ComposerContentIsEmpty(composer)
        && (!ComposerDeliveryEvidence.IsVisible(
                body.StartsWith('/') && !body.Contains('\n') ? composer : string.Empty, composer, body)
            || ComposerDeliveryEvidence.TextFollows(composer, body)) ? composer : null;

    // CARD-2822: the box shows the body for certain, whatever follows it. No captured Grok frame shows a message there.
    private bool BoxShowsBody(AgentKind? kind, string screen, string body) => kind switch
    {
        AgentKind.ClaudeCode => TryReadComposerRegion(AgentKind.ClaudeCode, screen, out var composer)
            && (ComposerDeliveryEvidence.IsVisible(composer, composer, body)
                || body.Contains('\n') && composer.Contains($" +{body.Count(c => c == '\n')} lines]", StringComparison.Ordinal)),
        _ => DeliveryEvidenceFor(kind).PointerComposerPrefixLength(screen, body)
            >= ComposerDeliveryEvidence.NormalizedLength(body),
    };

    private bool ComposerReadsEmpty(AgentKind? kind, string screen) => kind switch
    {
        AgentKind.ClaudeCode => TryReadComposerRegion(AgentKind.ClaudeCode, screen, out var composer)
            && ClaudeScreen.ComposerContentIsEmpty(composer),
        AgentKind.Grok => GrokComposerScreen.Classify(screen) == GrokComposerState.Empty,
        _ => DeliveryEvidenceFor(kind).CanAcceptCorrection(screen),
    };

    /// <summary>
    /// CARD-2822: how long a person's unfinished text holds a message back, from the last key. Without a limit one
    /// forgotten letter would shut the agent off, and a terminal that hangs would never be restarted.
    /// </summary>
    internal static readonly TimeSpan PersonsTextLimit = TimeSpan.FromMinutes(10);

    private enum PersonsText { None, Stands, Abandoned }

    // Text in Claude's box that no key of the server explains: a herdr pane, or a restart of the server. The time of
    // its last key is not known, so the limit runs from its last change that the queue saw.
    private readonly ConcurrentDictionary<Guid, (string Text, DateTime Since)> _unexplainedText = new();

    // CARD-2822: what the server knows of a person's keys, and Claude's box. An Esc or a deleted word can end a text
    // without the record of the keys noticing. So does a box that twice reads empty or, for Claude, as the whole body
    // and nothing else.
    private async Task<PersonsText> ReadPersonsTextAsync(Guid sessionId, AgentKind? kind, string body, CancellationToken ct)
    {
        if (_runtime.PersonsTextAge(sessionId) is not { } age)
        {
            if (kind != AgentKind.ClaudeCode || await ReadOtherTextInClaudesBoxAsync(sessionId, body, ct) is not { } other)
            {
                _unexplainedText.TryRemove(sessionId, out _);
                return PersonsText.None;
            }
            var seen = _unexplainedText.AddOrUpdate(sessionId, _ => (other, UtcNow()), (_, before) =>
                ComposerDeliveryEvidence.WholeBodyEquals(before.Text, other) ? before : (other, UtcNow()));
            return UtcNow() - seen.Since < PersonsTextLimit ? PersonsText.Stands : PersonsText.Abandoned;
        }
        var ended = await ReadsTwiceAsync(sessionId, screen => ComposerReadsEmpty(kind, screen)
            || kind == AgentKind.ClaudeCode && TryReadComposerRegion(AgentKind.ClaudeCode, screen, out var composer)
                && ComposerDeliveryEvidence.WholeBodyEquals(body, composer), ct);
        if (ended && !_runtime.IsPersonTyping(sessionId))
            return PersonsText.None;
        if (age < PersonsTextLimit)
            return PersonsText.Stands;
        // The Enter that now follows ends the record of the keys. If the terminal swallows it, the text is as old as before.
        if (kind == AgentKind.ClaudeCode && await ReadOtherTextInClaudesBoxAsync(sessionId, body, ct) is { } old)
            _unexplainedText[sessionId] = (old, UtcNow() - age);
        return PersonsText.Abandoned;
    }

    private async Task<bool> ReadsTwiceAsync(Guid sessionId, Func<string, bool> asked, CancellationToken ct, TerminalLook? look = null)
    {
        for (var time = 0; time < 2; time++)
        {
            if (time > 0 && look is null)
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(_verification.PostEvidenceSettleMs, 0, 3_000)), _timeProvider, ct);
            if (await (look is null ? _runtime.TryGetLiveSnapshotAsync(sessionId, ct)
                    : time == 0 ? look.FirstAsync(ct) : look.SecondAsync(ct)) is not { } snapshot || !asked(snapshot.RenderedScreen))
                return false;
        }
        return true;
    }

    private enum Retry { Type, EnterOnly, Wait }

    // CARD-2822: Codex and Grok show a long message as a placeholder, so a box that is not empty may still hold it. Without
    // a readable box a dialog may be open, where an Enter would choose. DeliverAsync knows what to do with an overlay.
    private async Task<Retry> HowToRetryAsync(Guid sessionId, AgentKind kind, string body, CancellationToken ct, TerminalLook? look = null)
    {
        if (kind != AgentKind.Grok && !DeliveryEvidenceFor(kind).JudgesSubmitFromComposer)
            return Retry.Type;
        if (await (look?.FirstAsync(ct) ?? _runtime.TryGetLiveSnapshotAsync(sessionId, ct)) is not { } snapshot)
            return Retry.Wait;
        if (ShowsTerminalOverlay(kind, snapshot.RenderedScreen)
            || await ReadsTwiceAsync(sessionId, screen => ComposerReadsEmpty(kind, screen), ct, look))
            return Retry.Type;
        return BoxHoldsText(kind, snapshot.RenderedScreen, body) ? Retry.EnterOnly : Retry.Wait;
    }

    // The box is readable for certain and holds some text. Several rows are certain only if they are this body.
    private bool BoxHoldsText(AgentKind? kind, string screen, string body) => kind switch
    {
        AgentKind.ClaudeCode => TryReadComposerRegion(AgentKind.ClaudeCode, screen, out var composer)
            && !ClaudeScreen.ComposerContentIsEmpty(composer),
        AgentKind.Grok => GrokComposerScreen.HoldsText(screen) || GrokComposerScreen.BoxShows(screen, body),
        _ => DeliveryEvidenceFor(kind) is var evidence
            && (evidence.ComposerHoldsText(screen) || evidence.ComposerShows(screen, body)),
    };

    /// <summary>
    /// CARD-2836: the message stands in the box, so an Enter submits it. A swallowed Enter leaves everything from the message
    /// to the end of the screen as it was, for every provider and however many rows the box has. A submitted message stands
    /// in the conversation, with something else below it. Only a box that is known for certain may have changed below it.
    /// </summary>
    private bool StillInBox(AgentKind? kind, string? before, string screen, string body) =>
        !ComposerReadsEmpty(kind, screen) // A prompt that waits in Grok stands directly above the empty box.
        && (ComposerDeliveryEvidence.StandsAsBefore(before, screen, body)
            || (kind == AgentKind.Grok ? GrokComposerScreen.BoxShows(screen, body) : BoxHoldsText(kind, screen, body)));

    private bool MayBeDialog(AgentKind? kind, string? before, string screen, string body) =>
        !ComposerReadsEmpty(kind, screen) && !StillInBox(kind, before, screen, body);

    // A later pass has no screen of before the Enter to compare with. Claude's writes are guarded by the runner.
    private async Task<bool> LeftTheBoxAsync(Guid sessionId, AgentKind kind, string body, CancellationToken ct) =>
        kind != AgentKind.ClaudeCode && await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { } snapshot
        && !StillInBox(kind, null, snapshot.RenderedScreen, body);

    private bool CanReadBoxOf(AgentKind? kind) =>
        kind is AgentKind.ClaudeCode or AgentKind.Grok || DeliveryEvidenceFor(kind).JudgesSubmitFromComposer;

    // Shared CARD-0650 screen judgement: Claude's box must read empty twice; a hidden or
    // unreadable box holds even when a collapsed paste has no visible body head.
    private async Task<bool> TypedBodiesBlockComposerAsync(
        Guid sessionId, AgentKind kind, IReadOnlyList<(Guid Id, string Body)> bodies,
        string what, CancellationToken ct, bool bufferedPointer = false)
    {
        if (bodies.Count == 0)
            return false;
        // A screenshot cannot show that a previously written Codex input FIFO has drained.
        // The caller has already applied CARD-0266's transcript and generation release rules.
        if (bufferedPointer) return true;
        // Only watchdog attempts have an audited release endpoint. Canceled queue rows release
        // through transcript, composer or generation evidence, never that endpoint.
        var release = what == "expectation nudge"
            ? ExpectationHoldAudit.ReleaseRoute(sessionId)
            : "a later submitted UserPrompt, a cleared composer, or a new session generation";
        var reading = await ClassifyTypedComposerAsync(sessionId, kind, bodies, ct);
        switch (reading.Finding)
        {
            case TypedComposerFinding.NoSnapshot:
                _logger.LogInformation(
                    "Holding input to session {SessionId}: {Count} {What}(s) of this generation, starting "
                    + "with {BodyId}, no transcript release evidence, and no rendered snapshot to show the composer empty",
                    sessionId, bodies.Count, what, reading.BodyId);
                return true;
            case TypedComposerFinding.Clear:
                return false;
            case TypedComposerFinding.GhostEmpty:
                _logger.LogWarning(
                    "Holding input to session {SessionId}: {What} {BodyId} has no transcript release "
                    + "evidence, and the composer read empty on one snapshot but not on the next. Release: {Release}",
                    sessionId, what, reading.BodyId, release);
                return true;
            case TypedComposerFinding.BoxOccupied:
                _logger.LogWarning(
                    "Holding input to session {SessionId}: {What} {BodyId} has no transcript release "
                    + "evidence, and the composer is not empty. Release: {Release}",
                    sessionId, what, reading.BodyId, release);
                return true;
            case TypedComposerFinding.Unreadable:
                _logger.LogWarning(
                    "Holding input to session {SessionId}: {What} {BodyId} has no transcript release "
                    + "evidence, and Claude's composer cannot be read to show it empty. Release: {Release}",
                    sessionId, what, reading.BodyId, release);
                return true;
            case TypedComposerFinding.HeadOccupied:
                _logger.LogWarning(
                    "Holding input to session {SessionId}: {What} {BodyId} has no transcript release "
                    + "evidence, and is still visible whole on screen. Release: {Release}",
                    sessionId, what, reading.BodyId, release);
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Repair 5 (review 97ea55ef): the second look behind an empty composer reading. A stale ghost
    /// frame (the body's tail, then an empty box above the hint bar) reads as a live, empty composer
    /// on its own while the body still stands in the real one. One empty snapshot is not evidence
    /// (CARD-0299), so the composer counts as empty only when a snapshot PostEvidenceSettleMs later
    /// is readable and empty too.
    /// </summary>
    private async Task<bool> ComposerStaysEmptyAsync(AgentKind kind, Guid sessionId, CancellationToken ct, TerminalLook? look = null)
    {
        var settle = TimeSpan.FromMilliseconds(Math.Clamp(_verification.PostEvidenceSettleMs, 0, 3_000));
        if (look is null && settle > TimeSpan.Zero)
            await Task.Delay(settle, _timeProvider, ct);
        return await (look?.SecondAsync(ct) ?? _runtime.TryGetLiveSnapshotAsync(sessionId, ct)) is { } later
            && TryReadComposerRegion(kind, later.RenderedScreen, out var composer)
            && ClaudeScreen.ComposerContentIsEmpty(composer);
    }

    /// <summary>
    /// The composer's content for a kind whose rendered composer can be told apart from the
    /// conversation: Claude's bottom box. Codex, Grok and the rest have no reliable region here;
    /// false keeps the whole-screen rule for them. A Claude frame without a readable box holds.
    /// CARD-2742 S1: a box taller than the screen reads as its visible tail, which is never empty.
    /// </summary>
    private static bool TryReadComposerRegion(AgentKind kind, string renderedScreen, out string content)
    {
        content = string.Empty;
        return kind == AgentKind.ClaudeCode
            && (ClaudeScreen.TryReadComposer(renderedScreen, out content)
                || ClaudeScreen.TryReadOverflowedComposer(renderedScreen, out content));
    }

    /// <summary>
    /// CARD-0650 S4 repair 3. The operator's audited release of an expectation-watchdog composer
    /// hold on <paramref name="sessionId"/>: every Attempting, Uncertain or Unconfirmed attempt of
    /// the current generation becomes Released, with a comment on its audit card and a Check note on
    /// its subject tasks. Under the session lock, so it cannot interleave with a send. It never types,
    /// never touches the queue, and never clears operator debt. A session with no hold releases nothing.
    /// <para>Repair 4 (review 8adb4cd6): <paramref name="releasedBy"/> is the operator the route
    /// authenticated (the CARD-0658 operator token); it is written into every audit entry. A watchdog
    /// send records its outcome before it lets go of the same lock, so an Attempting attempt seen
    /// here is an interrupted one, never a send in flight.</para>
    /// </summary>
    public async Task<ExpectationHoldReleaseResult> ReleaseExpectationHoldAsync(
        Guid sessionId, string? reason, string releasedBy, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(releasedBy);
        var why = (reason ?? string.Empty).Trim();
        if (why.Length == 0)
            throw new ValidationException("reason", "A reason is required to release an expectation-watchdog hold.");
        if (why.Length > MaxExpectationReleaseReasonChars)
            throw new ValidationException("reason", $"The reason must be at most {MaxExpectationReleaseReasonChars} characters.");

        var sessionLock = GetLock(sessionId);
        await sessionLock.WaitAsync(ct);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var startedAt = await store.FindSessionStartedAtAsync(sessionId, ct)
                ?? throw new NotFoundException("Session", sessionId);
            var generation = SessionGeneration.Normalize(startedAt);

            var attempts = await store.ListHoldingNudgesAsync(sessionId, ct);
            var holding = ExpectationHoldAudit.HoldingInCurrentGenerations(
                attempts, new Dictionary<Guid, DateTime> { [sessionId] = generation });

            var released = new List<Guid>();
            var now = UtcNow();
            await using var tx = await store.BeginAsync(ct);
            foreach (var nudge in holding)
            {
                var token = Guid.NewGuid();
                var rows = await store.ReleaseExpectationAttemptAsync(nudge.Id, nudge.AttemptState, token, ct);
                if (rows != 1)
                    continue;
                await store.AddExpectationAuditAsync(
                    nudge.AuditCommentId, nudge.CheckEventIdsJson,
                    ExpectationHoldAudit.ReleasedNote(nudge.Id, sessionId, generation, nudge.AttemptState, releasedBy, why),
                    ExpectationHoldAudit.ReleaseAuthor(releasedBy), now, ct);
                released.Add(nudge.Id);
            }
            await store.SaveAsync(ct);
            await tx.CommitAsync(ct);

            if (released.Count > 0)
            {
                _logger.LogWarning(
                    "Operator {ReleasedBy} released the expectation composer hold on session {SessionId} for nudge(s) {NudgeIds}: {Reason}",
                    releasedBy, sessionId, string.Join(", ", released), why);
            }
            return new ExpectationHoldReleaseResult(sessionId, released);
        }
        finally
        {
            sessionLock.Release();
        }
    }

    private const int MaxExpectationReleaseReasonChars = 1000;

    private async Task EnsureNoUnconfirmedExpectationBodyAsync(Guid sessionId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        if (await ExpectationBodyBlocksCurrentGenerationAsync(store, sessionId, ct))
            throw new ConflictException(UnconfirmedExpectationBodyReason(sessionId), "expectation_prompt_unconfirmed");
    }

    /// <summary><see cref="ExpectationBodyBlocksComposerAsync"/> at the session's current generation.</summary>
    private async Task<bool> ExpectationBodyBlocksCurrentGenerationAsync(
        ISessionMessageQueueStore store, Guid sessionId, CancellationToken ct)
    {
        var startedAt = await store.FindSessionStartedAtAsync(sessionId, ct);
        return startedAt is { } started
            && await ExpectationBodyBlocksComposerAsync(store, sessionId, SessionGeneration.Normalize(started), ct);
    }

    /// <summary>
    /// CARD-0650 review D2. With both overlay arms off there is no Escape to clear a measured overlay
    /// or question popup, so the watchdog must not type into one: its body would be discarded, or
    /// become the answer to a live question. Detection only, never a key.
    /// </summary>
    private static bool ShowsTerminalOverlay(AgentKind kind, string renderedScreen) =>
        GrokQuestionPopup.IsPresent(renderedScreen)
        || ProviderContractCatalog.For(kind).TerminalOverlay.DetectFragments.Any(f =>
            ComposerDeliveryEvidence.FragmentIsVisible(renderedScreen, f));
}

/// <summary>Adapter from the watchdog's I/O seam to the real queue service.</summary>
public sealed class SessionQueueExpectationPromptSender(SessionMessageQueueService queue) : IExpectationPromptSender
{
    public Task<ExpectationSendResult> SendAsync(
        Guid sessionId,
        DateTime expectedGeneration,
        Guid ownerAgentId,
        string body,
        Func<ExpectationSendAttempt, CancellationToken, Task<bool>> commitAttempt,
        CancellationToken ct,
        Func<ExpectationSendResult, CancellationToken, Task>? recordOutcome = null) =>
        queue.SendExpectationNowAsync(sessionId, expectedGeneration, ownerAgentId, body, commitAttempt, ct, recordOutcome);
}
