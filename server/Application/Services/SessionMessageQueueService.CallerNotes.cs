using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2719. A live session reads its own held notes instead of having them typed. The trust
/// boundary is the endpoint: the session id comes from the caller's own delegation token, never
/// from the request. Both steps run under the session's queue lock, so they and the flush never
/// interleave.
///
/// <para>Collect leases a page of never-typed notes by setting <c>HoldUntil</c>, which every
/// automatic delivery path already skips, so a note being printed cannot also be typed. Nothing
/// is marked received until Acknowledge, after the caller printed the page. A lease that is never
/// acknowledged simply expires: the note is Pending again and the flush or the next collect takes
/// it. Acknowledge marks only rows that are still Pending and never typed; a row the operator sent
/// meanwhile is reported back and left as the queue wrote it. Send-now ignores holds, as it always
/// has, so it is the one way a leased note can also be typed.</para>
///
/// <para>Only notes Antiphon wrote are collected (completions, checks, system and scheduled
/// notes). Chat, mention, operator and supervision input, and runtime-owned rows (remote-control
/// arms, rules and pin refreshes, resume notes, specialist briefs) keep their typed delivery.</para>
/// </summary>
public sealed partial class SessionMessageQueueService
{
    public const int CallerNotePageDefault = 10;
    public const int CallerNotePageMax = 50;
    public static readonly TimeSpan CallerNoteLease = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Why automated notes to this session are being withheld now, or null. Read after a task is
    /// created, so a failed read says nothing rather than failing a create that already happened.
    /// </summary>
    public async Task<string?> ReadNotesWithheldAsync(Guid sessionId, CancellationToken ct)
    {
        try
        {
            return await ModalBlockReasonAsync(sessionId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the note withhold for caller session {SessionId}", sessionId);
            return null;
        }
    }

    /// <summary>Lease and return the oldest page of the session's collectable notes.</summary>
    public async Task<CallerNotePageDto> CollectCallerNotesAsync(Guid sessionId, int limit, CancellationToken ct)
    {
        limit = Math.Clamp(limit <= 0 ? CallerNotePageDefault : limit, 1, CallerNotePageMax);
        var reason = await ModalBlockReasonAsync(sessionId, ct);
        var sem = GetLock(sessionId);
        await sem.WaitAsync(ct);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var now = UtcNow();
            var leaseUntil = now + CallerNoteLease;
            var page = new List<CallerNoteDto>();
            var bytes = 0L;
            foreach (var row in await store.ListCollectableNotesAsync(sessionId, now, limit, ct))
            {
                var body = row.RemoteSpillBody ?? row.Body;
                var size = System.Text.Encoding.UTF8.GetByteCount(body);
                if (page.Count > 0 && bytes + size > PendingNotePageMaxBytes) break;
                bytes += size;
                row.HoldUntil = leaseUntil;
                page.Add(new CallerNoteDto(row.Id, row.Sequence, body, row.CreatedAt, row.Origin.ToString(),
                    row.NoteHeader, row.SourceTaskId));
            }
            await store.SaveAsync(ct);
            var remaining = await store.CountPendingAsync(sessionId, ct) - page.Count;
            return new CallerNotePageDto(sessionId, page, Math.Max(0, remaining), reason,
                page.Count == 0 ? null : leaseUntil);
        }
        finally
        {
            sem.Release();
        }
    }

    /// <summary>Mark printed notes received. Completion notes stamp the parent-read receipt.</summary>
    public async Task<CallerNoteAckDto> AcknowledgeCallerNotesAsync(
        Guid sessionId, IReadOnlyList<Guid> ids, DateTime leaseUntil, CancellationToken ct)
    {
        var distinct = ids.Distinct().ToList();
        var received = new List<Guid>();
        var sem = GetLock(sessionId);
        await sem.WaitAsync(ct);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var now = UtcNow();
            var rows = await store.ListTrackedMessagesAsync(sessionId, distinct, ct);
            var marked = rows.Where(m => m.Status == QueuedMessageStatus.Pending && m.DeliveryAttempts == 0
                && m.LastDeliveryStartedAt == null).ToList();
            foreach (var row in marked)
            {
                row.Status = QueuedMessageStatus.Sent;
                row.SentAt = now;
                row.HoldUntil = null;
                row.DeliveryVerdict = DeliveryVerdict.Delivered;
                row.DeliveryVerdictAt = now;
            }
            await store.SaveAsync(ct);
            await store.RecordCollectedReportReceiptsAsync(marked, now, ct);
            received.AddRange(distinct.Where(id => marked.Any(m => m.Id == id)));
        }
        finally
        {
            sem.Release();
        }

        if (received.Count > 0)
            await PublishQueueChangedAsync(await GetQueueAsync(sessionId, ct), ct);
        return new CallerNoteAckDto(received, distinct.Where(id => !received.Contains(id)).ToList());
    }
}
