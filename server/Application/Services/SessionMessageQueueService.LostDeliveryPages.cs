using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

public sealed partial class SessionMessageQueueService
{
    /// <summary>
    /// CARD-2746: the only place a lost queued delivery pages. Looks at rows that were tried and
    /// are still Pending or typed and never submitted, and pages each needed row that no automatic retry is owed
    /// (<see cref="DeliveryFailurePage.Owed"/>) exactly once. Runs for one session after every
    /// failed attempt, and for every session on each stranded-queue watchdog tick, which is what
    /// catches a crash on the last try and a session that ends before its retry. Reconcile late
    /// briefs under the queue lock even when the session no longer admits input.
    /// </summary>
    internal async Task<int> PageLostDeliveriesAsync(Guid? sessionId, CancellationToken ct)
    {
        var paged = 0;
        var now = UtcNow();
        var missed = DeliveryFailurePage.Missed(now - DeliveryFailurePage.Window, now - InterruptedAttemptAge);
        List<Guid> sessionIds;
        try
        {
            if (sessionId is Guid one) sessionIds = [one];
            else
            {
                await using var lookup = _scopeFactory.CreateAsyncScope();
                sessionIds = await lookup.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>()
                    .ListDistinctSessionIdsAsync(missed, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Lost-delivery page pass failed (session {SessionId})", sessionId);
            return 0;
        }

        foreach (var sid in sessionIds)
        {
            try
            {
                // Discard a failed save's tracked changes before moving to another session.
                await using var scope = _scopeFactory.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
                var cache = scope.ServiceProvider.GetService<IMemoryCache>();
                // Failure handlers already hold this lock. A sweep leaves a busy queue for its next tick.
                var gate = sessionId is null ? GetLock(sid) : null;
                if (gate is not null && !await gate.WaitAsync(0, ct)) continue;
                List<SessionQueuedMessage> rows;
                AgentSession? session;
                try
                {
                    rows = await store.ListTrackedForSessionAsync(sid, missed, orderBySequence: true, ct);
                    if (rows.Count == 0) continue;
                    session = await store.FindSessionUntrackedAsync(sid, ct);
                    if (session is not null)
                        await ReconcileMissedMessagesAsync(store, session, rows, now, cache, ct);
                }
                finally
                {
                    gate?.Release();
                }
                if (scope.ServiceProvider.GetService<IAlertStore>() is not { } alertStore
                    || scope.ServiceProvider.GetService<IAlertService>() is not { } alerts) continue;
                rows.RemoveAll(m => m.LastDeliveryStartedAt is null || m.LastDeliveryStartedAt < now - DeliveryFailurePage.Window);
                await ExcludeSettledTaskMessagesAsync(store, session, rows, cache, ct);
                // CARD-2850: what a dialog held for an hour had its alert within that hour. A page would be the second one.
                foreach (var row in rows.Where(WasForgotten).ToList())
                    if (await store.HasIncidentSinceAsync(sid, UnknownInputReason, row.LastDeliveryStartedAt!.Value, ct,
                            until: row.LastDeliveryStartedAt.Value + InterruptedAttemptWindow))
                        rows.Remove(row);
                if (rows.Count == 0)
                    continue;

                var agent = await store.FindAgentByPersistentSessionAsync(sid.ToString("D"), ct);
                bool? channelBound = null;
                foreach (var row in rows)
                {
                    if ((DeliveryFailurePage.Owed(row, session, agent, MaxAttempts)
                            ?? await OwedToPointerAsync(store, session, row, now, ct)) is not { } reason
                        || await alertStore.ExistsAsync(row.Id, ct))
                        continue;

                    // CARD-2850: what was parked in a session at one moment has one page. Its key names the moment, as the database holds it.
                    var together = rows.Where(m => WasForgotten(m) && m.DeliveryVerdictAt == row.DeliveryVerdictAt).ToList();
                    if (together.Count > 0
                        && await store.HasAlertSinceAsync(DeliveryFailurePage.ForgottenKey(sid, row.DeliveryVerdictAt!.Value),
                            row.DeliveryVerdictAt.Value, ct))
                        continue;

                    channelBound ??= agent is not null && await store.AgentHasChatChannelAsync(agent.Id, ct);
                    await alerts.TryRaiseAsync(row.Id, DeliveryFailurePage.Alert(row, sid, agent, reason, MaxAttempts,
                        channelBound.Value, IsCompactCommand(session?.AgentKind, row.Body),
                        reason == DeliveryFailurePage.Reason.SessionEnded || session is null
                            ? null : (await AskSendNowAsync(store, session, row, ct)).Why, together), ct);
                    paged++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Lost-delivery reconciliation failed for session {SessionId}", sid);
            }
        }
        return paged;
    }

    // CARD-2949: a prompt can arrive after the composer deadline and keep the delegate busy until exit.
    // Only the stored UserPrompt counts. No input, retry charge or change to an incomplete attempt.
    private async Task ReconcileMissedMessagesAsync(ISessionMessageQueueStore store, AgentSession session,
        List<SessionQueuedMessage> rows, DateTime now, IMemoryCache? cache, CancellationToken ct)
    {
        var changed = false;
        long? frontier = null;
        foreach (var row in rows)
        {
            if (row.SourceTaskSupervisionNoticeId is { } id && DeliveryFailurePage.SessionEnded(session))
            {
                var notice = await store.FindSupervisionNoticeAsync(id, ct);
                if (notice is null || !IsOwnFailureNotice(notice, session.Id)) continue;
                row.Status = QueuedMessageStatus.Canceled;
                row.CanceledAt = now;
                if (notice.State == TaskSupervisionNoticeState.Pending)
                {
                    notice.State = TaskSupervisionNoticeState.NotApplicable;
                    notice.ReasonCode = "session_exit_recorded";
                }
                changed = true;
                continue;
            }
            if (row.Origin != QueuedMessageOrigin.Delegation || row.ExecutionTaskId is null
                || row.LastDeliveryStartedAt is not { } started || row.LastDeliveryGeneration is not { } generation
                || !SessionGeneration.Equal(generation, session.StartedAt)
                || IsCompactCommand(session.AgentKind, row.Body) || !PromptSubmissionMatch.RequiresTextMatch(row.Body)) continue;
            // Avoid rereading entire prompts for an unchanged transcript. A later entry or a
            // different attempt immediately reopens the search, including after settlement.
            var key = ("missed-brief", row.Id, generation, started, row.LastDeliveryBaselineSequence);
            if (cache is not null)
            {
                frontier ??= await store.MaxTranscriptSequenceAsync(session.Id, ct) ?? 0;
                if (cache.TryGetValue(key, out long scanned) && scanned == frontier) continue;
            }
            var receipt = await ReadBriefReceiptAsync(store, session.Id, row.Body, generation, started,
                row.LastDeliveryBaselineSequence, row.SpecialistInputPolicyJson is not null, ct);
            if (!receipt.Complete)
            {
                cache?.Set(key, frontier, TimeSpan.FromMinutes(5));
                continue;
            }

            row.Status = QueuedMessageStatus.Sent;
            row.SentAt = now;
            row.DeliveryVerdict = DeliveryVerdict.LateConfirmed;
            row.DeliveryVerdictAt = now;
            row.RemoteSpillBody = null;
            changed = true;
        }
        if (!changed) return;
        await store.SaveAsync(ct);
        rows.RemoveAll(m => m.Status == QueuedMessageStatus.Canceled || m.DeliveryVerdict == DeliveryVerdict.LateConfirmed);
        await PublishQueueChangedAsync(await GetQueueAsync(session.Id, ct), ct);
    }

    private bool WasForgotten(SessionQueuedMessage row) => row.DeliveryVerdict == DeliveryVerdict.NoTranscriptRecord
        && row.DeliveryVerdictAt - row.LastDeliveryStartedAt >= InterruptedAttemptWindow;

    private static bool IsOwnFailureNotice(TaskSupervisionNotice notice, Guid sessionId) =>
        notice.Purpose == TaskSupervisionNoticePurpose.FailureDelegate
        && notice.SessionId == sessionId && notice.RecipientSessionId == sessionId;

    // Filter before grouping. A delegation's SourceTaskId identifies a report owed to the caller.
    // Only ExecutionTaskId makes that row a brief for the delegate.
    private async Task ExcludeSettledTaskMessagesAsync(ISessionMessageQueueStore store, AgentSession? session,
        List<SessionQueuedMessage> rows, IMemoryCache? cache, CancellationToken ct)
    {
        static Guid? TaskOf(SessionQueuedMessage m) => m.Origin switch
        {
            QueuedMessageOrigin.Delegation => m.ExecutionTaskId,
            QueuedMessageOrigin.Check or QueuedMessageOrigin.Supervision => m.SourceTaskId,
            QueuedMessageOrigin.System => m.ExecutionTaskId ?? m.SourceTaskId,
            _ => null,
        };

        var ids = rows.Select(TaskOf).OfType<Guid>().Distinct().ToList();
        if (ids.Count == 0) return;
        var settled = (await store.ListTaskStatusesAsync(ids, ct))
            .Where(t => AgentTaskService.IsSettled(t.Status)).Select(t => t.Id).ToHashSet();
        for (var i = rows.Count - 1; i >= 0; i--)
        {
            var row = rows[i];
            if (TaskOf(row) is not { } task || !settled.Contains(task)) continue;
            // At exit reconciliation already removed self-notices. Parent notices remain owed.
            if (row.Origin == QueuedMessageOrigin.Supervision
                && (DeliveryFailurePage.SessionEnded(session) || row.SourceTaskSupervisionNoticeId is not { } id
                    || await store.FindSupervisionNoticeAsync(id, ct) is not { } notice
                    || !IsOwnFailureNotice(notice, row.AgentSessionId))) continue;
            var key = ("settled-delivery", row.Id);
            if (cache is null || !cache.TryGetValue(key, out _))
            {
                _logger.LogInformation("Skipped delivery alert for message {MessageId} of settled task {TaskId}", row.Id, task);
                cache?.Set(key, true, DeliveryFailurePage.Window);
            }
            rows.RemoveAt(i);
        }
    }

    // CARD-2844: this process gets no second copy of a brief that names a file (CARD-1521), so no retry of it is owed. Its
    // record has as long to come as a person's text may stand.
    private async Task<DeliveryFailurePage.Reason?> OwedToPointerAsync(
        ISessionMessageQueueStore store, AgentSession? session, SessionQueuedMessage row, DateTime now, CancellationToken ct) =>
        session is not null && IsCodexPointer(session.AgentKind, row)
            && now - row.LastDeliveryStartedAt >= PersonsTextLimit
            && !DeliveryGenerationChanged(row, SessionGeneration.Normalize(session.StartedAt))
            && !await ReadWorkingAsync(store, session.Id, ct)
            ? DeliveryFailurePage.Reason.NoSecondCopy : null;

    /// <summary>
    /// CARD-2837: what <see cref="SendNowAsync"/> would answer for this row at the moment, in its order. The page, the queue and
    /// the attention list all take their advice from here. It only reads.
    /// </summary>
    private async Task<SendNowAnswer> AskSendNowAsync(ISessionMessageQueueStore store, AgentSession session,
        SessionQueuedMessage row, CancellationToken ct, TerminalLook? look = null)
    {
        var kind = session.AgentKind;
        look ??= LookOnce(session.Id);
        if (row.MaintenanceKind is RemoteControlMaintenanceKind.AutomaticArm or RemoteControlMaintenanceKind.LegacyUnclassified)
            return new(SendNowState.Refused, "the queue sends this command itself");
        if (!look.SessionAsked)
            (look.SessionRefuses, look.SessionAsked) = (await AskSessionAsync(store, session, look, ct), true);
        if (look.SessionRefuses is { } refused)
            return refused;
        if (StandingResumeNote.IsNote(row) && row.RuntimeActionKey != StandingResumeNote.Key(session.StartedAt))
            return new(SendNowState.Refused, "it belongs to an earlier start of the session");
        if (row.SourceTaskSupervisionNoticeId is not null && await ReadWorkingAsync(store, session.Id, ct))
            return new(SendNowState.Refused, "the agent is in a turn");
        if (kind != AgentKind.ClaudeCode && IsCorrection(row))
            return (await look.FirstAsync(ct))?.RenderedScreen is not { } now ? new(SendNowState.Unknown, NoReadableBox)
                : ComposerReadsEmpty(kind, now) ? new(SendNowState.Accepts)
                : BoxHoldsText(kind, now, row.Body) ? new(SendNowState.SomebodysText, "text stands in the terminal")
                : new(SendNowState.NoInputBox, NoReadableBox);
        if (!WasTyped(row, kind))
            return new(SendNowState.Accepts);
        var sameProcess = !DeliveryGenerationChanged(row, SessionGeneration.Normalize(session.StartedAt));
        if (sameProcess && PointerFor(kind, row) is { } pointer)
            return (await ObservePointerAsync(session.Id, row.Body, pointer, ct, look)).CompleteComposer
                ? new(SendNowState.Accepts) : new(SendNowState.Refused, "a running session gets no second copy of it");
        if (await SomebodysTextStandsAsync(session.Id, kind, row.Body, look, ct))
            return new(SendNowState.SomebodysText, "somebody's text stands in the terminal");
        if (kind != AgentKind.ClaudeCode)
            return await look.FirstAsync(ct) is null ? new(SendNowState.Unknown, NoReadableBox)
                // A new process does not hold the message, so "Send now" types it whatever the terminal shows.
                : !sameProcess || await HowToRetryAsync(session.Id, kind, row.Body, ct, look) != Retry.Wait
                    ? new(SendNowState.Accepts) : new(SendNowState.NoInputBox, NoReadableBox);
        var box = (await ClassifyTypedComposerAsync(session.Id, kind, [(row.Id, row.Body)], ct, look)).Finding;
        if (sameProcess && ComposerStillHoldsTypedBody(box))
            return new(SendNowState.Accepts);
        if (box == TypedComposerFinding.Clear)
            return sameProcess && IsCompactCommand(kind, row.Body)
                ? new(SendNowState.CompactTyped, "this /compact was already typed") : new(SendNowState.Accepts);
        return new(box switch
        {
            TypedComposerFinding.Unreadable => SendNowState.NoInputBox,
            TypedComposerFinding.BoxOccupied => SendNowState.SomebodysText,
            _ => SendNowState.Unknown,
        }, "the terminal shows no empty input box");
    }

    private const string NoReadableBox = "the terminal shows no readable input box";

    /// <summary>What refuses every message of the session, or null.</summary>
    private async Task<SendNowAnswer?> AskSessionAsync(
        ISessionMessageQueueStore store, AgentSession session, TerminalLook look, CancellationToken ct)
    {
        if (session.Status != SessionStatus.Running)
            return new(SendNowState.NotRunning, "the session is not running");
        // The fence itself also pulls the transcript and settles the note, which a look must not do.
        if (await HasResumeReceiptObligationAsync(session.Id, ct))
            return new(SendNowState.Refused, "the resume of the session is not confirmed");
        try
        {
            await EnsureRulesAllowOrdinaryInputAsync(session.Id, ct);
            await EnsureNoUnconfirmedExpectationBodyAsync(session.Id, ct);
        }
        catch (ConflictException)
        {
            return new(SendNowState.Refused, "an earlier input is not finished");
        }
        if (await ReadDialogWithholdAsync(store, session.Id, includeOverflow: false, ct) is { } withhold)
            return new(withhold.Code == ConditionalInputOutcomes.ModalBlocked ? SendNowState.DialogOpen : SendNowState.Unknown,
                withhold.Text);
        return session.AgentKind == AgentKind.Grok && (await ReadWorkingAsync(store, session.Id, ct)
                || GrokComposerScreen.IsBusy((await look.FirstAsync(ct))?.RenderedScreen))
            ? new(SendNowState.GrokInTurn, "Grok is in a turn") : null;
    }

    // ReadPersonsTextAsync without its notes: a look must not start the time after which an unexplained text counts as abandoned.
    private async Task<bool> SomebodysTextStandsAsync(
        Guid sessionId, AgentKind kind, string body, TerminalLook look, CancellationToken ct)
    {
        if (_runtime.PersonsTextAge(sessionId) is { } age)
            return age < PersonsTextLimit && (_runtime.IsPersonTyping(sessionId)
                || !await ReadsTwiceAsync(sessionId, screen => ComposerReadsEmpty(kind, screen)
                    || kind == AgentKind.ClaudeCode && TryReadComposerRegion(kind, screen, out var composer)
                        && ComposerDeliveryEvidence.WholeBodyEquals(body, composer), ct, look));
        return kind == AgentKind.ClaudeCode && await ReadOtherTextInClaudesBoxAsync(sessionId, body, ct, look) is { } other
            && !(_unexplainedText.TryGetValue(sessionId, out var seen) && ComposerDeliveryEvidence.WholeBodyEquals(seen.Text, other)
                && UtcNow() - seen.Since >= PersonsTextLimit);
    }

    /// <summary>CARD-2832: for this long somebody may type in the terminal in front of a message before the operator hears of it.</summary>
    internal static readonly TimeSpan HeldByDraftPageAfter = TimeSpan.FromMinutes(60);

    // A key every few minutes holds a message back all day (CARD-2822). The hour runs from the first incident since the
    // message exists, so another attempt does not start it again. One page covers every message that waited at that time.
    private async Task PageHeldByDraftAsync(Guid sessionId, SessionQueuedMessage head, CancellationToken ct)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            if (scope.ServiceProvider.GetService<IAlertStore>() is not { } alertStore
                || scope.ServiceProvider.GetService<IAlertService>() is not { } alerts
                || !await store.HasIncidentSinceAsync(sessionId, HeldByDraftReason, head.CreatedAt, ct, UtcNow() - HeldByDraftPageAfter)
                || await store.HasAlertSinceAsync(DeliveryFailurePage.HeldByDraftKey(sessionId), head.CreatedAt, ct)
                || await alertStore.ExistsAsync(head.Id, ct)) // The page of a lost delivery named it already.
                return;
            var agent = await store.FindAgentByPersistentSessionAsync(sessionId.ToString("D"), ct);
            await alerts.TryRaiseAsync(Guid.NewGuid(), DeliveryFailurePage.HeldByDraft(head, sessionId, agent, UtcNow(),
                agent is not null && await store.AgentHasChatChannelAsync(agent.Id, ct)), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Page for a message held by a person's text failed (session {SessionId})", sessionId);
        }
    }
}
