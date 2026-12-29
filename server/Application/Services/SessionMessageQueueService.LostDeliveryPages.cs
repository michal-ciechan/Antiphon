using System.Collections.Concurrent;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

public sealed partial class SessionMessageQueueService
{
    /// <summary>
    /// CARD-2746: the only place a lost queued delivery pages. Looks at rows that were tried and
    /// are still Pending or typed and never submitted, and pages each one that no automatic retry is owed
    /// (<see cref="DeliveryFailurePage.Owed"/>) exactly once. Runs for one session after every
    /// failed attempt, and for every session on each stranded-queue watchdog tick, which is what
    /// catches a crash on the last try and a session that ends before its retry. Reads only; it
    /// never changes a row, so it needs no queue lock.
    /// </summary>
    internal async Task<int> PageLostDeliveriesAsync(Guid? sessionId, CancellationToken ct)
    {
        var paged = 0;
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var alertStore = scope.ServiceProvider.GetService<IAlertStore>();
            var alerts = scope.ServiceProvider.GetService<IAlertService>();
            if (alertStore is null || alerts is null)
                return 0;

            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var now = UtcNow();
            var missed = DeliveryFailurePage.Missed(now - DeliveryFailurePage.Window, now - InterruptedAttemptAge);
            var sessionIds = sessionId is Guid one ? [one] : await store.ListDistinctSessionIdsAsync(missed, ct);
            foreach (var sid in sessionIds)
            {
                var rows = await store.ListTrackedForSessionAsync(sid, missed, orderBySequence: true, ct);
                // CARD-2850: what a dialog held for an hour had its alert within that hour. A page would be the second one.
                foreach (var row in rows.Where(WasForgotten).ToList())
                    if (await store.HasIncidentSinceAsync(sid, UnknownInputReason, row.LastDeliveryStartedAt!.Value, ct,
                            until: row.LastDeliveryStartedAt.Value + InterruptedAttemptWindow))
                        rows.Remove(row);
                if (rows.Count == 0)
                    continue;

                var session = await store.FindSessionUntrackedAsync(sid, ct);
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
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Lost-delivery page pass failed (session {SessionId})", sessionId);
        }

        return paged;
    }

    private bool WasForgotten(SessionQueuedMessage row) => row.DeliveryVerdict == DeliveryVerdict.NoTranscriptRecord
        && row.DeliveryVerdictAt - row.LastDeliveryStartedAt >= InterruptedAttemptWindow;

    // CARD-2844: this process gets no second copy of a brief that names a file (CARD-1521), so no retry of it is owed. Its
    // record has as long to come as a person's text may stand.
    private async Task<DeliveryFailurePage.Reason?> OwedToPointerAsync(
        ISessionMessageQueueStore store, AgentSession? session, SessionQueuedMessage row, DateTime now, CancellationToken ct) =>
        session is not null && IsCodexPointer(session.AgentKind, row)
            && now - row.LastDeliveryStartedAt >= PersonsTextLimit
            && !DeliveryGenerationChanged(row, SessionGeneration.Normalize(session.StartedAt))
            && !await ReadWorkingAsync(store, session.Id, ct)
            && (await ListSettledTasksAsync(store, [row], ct)).Count == 0
            ? DeliveryFailurePage.Reason.NoSecondCopy : null;

