using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

public sealed partial class SessionMessageQueueService
{
    // One verdict per failed run, even for a coalesced batch. The mutable queue row alone cannot
    // identify this attempt once a late receipt, another attempt or cancellation replaces it.
    // Keep only classification facts, never the prompt, transcript or screen.
    private sealed record FailedDelivery(
        Guid SessionId, Guid? AgentId, DeliveryVerdict Verdict, IReadOnlyList<Guid>? MessageIds, AgentIncidentKind Kind,
        bool Parked = false, bool CompactAtCap = false, DateTime? RefundedSince = null,
        AgentSessionRuntime.TranscriptPersistFailure? Blind = null, bool EnterOnly = false,
        bool Working = false, bool AlwaysOn = false, bool Restart = false, bool ConsumedPointer = false,
        int SentLength = 0, int RecordedLength = 0, string? ForbiddenToken = null, string? ForbiddenReason = null);

    private async Task SaveAndReportFailureAsync(ISessionMessageQueueStore store, FailedDelivery failure,
        CancellationToken ct, AgentKind? bootKind = null)
    {
        Guid? auditId = null;
        if (failure.MessageIds is { Count: > 0 } ids)
        {
            // CARD-2758. This is the verdict commit. Nothing here resolves the supervisor,
            // reads incident or alert state, or depends on notification delivery.
            var audit = new AuditRecord
            {
                Id = Guid.NewGuid(), CreatedAt = UtcNow(), EventType = AuditEventType.DeliveryFailurePending,
                Summary = $"Queue {ids[0]:D} ({ids.Count} messages) on session {failure.SessionId:D}: {failure.Verdict}",
                FullContent = JsonSerializer.Serialize(failure),
            };
            store.Add(audit);
            await store.SaveAsync(ct);
            auditId = audit.Id;
        }

        await TryReportFailureAsync(auditId, failure, ct, bootKind);
    }

    private async Task RecoverDeliveryIncidentsAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            foreach (var audit in await store.ListPendingDeliveryFailuresAsync(ct))
            {
                var failure = JsonSerializer.Deserialize<FailedDelivery>(audit.FullContent!)!;
                if (failure.AgentId is { } owner && !await store.AgentExistsAsync(owner, ct))
                    failure = failure with { AgentId = null };
                await TryReportFailureAsync(audit.Id, failure, ct);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not recover delivery incidents");
        }
    }

    private async Task TryReportFailureAsync(Guid? auditId, FailedDelivery failure, CancellationToken ct,
        AgentKind? bootKind = null)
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
                // Competing sweeps and the original writer compete for the same verdict.
                // Rollback leaves the pending event discoverable by the indexed sweep.
                if (auditId is Guid id && await store.SetBased.UpdateAsync<AuditRecord>(
                    a => a.Id == id && a.EventType == AuditEventType.DeliveryFailurePending,
                    [ColumnValue<AuditRecord>.Of(a => a.EventType, AuditEventType.DeliveryFailure)], ct) == 0)
                    return;

                incident = await DescribeFailureAsync(store, failure, bootKind, ct);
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
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Delivery incident or alert failed for session {SessionId}", failure.SessionId);
        }
    }

    private sealed record FailureIncident(AlertSeverity Severity, string Message, string? Reason = null, bool Alert = false);

    private async Task<FailureIncident?> DescribeFailureAsync(ISessionMessageQueueStore store,
        FailedDelivery f, AgentKind? bootKind, CancellationToken ct)
    {
        var queued = f.MessageIds is { Count: > 0 };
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
            if (f.AgentId is null || await store.HasIncidentKindAsync(f.SessionId, f.Kind, ct)) return null;
            // Only the original handler can observe the wedged process.
            var hint = bootKind is { } kind && await _runtime.TryGetLiveSnapshotAsync(f.SessionId, ct) is { } snapshot
                ? DeliveryEvidenceFor(kind).BootWedgeHint(snapshot.RenderedScreen) : null;
            return new(AlertSeverity.Warning, "No submission was confirmed within the submit window"
                + (f.ConsumedPointer ? " after complete pointer consumption" : "; brief still in composer")
                + (hint is not null ? "; " + hint : "") + ".", Alert: true);
        }

        if (f.Kind is AgentIncidentKind.TruncatedTerminalDelivery or AgentIncidentKind.ForbiddenTerminalBody)
        {
            if (f.AgentId is not Guid owner) return null;
            List<string> keys = queued ? f.MessageIds!.Select(id => id.ToString("D")).ToList() : [$"now:{f.SessionId:D}"];
            var already = await store.ListIncidentFailureReasonsAsync(owner, f.Kind, ct);
            if (keys.All(key => already.Any(reason => reason.Contains(key, StringComparison.Ordinal)))) return null;
            var reason = string.Join(",", keys.OrderBy(k => k, StringComparer.Ordinal));
            if (f.Verdict == DeliveryVerdict.ForbiddenBody)
                return new(AlertSeverity.Error, $"Refused to type '{f.ForbiddenToken}' into this terminal: {f.ForbiddenReason}. "
                    + "Nothing was written. The session was not restarted."
                    + (queued ? " The message is PARKED; retrying a body we refuse to type is pointless." : string.Empty),
                    reason, Alert: true);

            var channel = await store.AgentHasChatChannelAsync(owner, ct);
            return new(channel ? AlertSeverity.Critical : AlertSeverity.Warning,
                $"A {f.SentLength:N0}-character message reached this terminal as {f.RecordedLength:N0} "
                + "characters in the UserPrompt record (normalized). The submit happened — the "
                + "body is a splice. The message is PARKED; it will not be re-typed (that would "
                + "send a second copy). The session was not restarted."
                + (channel ? " This agent is channel-bound: someone is waiting on a reply." : string.Empty),
                reason, Alert: true);
        }

        if (f.AgentId is null && !queued) return null;
        if (f.RefundedSince is { } since && await store.HasIncidentKindSinceAsync(f.SessionId, f.Kind, since, ct))
            return null;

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

        var fate = f.Parked
            ? $" It has now failed {MaxAttempts} delivery attempts and is PARKED in the queue"
              + " for a human — nothing will retry it automatically."
              + (channelBound ? " This agent is channel-bound: someone is waiting on a reply." : string.Empty)
            : f.Working
                ? " The session is mid-turn, so the submit may have succeeded unseen. The message"
                  + " stays queued and is re-checked against the transcript before any redelivery."
                : " The message has been returned to the queue.";
        var restart = f.Restart
            ? " Restarting the session; a fresh composer is what makes redelivery safe."
            : f.AlwaysOn && f.Working
                ? " The session was NOT restarted — killing it would abort a live turn."
                : string.Empty;
        return new(channelBound ? AlertSeverity.Critical : AlertSeverity.Error, prefix + (f.EnterOnly
            ? " This was after an Enter-only recovery: the composer showed the body's head but no prompt was recorded."
            : string.Empty) + fate + restart, Alert: !queued);
    }
}
