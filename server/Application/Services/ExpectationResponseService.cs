using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Interfaces;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>Reconciles complete delivery and a later assistant ACK without typing input.</summary>
public sealed class ExpectationResponseService(IExpectationResponseStore store, IUnitOfWork work,
    ISetBasedWriter writer, TimeProvider time,
    IExpectationCatchUp catchUp, ExpectationTimingSettings timing)
{
    public async Task ReconcileAsync(ExpectationDirectiveSettings directive, CancellationToken ct)
    {
        var active = directive.Enabled
            && (directive.ActiveUntilUtc is null || directive.ActiveUntilUtc > time.GetUtcNow());
        var digest = await store.ResolveDigestAsync(directive, timing, ct);
        var now = time.GetUtcNow().UtcDateTime;
        // A long-lived standing agent can accumulate unacknowledged history indefinitely.
        // Rotate a bounded page each minute so old rows cannot consume the whole job budget.
        const int pageSize = 25;
        var nudges = await store.ReadRotatedPageAsync(directive.Id, published: false, now, pageSize, ct);
        // Published history has its own budget. It cannot crowd fresh deadlines out, but a
        // post-publication ACK must still be observed to stop reminders and start recurrence.
        nudges.AddRange(await store.ReadRotatedPageAsync(directive.Id, published: true, now, pageSize, ct));
        foreach (var nudge in nudges)
        {
            if (!active || nudge.ConfigDigest != digest)
            {
                await SuppressStaleAsync(nudge.Id, ct);
                continue;
            }
            if (nudge.AttemptState == ExpectationAttemptState.None)
            {
                if (now >= nudge.CreatedAt.AddMinutes(timing.AnswerMinutes))
                    await DueAsync(nudge.Id, now, ct);
                continue;
            }

            if (nudge.AttemptState == ExpectationAttemptState.Attempting
                && now >= (nudge.AttemptStartedAt ?? nudge.CreatedAt).AddSeconds(20))
            {
                await using (var interrupted = await work.BeginAsync(ct, joinExisting: false))
                {
                    var changed = await writer.UpdateAsync<ExpectationNudge>(n => n.Id == nudge.Id
                            && n.AttemptState == ExpectationAttemptState.Attempting,
                        [ColumnValue<ExpectationNudge>.Of(n => n.AttemptState, ExpectationAttemptState.Uncertain)], ct);
                    if (changed == 1)
                        await AuditAsync(nudge.Id, "Attempt interrupted; transcript reconciliation only.", ct);
                    await interrupted.CommitAsync(ct);
                }
                await DueAsync(nudge.Id, now, ct);
            }

            if (nudge.DestinationSessionId is Guid sessionId)
            {
                try { await catchUp.CatchUpAsync([sessionId], ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { /* Preserve the original deadline; an unavailable transcript is unknown. */ }

                if (nudge.BaselineSequence is { } floor
                    && nudge.DestinationGeneration is { } frozen)
                {
                    var started = await store.FindSessionStartAsync(sessionId, ct);
                    if (started is { } current && SessionGeneration.Equal(frozen, SessionGeneration.Normalize(current)))
                    {
                        var typed = Antiphon.Agents.Pty.PtyInputEncoding.NormalizeBody(nudge.Body.Trim());
                        var prompts = await store.ReadPromptsAsync(sessionId, floor, ct);
                        var receipt = prompts.FirstOrDefault(t => PromptSubmissionMatch.IsConfirmedBy(typed, t.Text)
                            && PromptSubmissionMatch.IsCompleteIn(typed, t.Text));
                        if (receipt is not null)
                        {
                            if (nudge.ReceiptSequence is null)
                                await writer.UpdateAsync<ExpectationNudge>(n => n.Id == nudge.Id && n.ReceiptSequence == null,
                                    [ColumnValue<ExpectationNudge>.Of(n => n.ReceiptSequence, receipt.Sequence),
                                     ColumnValue<ExpectationNudge>.Of(n => n.ReceiptAt, receipt.Timestamp ?? receipt.CreatedAt),
                                     ColumnValue<ExpectationNudge>.Of(n => n.AttemptState, ExpectationAttemptState.Confirmed)], ct);

                            var nextPrompt = await store.FindNextPromptAsync(sessionId, receipt.Sequence, ct);
                            var answer = await store.ReadAnswersAsync(sessionId, receipt.Sequence, nextPrompt, ct);
                            var match = answer.FirstOrDefault(t => ExpectationResponseMatcher.IsAnswer(t, nudge.Id));
                            if (match is not null)
                            {
                                await using var answered = await work.BeginAsync(ct, joinExisting: false);
                                var changed = await store.TryRecordAnswerAsync(nudge.Id, match.Sequence, match.Timestamp ?? match.CreatedAt, ct);
                                if (changed == 1)
                                {
                                    var page = await store.ReadPublicationAsync(nudge.Id, ct);
                                    var detail = page.OperatorOutboxState == ExpectationOperatorOutboxState.Published
                                        ? $"Assistant ACK at sequence {match.Sequence}; reply after page {page.OperatorPublicationOrdinal}; page already sent; reminders stop."
                                        : $"Assistant ACK at sequence {match.Sequence}; unpublished operator debt suppressed.";
                                    await AuditAsync(nudge.Id, detail, ct);
                                }
                                await answered.CommitAsync(ct);
                                continue;
                            }
                        }
                    }
                }
            }

            var dueAt = nudge.AnswerDueAt ??
                (nudge.AttemptStartedAt ?? nudge.CreatedAt).AddMinutes(timing.AnswerMinutes);
            if (now >= dueAt)
                await DueAsync(nudge.Id, now, ct);
        }
    }

    private async Task DueAsync(Guid nudgeId, DateTime now, CancellationToken ct)
    {
        await using var tx = await work.BeginAsync(ct, joinExisting: false);
        var changed = await writer.UpdateAsync<ExpectationNudge>(n => n.Id == nudgeId && n.AnsweredAt == null
                && n.OperatorOutboxState == ExpectationOperatorOutboxState.None,
            [ColumnValue<ExpectationNudge>.Of(n => n.OperatorOutboxState, ExpectationOperatorOutboxState.Due),
             ColumnValue<ExpectationNudge>.Of(n => n.OperatorFirstDueAt, now),
             ColumnValue<ExpectationNudge>.Of(n => n.OperatorNextAttemptAt, now)], ct);
        if (changed == 1)
            await AuditAsync(nudgeId, "Operator page due at the persisted answer deadline.", ct);
        await tx.CommitAsync(ct);
    }

    private async Task SuppressStaleAsync(Guid nudgeId, CancellationToken ct)
    {
        await using var tx = await work.BeginAsync(ct, joinExisting: false);
        var changed = await writer.UpdateAsync<ExpectationNudge>(n => n.Id == nudgeId
                && n.OperatorOutboxState != ExpectationOperatorOutboxState.Published
                && n.OperatorOutboxState != ExpectationOperatorOutboxState.Suppressed,
            [ColumnValue<ExpectationNudge>.Of(n => n.OperatorOutboxState, ExpectationOperatorOutboxState.Suppressed)], ct);
        if (changed == 1)
            await AuditAsync(nudgeId, "Unpublished work retired after directive deactivation or config change.", ct);
        await tx.CommitAsync(ct);
    }

    private async Task AuditAsync(Guid nudgeId, string detail, CancellationToken ct)
    {
        await store.AddAuditAsync(nudgeId, $"[expectation-nudge:{nudgeId:D}] {detail}",
            ExpectationLedger.AuditAuthor, time, ct);
        await work.SaveAsync(ct);
    }
}
