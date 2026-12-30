using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

public sealed partial class SessionMessageQueueService
{
    // One verdict per reported run, even for a coalesced batch. The mutable queue row alone cannot
    // identify this attempt once a late receipt, another attempt or cancellation replaces it.
    // Keep only classification facts, never the prompt, transcript or screen.
    private sealed record ReportableDelivery(
        Guid SessionId, Guid? AgentId, DeliveryVerdict Verdict, IReadOnlyList<Guid>? MessageIds, AgentIncidentKind Kind,
        bool Parked = false, bool CompactAtCap = false, DateTime? RefundedSince = null,
        AgentSessionRuntime.TranscriptPersistFailure? Blind = null, bool EnterOnly = false,
        bool AlwaysOn = false, bool ConsumedPointer = false, string? BootHint = null,
        int SentLength = 0, int RecordedLength = 0, string? ForbiddenToken = null, string? ForbiddenReason = null, int? ScreenEnters = null,
        DateTime? HeldByDraftSince = null, bool MayHaveArrived = false, bool Frozen = false);

    private async Task SaveAndReportAsync(ISessionMessageQueueStore store, ReportableDelivery failure,
        CancellationToken ct)
    {
        var auditId = await SaveVerdictAsync(store, failure, ct);
        await TryReportAsync(auditId, failure, ct);
    }

    private async Task<Guid?> SaveVerdictAsync(ISessionMessageQueueStore store, ReportableDelivery failure,
        CancellationToken ct)
    {
        if (failure.MessageIds is { Count: > 0 } ids)
        {
            // CARD-2758. This is the verdict commit. Nothing here resolves the supervisor,
            // reads incident or alert state, or depends on notification delivery.
            var audit = new AuditRecord
            {
                Id = Guid.NewGuid(), CreatedAt = UtcNow(), EventType = AuditEventType.QueueDeliveryPendingReport,
                Summary = $"Queue {ids[0]:D} ({ids.Count} messages) on session {failure.SessionId:D}: {failure.Verdict}",
                FullContent = JsonSerializer.Serialize(failure),
            };
            store.Add(audit);
            await store.SaveAsync(ct);
            return audit.Id;
        }
        return null;
    }

    // A full page of unreadable records must not starve the next page. This singleton's
    // cursor only schedules work. Concurrent sweeps and restarts can safely revisit a page.
    private const int DeliveryReportsPerSweep = 4;
    private DeliveryReportPosition? _afterDeliveryReport;

    private async Task RecoverDeliveryIncidentsAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var reports = await store.ListPendingDeliveryReportsAsync(_afterDeliveryReport, DeliveryReportsPerSweep, ct);
            foreach (var audit in reports)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (audit.FullContent is null || JsonSerializer.Deserialize<ReportableDelivery>(audit.FullContent)
                        is not { MessageIds.Count: > 0 } failure)
                        throw new JsonException("Missing queue delivery verdict");
                    await TryReportAsync(audit.Id, failure, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Could not recover delivery report {AuditId}", audit.Id);
                }
            }
            _afterDeliveryReport = reports.Count == DeliveryReportsPerSweep
                ? new DeliveryReportPosition(reports[^1].CreatedAt, reports[^1].Id) : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not recover delivery incidents");
        }
    }

    private async Task TryReportAsync(Guid? auditId, ReportableDelivery failure, CancellationToken ct,
        bool working = false, bool restart = false)
    {
        try
        {
            // An incident save failure must not poison the context that continues recovery.
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var supervisor = scope.ServiceProvider.GetRequiredService<AgentSupervisorService>();
            FailureIncident? incident;
            await using (var tx = await store.BeginAsync(ct))
            {
                // The delete claims this batch for one reporter. Rollback restores the claim
                // if the incident fails to commit.
                if (auditId is Guid id && await store.SetBased.DeleteAsync<AuditRecord>(
                    a => a.Id == id && a.EventType == AuditEventType.QueueDeliveryPendingReport, ct) == 0)
                    return;

                // Failing a wedged task can release its pool agent before even the first report.
                // Keep the session as the subject when the verdict outlives its owner.
                if (failure.AgentId is Guid owner && !await store.AgentExistsAsync(owner, ct))
                    failure = failure with { AgentId = null };
                else if (failure.AgentId is null && failure.Kind == AgentIncidentKind.DeliveryUnverified)
                {
                    var resolved = await SessionOwnerLookup.ResolveOwningAgentIdAsync(store.Owners, failure.SessionId, ct);
                    failure = failure with { AgentId = resolved };
                }

                incident = await DescribeFailureAsync(store, failure, working, restart, ct);
                if (incident is not null)
                {
                    await supervisor.RecordIncidentAsync(failure.AgentId, failure.SessionId, failure.Kind,
                        incident.Severity, incident.Message, failureReason: incident.Reason, raiseAlert: false, ct: ct);
                    await store.SaveAsync(ct);
                }
                await tx.CommitAsync(ct);
            }

            if (incident is { Alert: true })
                await supervisor.RaiseIncidentAlertAsync(failure.AgentId, failure.SessionId, failure.Kind,
                    incident.Severity, incident.Message, ct);
            if (incident is not null && failure.Kind == AgentIncidentKind.DeliveryUnverified && failure.AgentId is Guid agentId)
                await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agentId), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Delivery incident or alert failed for session {SessionId}", failure.SessionId);
        }
    }

    // CARD-2822. One incident for each attempt that waits for a person's text, whichever step noticed it.
    private const string HeldByDraftReason = "held-by-draft";
    private static string DraftWait => "until somebody's unfinished text in the terminal is submitted or cleared, "
        + $"at most until {PersonsTextLimit.TotalMinutes:0} minutes after the last key";
    private static string HeldByDraftIncident =>
        "Somebody was typing in the terminal, so the queue did not press Enter on it and did NOT restart the session. "
        + $"The message waits {DraftWait}. The next delivery after that presses Enter, and what stands there goes out with the message.";
    // CARD-2836. The queue does not know that it is a dialog, only that the box is gone.
    private const string NoBoxAnswer = "The message was typed and submitted, and since then the terminal shows no input box, "
        + "such as during a dialog. The message is in the queue and is not typed again before the box is back";
    private static string HeldByDraftAnswer => $"The message is in the queue. It waits {DraftWait}";

    private async Task ReportHeldByDraftAsync(Guid sessionId, DateTime since)
    {
        var ct = CancellationToken.None;
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            if (await store.HasIncidentSinceAsync(sessionId, HeldByDraftReason, since, ct)) return;
            var owner = await SessionOwnerLookup.ResolveOwningAgentIdAsync(store.Owners, sessionId, ct);
            await scope.ServiceProvider.GetRequiredService<AgentSupervisorService>().RecordIncidentAsync(
                owner, sessionId, AgentIncidentKind.DeliveryVerificationFailed, AlertSeverity.Error,
                HeldByDraftIncident, failureReason: HeldByDraftReason, raiseAlert: false, ct: ct);
            await store.SaveAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to record the wait for a person's text in session {SessionId}", sessionId);
        }
    }

    private sealed record FailureIncident(AlertSeverity Severity, string Message, string? Reason = null, bool Alert = false);

    private async Task<FailureIncident?> DescribeFailureAsync(ISessionMessageQueueStore store,
        ReportableDelivery f, bool working, bool kill, CancellationToken ct)
    {
        var queued = f.MessageIds is { Count: > 0 };
        if (!queued && f.AgentId is null) return null;
        if (f.Kind == AgentIncidentKind.DeliveryUnverified)
        {
            var last = await store.LatestIncidentCreatedAtAsync(f.SessionId, f.Kind, ct);
            if (last is DateTime at && UtcNow() - at < TimeSpan.FromMinutes(DeliveryUnverifiedDedupMinutes))
                return null;
            var channel = f.AgentId is Guid owner && await store.AgentHasChatChannelAsync(owner, ct);
            return new(channel ? AlertSeverity.Critical : AlertSeverity.Warning,
                $"A message was typed and {f.ScreenEnters} Enter(s) sent, but no matching complete UserPrompt "
                + "transcript record arrived within the "
                + $"{_verification.TranscriptConfirmTimeoutSeconds}s verification window (the session had "
                + "no transcript rows when the attempt began). Delivery is unverified as of this attempt, "
                + "not disproved: a later matching UserPrompt in the transcript proves it. The screen "
                + "showed a submit signal, but a redraw alone does not prove the text was submitted.",
                Alert: true);
        }

        if (f.Kind == AgentIncidentKind.AutoCompactFailed)
        {
            var message = f.CompactAtCap
                ? $"Idle auto-compact delivery could not be verified ({Describe(f.Verdict)}) after "
                  + $"{MaxAttempts} attempt(s) and was canceled rather than parked."
                : $"Idle auto-compact delivery could not be verified ({Describe(f.Verdict)}) "
                  + "and was canceled because the session had ended.";
            return new(AlertSeverity.Warning, message, "DeliveryFailed");
        }

        if (f.Kind == AgentIncidentKind.BootWedged)
        {
            if (await store.HasIncidentKindAsync(f.SessionId, f.Kind, ct)) return null;
            return new(AlertSeverity.Warning, "No submission was confirmed within the submit window"
                + (f.ConsumedPointer ? " after complete pointer consumption" : "; brief still in composer")
                + (f.BootHint is not null ? "; " + f.BootHint : "") + ".", Alert: true);
        }

        if (f.Kind is AgentIncidentKind.TruncatedTerminalDelivery or AgentIncidentKind.MismatchedTerminalDelivery or AgentIncidentKind.ForbiddenTerminalBody)
        {
            List<string> keys = queued ? f.MessageIds!.Select(id => id.ToString("D")).ToList() : [$"now:{f.SessionId:D}"];
            var already = await store.ListIncidentFailureReasonsAsync(f.AgentId, f.SessionId, f.Kind, ct);
            if (keys.All(key => already.Any(reason => reason.Contains(key, StringComparison.Ordinal)))) return null;
            var reason = string.Join(",", keys.OrderBy(k => k, StringComparer.Ordinal));
            if (f.Verdict == DeliveryVerdict.ForbiddenBody)
                return new(AlertSeverity.Error, $"Refused to type '{f.ForbiddenToken}' into this terminal: {f.ForbiddenReason}. "
                    + "Nothing was written. The session was not restarted."
                    + (queued ? " The message is PARKED; retrying a body we refuse to type is pointless." : string.Empty),
                    reason, Alert: true);

            var channel = f.AgentId is Guid owner && await store.AgentHasChatChannelAsync(owner, ct);
            return new(channel ? AlertSeverity.Critical : AlertSeverity.Warning,
                $"A {f.SentLength:N0}-character message reached this terminal as {f.RecordedLength:N0} "
                + "characters in the prompt record (normalized). "
                + (f.Verdict == DeliveryVerdict.Truncated ? "The body was truncated or spliced. " : "It contains extra or different text. ")
                + (queued ? "The message is PARKED. " : "")
                + "It will not be re-typed. The session was not restarted."
                + (channel ? " This agent is channel-bound: someone is waiting on a reply." : string.Empty),
                reason, Alert: true);
        }

        if (f.RefundedSince is { } since && await store.HasIncidentKindSinceAsync(f.SessionId, f.Kind, since, ct))
            return null;

        if (f.HeldByDraftSince is { } typed && !f.MayHaveArrived)
            return await store.HasIncidentSinceAsync(f.SessionId, HeldByDraftReason, typed, ct)
                ? null : new(AlertSeverity.Error, HeldByDraftIncident, HeldByDraftReason, Alert: !queued);

        var prefix = $"Message delivery could not be verified: {Describe(f.Verdict)}.";
        var channelBound = (f.Parked || f.Blind is not null) && f.AgentId is Guid agentId
            && await store.AgentHasChatChannelAsync(agentId, ct);
        if (f.Blind is { } blind)
            return new(channelBound ? AlertSeverity.Error : AlertSeverity.Warning,
                prefix + $" Transcript persistence for this session failed {blind.Failures} time(s), last at "
                + $"{blind.LastFailedAtUtc:u} ({blind.Detail}); the matcher was blind, "
                + "so the session was NOT restarted and the attempt was refunded.");
        if (f.RefundedSince is not null)
            return new(AlertSeverity.Warning, prefix + " The session has "
                + "produced no transcript activity at all, so it is still becoming "
                + "input-responsive rather than wedged (CARD-0103): the attempt was refunded "
                + "instead of charged, the session was NOT restarted, and the stranded-queue "
                + $"watchdog retries within ~{Math.Max(1, _verification.StrandedAgeSeconds)}s. "
                + $"Past {Math.Max(0, _verification.PreFirstTurnNoEvidenceGraceMinutes)} minutes "
                + "from enqueue, attempts charge normally and the message parks.");

        var fate = f.MayHaveArrived && !f.Parked
            ? " Since the Enter the terminal shows no input box, such as during a dialog, so the message may have arrived."
              + " It stays queued and is neither submitted nor typed again before the box is back."
            : f.MayHaveArrived
            ? " The terminal did not show the message for certain, so it may have arrived."
              + " It is PARKED in the queue and is not typed again. Look at the session: if the message is there, delete it"
              + " in the queue, otherwise send it once the terminal shows its input box."
            : f.Parked
            ? $" It has now failed {MaxAttempts} delivery attempts and is PARKED in the queue"
              + " for a human — nothing will retry it automatically."
              + (channelBound ? " This agent is channel-bound: someone is waiting on a reply." : string.Empty)
            : working
                ? " The session is mid-turn, so the submit may have succeeded unseen. The message"
                  + " stays queued and is re-checked against the transcript before any redelivery."
                : " The message has been returned to the queue.";
        var restart = kill && f.Frozen
            ? " Restarting the session: it shows a running turn, but its terminal has printed nothing for "
              + $"{FrozenGrokAfter.TotalMinutes:0} minutes."
            : kill && f.MayHaveArrived
            ? " Restarting the session: the terminal took no Enter."
            : kill
            ? " Restarting the session; a fresh composer is what makes redelivery safe."
            : f.AlwaysOn && working
                ? " The session was NOT restarted — killing it would abort a live turn."
                : string.Empty;
        return new(channelBound ? AlertSeverity.Critical : AlertSeverity.Error, prefix + (f.EnterOnly
            ? " This was after an Enter-only recovery: the composer showed the body's head but no prompt was recorded."
            : string.Empty) + fate + restart, Alert: !queued);
    }
}
