using System.Collections.Concurrent;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

public sealed partial class SessionMessageQueueService
{
    private sealed record ResumeReceiptFence(SessionQueuedMessage? Note, bool Ready, bool Confirmed = false);
    private sealed record UnrecordedResumeHold(Guid NoteId, string Reason);
    private readonly ConcurrentDictionary<Guid, UnrecordedResumeHold> _unrecordedResumeHolds = new();

    // Callers own the queue semaphore, never a state-store lease. ObserveReceiptReadinessAsync
    // owns its bounded pull/persist cycle and verifies the actual standing owner/current pointer.
    private Task<ResumeReceiptFence> ObserveResumeReceiptFenceAsync(
        AppDbContext db, Guid sessionId, CancellationToken ct) =>
        ObserveResumeReceiptFenceAsync(db, sessionId, reconcile: true, ct);

    private async Task<ResumeReceiptFence> ObserveResumeReceiptFenceAsync(
        AppDbContext db, Guid sessionId, bool reconcile, CancellationToken ct)
    {
        try
        {
            var session = await db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, ct);
            if (session is not { AgentKind: AgentKind.ClaudeCode, StandingAgentId: { } owner })
                return new(null, true);
            var key = StandingResumeNote.Key(session.StartedAt);
            var obligation = await StandingResumeNote.Unresolved(db)
                .Where(m => m.AgentSessionId == sessionId && m.RuntimeActionKey == key)
                .Select(m => new
                {
                    Note = m,
                    Refused = db.AgentIncidents.Any(i => i.SessionId == sessionId
                        && i.FailureReason == StandingResumeNote.RefusalReason && i.Id == m.Id)
                }).FirstOrDefaultAsync(ct);
            if (obligation is null)
            {
                _unrecordedResumeHolds.TryRemove(sessionId, out _);
                return new(null, true);
            }
            var note = obligation.Note;

            var observation = await _runtime.ObserveReceiptReadinessAsync(sessionId, session.StartedAt, owner, ct);
            var refused = obligation.Refused;
            if (observation.AttentionRequired && !refused)
                _unrecordedResumeHolds[sessionId] = new(note.Id, observation.Reason);
            // All receipt polls persist the hold. If a write fails, retain its intent until
            // it becomes durable or its exact obligation resolves, even if the reader recovers.
            if (_unrecordedResumeHolds.TryGetValue(sessionId, out var hold))
            {
                if (hold.NoteId == note.Id && !refused)
                {
                    await RecordResumeReceiptHoldAsync(note, owner, hold.Reason, ct);
                    refused = true;
                }
                _unrecordedResumeHolds.TryRemove(new KeyValuePair<Guid, UnrecordedResumeHold>(sessionId, hold));
            }
            var ready = observation.Status == ReceiptReadinessStatus.Ready && !refused;
            if (!reconcile) return new(note, ready);
            // Positive evidence can arrive even in a Behind snapshot. Reconcile it before Working,
            // selecting another row, or recovering an interrupted claim, with the original floor.
            if (note.DeliveryAttempts > 0)
                await LateConfirmAttemptedMessagesAsync(db, sessionId, [note], session.AgentKind, ct);
            if (note.DeliveryVerdict is DeliveryVerdict.Delivered or DeliveryVerdict.LateConfirmed)
                return new(note, true, true);
            // Keep the durable hold after the runner resumes serving history. A
            // matching UserPrompt or an explicit decision on the queue row resolves it.
            return new(note, ready);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Receipt fence unavailable for session {SessionId}; deferring automatic input", sessionId);
            return new(null, false);
        }
    }

    private async Task RecordResumeReceiptHoldAsync(
        SessionQueuedMessage note, Guid owner, string reason, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var sessionId = note.AgentSessionId;
        await scope.ServiceProvider.GetRequiredService<AgentSupervisorService>().RecordResumeReceiptRefusalAsync(
            owner, sessionId, note.Id,
            $"Standing Claude resume receipt checks are blocked ({reason}). "
            + $"The queue is held for a complete UserPrompt or an explicit decision on message {note.Id}. "
            + $"Cancel the Pending message or abandon an unconfirmed Sent attempt using "
            + $"POST /api/sessions/{sessionId}/messages/{note.Id}/abandon.", ct);
        await db.SaveChangesAsync(ct);
        await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(owner), ct);
    }

    private async Task PullDeliveryEvidenceAsync(Guid sessionId, bool resumeNote, CancellationToken ct)
    {
        if (!resumeNote)
        {
            await _runtime.CatchUpTranscriptAsync(sessionId, ct);
            return;
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        // The confirmation and grace callers adjudicate the rows against their original floors.
        await ObserveResumeReceiptFenceAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(),
            sessionId, reconcile: false, ct);
    }

    private async Task<bool> CanWriteResumeInputAsync(AppDbContext db, Guid sessionId, CancellationToken ct)
    {
        var fence = await ObserveResumeReceiptFenceAsync(db, sessionId, ct);
        if (!fence.Ready) return false;
        if (fence.Confirmed) return true;
        // An uncertain submit is still the original attempt. Once evidence catches up, decide
        // that attempt through the ordinary grace/failure policy before considering another write.
        if (fence.Note is { DeliveryAttempts: > 0, DeliveryVerdictAt: null } note
            && note.DeliveryVerdict is null or DeliveryVerdict.NoTranscriptRecord or DeliveryVerdict.NoSubmitOutput)
        {
            await HandleDeliveryFailureAsync(sessionId, [note.Id],
                note.DeliveryVerdict ?? DeliveryVerdict.NoTranscriptRecord, ct, note.LastDeliveryGeneration);
            await db.Entry(note).ReloadAsync(ct);
            return false;
        }
        return true;
    }

    private async Task<bool> CanWriteResumeInputAsync(Guid sessionId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        return await CanWriteResumeInputAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), sessionId, ct);
    }

    private async Task<bool> HasResumeReceiptObligationAsync(Guid sessionId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var session = await db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, ct);
        if (session is not { AgentKind: AgentKind.ClaudeCode, StandingAgentId: not null }) return false;
        var key = StandingResumeNote.Key(session.StartedAt);
        return await StandingResumeNote.Unresolved(db)
            .AnyAsync(m => m.AgentSessionId == sessionId && m.RuntimeActionKey == key, ct);
    }

    private async Task<(bool Deferred, bool Confirmed)> ReadReceiptAttemptDispositionAsync(
        Guid sessionId, IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && ids.Contains(m.Id))
            .Select(m => new { m.Status, m.DeliveryVerdict, m.DeliveryVerdictAt }).ToListAsync(ct);
        return (rows.Any(m => m.Status == QueuedMessageStatus.Pending && m.DeliveryVerdictAt == null
                && m.DeliveryVerdict is DeliveryVerdict.NoTranscriptRecord or DeliveryVerdict.NoSubmitOutput),
            rows.Count == ids.Count && rows.All(m => m.Status == QueuedMessageStatus.Sent
                && m.DeliveryVerdict is DeliveryVerdict.Delivered or DeliveryVerdict.LateConfirmed));
    }

    // The row carries the observed failure, but no adjudication timestamp: absence cannot yet
    // reach incident/refund/restart policy. Preserve every original attempt coordinate.
    private async Task<bool> DeferResumeAbsenceAsync(Guid sessionId, IReadOnlyList<Guid>? ids,
        DeliveryVerdict verdict, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var fence = await ObserveResumeReceiptFenceAsync(db, sessionId, ct);
        if (fence.Note is null) return !fence.Ready;
        if (fence.Confirmed && ids is { Count: > 0 } && ids.All(id => id == fence.Note.Id)) return true;
        if (fence.Ready) return false;
        if (ids is { Count: > 0 })
        {
            var rows = await db.SessionQueuedMessages.Where(m => m.AgentSessionId == sessionId && ids.Contains(m.Id))
                .ToListAsync(ct);
            foreach (var row in rows.Where(m => m.DeliveryAttempts > 0
                         && m.DeliveryVerdict is not (DeliveryVerdict.Delivered or DeliveryVerdict.LateConfirmed)))
            {
                row.Status = QueuedMessageStatus.Pending;
                row.SentAt = null;
                row.DeliveryVerdict = verdict;
                row.DeliveryVerdictAt = null;
            }
            await db.SaveChangesAsync(ct);
        }
        return true;
    }
}