    /// <summary>
    /// CARD-2837: what <see cref="SendNowAsync"/> would answer for this row at the moment, in its order. The page, the queue and
    /// the attention list all take their advice from here. It only reads.
    /// </summary>
    private async Task<SendNowAnswer> AskSendNowAsync(
        ISessionMessageQueueStore store, AgentSession session, SessionQueuedMessage row, CancellationToken ct)
    {
        var kind = session.AgentKind;
        if (session.Status != SessionStatus.Running)
            return new(SendNowState.NotRunning, "the session is not running");
        if (row.MaintenanceKind is RemoteControlMaintenanceKind.AutomaticArm or RemoteControlMaintenanceKind.LegacyUnclassified)
            return new(SendNowState.Refused, "the queue sends this command itself");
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
        if (kind == AgentKind.Grok && await IsGrokInTurnAsync(store, session.Id, ct))
            return new(SendNowState.GrokInTurn, "Grok is in a turn");
        if (!WasTyped(row, kind))
            return new(SendNowState.Accepts);
        var sameProcess = !DeliveryGenerationChanged(row, SessionGeneration.Normalize(session.StartedAt));
        if (sameProcess && PointerFor(kind, row) is { } pointer)
            return (await ObservePointerAsync(session.Id, row.Body, pointer, ct)).CompleteComposer
                ? new(SendNowState.Accepts) : new(SendNowState.Refused, "a running session gets no second copy of it");
        if (await SomebodysTextStandsAsync(session.Id, kind, row.Body, ct))
            return new(SendNowState.SomebodysText, "somebody's text stands in the terminal");
        if (kind != AgentKind.ClaudeCode)
            return !sameProcess || await HowToRetryAsync(session.Id, kind, row.Body, ct) != Retry.Wait
                ? new(SendNowState.Accepts)
                : new(await _runtime.TryGetLiveSnapshotAsync(session.Id, ct) is null ? SendNowState.Unknown : SendNowState.NoInputBox,
                    "the terminal shows no readable input box");
        var box = (await ClassifyTypedComposerAsync(session.Id, kind, [(row.Id, row.Body)], ct)).Finding;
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

    // ReadPersonsTextAsync without its notes: a look must not start the time after which an unexplained text counts as abandoned.
    private async Task<bool> SomebodysTextStandsAsync(Guid sessionId, AgentKind kind, string body, CancellationToken ct)
    {
        if (_runtime.PersonsTextAge(sessionId) is { } age)
            return age < PersonsTextLimit && (_runtime.IsPersonTyping(sessionId)
                || !await ReadsTwiceAsync(sessionId, screen => ComposerReadsEmpty(kind, screen)
                    || kind == AgentKind.ClaudeCode && TryReadComposerRegion(kind, screen, out var composer)
                        && ComposerDeliveryEvidence.WholeBodyEquals(body, composer), ct));
        return kind == AgentKind.ClaudeCode && await ReadOtherTextInClaudesBoxAsync(sessionId, body, ct) is { } other
            && !(_unexplainedText.TryGetValue(sessionId, out var seen) && ComposerDeliveryEvidence.WholeBodyEquals(seen.Text, other)
                && UtcNow() - seen.Since >= PersonsTextLimit);
    }

    /// <summary>The attention list is read every few seconds. So many parked rows get a look at their terminal, all at once.</summary>
    internal const int ParkedLooksPerRead = 8;

    /// <summary>All looks of one read together may take this long. A box is only empty after two looks half a second apart.</summary>
    internal static readonly TimeSpan ParkedLookLimit = TimeSpan.FromMilliseconds(1_500);

    /// <summary>A terminal that did not answer is not asked again for so long, so a runner that is away costs one short wait.</summary>
    internal static readonly TimeSpan ParkedLookPause = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<Guid, DateTime> _silentTerminals = new();

    /// <summary>
    /// CARD-2837: the text of parked rows, and whether "Send now" works. Without a look, or without an answer in time, the
    /// text says only what the database shows.
    /// </summary>
    internal async Task<IReadOnlyDictionary<Guid, ParkedMessageView>> DescribeParkedAsync(
        IReadOnlyList<ParkedRow> rows, bool look, CancellationToken ct)
    {
        var views = rows.ToDictionary(row => row.Id, ParkedMessageText.Write);
        var asked = !look ? [] : rows
            .Where(row => row.Session == SessionStatus.Running
                && row.Verdict is not (DeliveryVerdict.Truncated or DeliveryVerdict.ForbiddenBody)
                && !(_silentTerminals.TryGetValue(row.SessionId, out var until) && UtcNow() < until))
            .Take(ParkedLooksPerRead).ToList();
        if (asked.Count == 0)
            return views;
        // Real time: this bounds what a reader waits for.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ParkedLookLimit);
        var states = await Task.WhenAll(asked.Select(row => LookAsync(row.Id, row.SessionId, limit.Token, ct)));
        foreach (var (row, state) in asked.Zip(states))
            views[row.Id] = ParkedMessageText.Write(row.Verdict, state);
        return views;
    }

    private async Task<SendNowState> LookAsync(Guid messageId, Guid sessionId, CancellationToken limit, CancellationToken ct)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            if (await store.FindSessionUntrackedAsync(sessionId, limit) is not { } session
                || await store.FindMessageTrackedAsync(messageId, sessionId, limit) is not { } row)
                return SendNowState.Unknown;
            var state = (await AskSendNowAsync(store, session, row, limit)).State;
            if (state == SendNowState.Unknown)
                _silentTerminals[sessionId] = UtcNow() + ParkedLookPause;
            else
                _silentTerminals.TryRemove(sessionId, out _);
            return state;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _silentTerminals[sessionId] = UtcNow() + ParkedLookPause;
            _logger.LogDebug(ex, "No look at the terminal of parked message {MessageId}", messageId);
            return SendNowState.Unknown;
        }
    }

    private async Task<List<QueuedMessageDto>> WithParkedTextAsync(ISessionMessageQueueStore store,
        List<QueuedMessageDto> messages, bool look, CancellationToken ct)
    {
        var parked = messages.Where(m => m.Parked).Select(m => m.Id).ToHashSet();
        if (parked.Count == 0)
            return messages;
        var views = await DescribeParkedAsync(await store.ListParkedRowsAsync(parked, ct), look, ct);
        return [.. messages.Select(m => m.Parked && views.TryGetValue(m.Id, out var view) ? m with { ParkedText = view.Text } : m)];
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
