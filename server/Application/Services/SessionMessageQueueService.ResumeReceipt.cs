using System.Globalization;
using System.Linq.Expressions;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

internal static class StandingResumeNote
{
    internal const string KeyPrefix = "standing-resume-note:";
    internal const string RefusalReason = "resume-receipt-unavailable";
    internal static string Key(DateTime generation) => KeyPrefix
        + SessionGeneration.Normalize(generation).Ticks.ToString(CultureInfo.InvariantCulture);
    internal static bool IsNote(SessionQueuedMessage row) => row.Origin == QueuedMessageOrigin.System
        && row.RuntimeActionKey?.StartsWith(KeyPrefix, StringComparison.Ordinal) == true;

    internal static IQueryable<SessionQueuedMessage> Unresolved(AppDbContext db) =>
        db.SessionQueuedMessages.Where(IsUnresolved());

    internal static Expression<Func<SessionQueuedMessage, bool>> IsUnresolved() =>
        m => m.Origin == QueuedMessageOrigin.System
            && m.RuntimeActionKey != null && m.RuntimeActionKey.StartsWith(KeyPrefix)
            && (m.Status == QueuedMessageStatus.Pending || m.Status == QueuedMessageStatus.Sent)
            && m.DeliveryVerdict != DeliveryVerdict.Delivered && m.DeliveryVerdict != DeliveryVerdict.LateConfirmed;

    internal static IQueryable<SessionQueuedMessage> CurrentUnresolved(AppDbContext db) =>
        Unresolved(db).Where(m => db.AgentSessions.Any(s => s.Id == m.AgentSessionId && s.StartedAt <= m.CreatedAt));
}

public sealed partial class SessionMessageQueueService
{
    private sealed record ResumeReceiptFence(SessionQueuedMessage? Note, bool Ready, bool Confirmed = false);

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
                        && i.FailureReason == StandingResumeNote.RefusalReason && i.CreatedAt >= m.CreatedAt)
                }).FirstOrDefaultAsync(ct);
            if (obligation is null) return new(null, true);
            var note = obligation.Note;

            var observation = await _runtime.ObserveReceiptReadinessAsync(sessionId, session.StartedAt, owner, ct);
            var ready = observation.Status == ReceiptReadinessStatus.Ready && !obligation.Refused;
            if (!reconcile) return new(note, ready);
            // Positive evidence can arrive even in a Behind snapshot. Reconcile it before Working,
            // selecting another row, or recovering an interrupted claim, with the original floor.
            if (note.DeliveryAttempts > 0)
                await LateConfirmAttemptedMessagesAsync(db, sessionId, [note], session.AgentKind, ct);
            if (note.DeliveryVerdict is DeliveryVerdict.Delivered or DeliveryVerdict.LateConfirmed)
                return new(note, true, true);
            if (observation.AttentionRequired)
                await RecordUnknownInputAttentionAsync(sessionId, [note], observation.Reason, ct);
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
