using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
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
/// it.</para>
///
/// <para>Acknowledge takes a row only if it passes the same collect test (still Pending, never
/// typed, a collectable kind) and still carries the exact lease stamp of the page the caller
/// printed. A lease that ran out while the caller was reading is still acknowledged if nothing
/// touched the row since. Anything else comes back as not taken and stays with the queue: a row
/// typed meanwhile was delivered; a row another collect re-leased is printed and acknowledged by
/// that page; a row whose hold was released is typed or collected again. Each path delivers the
/// note at least once, so nothing is lost; the worst case is a duplicate. Send-now ignores holds,
/// as it always has, so it is the one way a leased note can also be typed.</para>
///
/// <para>Only notes Antiphon wrote for the caller are collected (completions, checks, system
/// notes). Human turns (operator, channel, mention and scheduled prompts), supervision input and
/// runtime-owned rows (remote-control arms, keyed runtime actions, rules and pin refreshes,
/// specialist briefs, deferred original work) keep their typed delivery.</para>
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

    // A stop or same-id resume may have won while the authenticated reader waited for the
    // queue. Hold the session row through the write, in standing selection's lock order.
    private static async Task<DateTime> LockReaderAsync(ISessionMessageQueueStore store,
        (Guid SessionId, DateTime? StandingGeneration) reader, CancellationToken ct)
    {
        var session = await store.RowLocks.LockForNoKeyUpdateAsync<AgentSession>(reader.SessionId, ct)
            ? await store.FindSessionUntrackedAsync(reader.SessionId, ct)
            : null;
        if (session is not { Status: SessionStatus.Running }
            || reader.StandingGeneration is DateTime expected && session.StartedAt != expected)
            throw new ForbiddenException("The caller's session has stopped or restarted.");
        return session.StartedAt;
    }

    /// <summary>Lease and return the oldest page of the session's collectable notes.</summary>
    public async Task<CallerNotePageDto> CollectCallerNotesAsync(
        (Guid SessionId, DateTime? StandingGeneration) reader, int limit, CancellationToken ct)
    {
        var sessionId = reader.SessionId;
        limit = Math.Clamp(limit <= 0 ? CallerNotePageDefault : limit, 1, CallerNotePageMax);
        var reason = await ModalBlockReasonAsync(sessionId, ct);
        var sem = GetLock(sessionId);
        await sem.WaitAsync(ct);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            await using var tx = await store.BeginAsync(ct);
            var generation = await LockReaderAsync(store, reader, ct);
            var now = UtcNow();
            // Whole milliseconds, so the stamp the caller echoes back compares equal after the round trip.
            var leaseUntil = now + CallerNoteLease;
            leaseUntil = leaseUntil.AddTicks(-(leaseUntil.Ticks % TimeSpan.TicksPerMillisecond));
            var page = new List<CallerNoteDto>();
            var bytes = 0L;
            foreach (var row in await store.ListCollectableNotesAsync(sessionId, now, limit, ct))
            {
                var body = row.RemoteSpillBody ?? row.Body;
                var size = System.Text.Encoding.UTF8.GetByteCount(body);
                if (page.Count > 0 && bytes + size > PendingNotePageMaxBytes) break;
                bytes += size;
                row.HoldUntil = leaseUntil;
                // Bind the page to the reader. A subsequent typing attempt writes its own
                // generation and attempt floor. Collection alone proves neither.
                row.LastDeliveryGeneration = generation;
                page.Add(new CallerNoteDto(row.Id, row.Sequence, body, row.CreatedAt, row.Origin.ToString(),
                    row.NoteHeader, row.SourceTaskId));
            }
            await store.SaveAsync(ct);
            await tx.CommitAsync(ct);
            var remaining = await store.CountPendingAsync(sessionId, ct) - page.Count;
            return new CallerNotePageDto(sessionId, page, Math.Max(0, remaining), reason,
                page.Count == 0 ? null : leaseUntil);
        }
        finally
        {
            sem.Release();
        }
    }

    /// <summary>
    /// Mark printed notes received: only rows the page with this <paramref name="leaseUntil"/> handed
    /// out that still pass the collect test. Completion notes stamp the parent-read receipt.
    /// </summary>
    public async Task<CallerNoteAckDto> AcknowledgeCallerNotesAsync(
        (Guid SessionId, DateTime? StandingGeneration) reader, IReadOnlyList<Guid> ids, DateTime leaseUntil, CancellationToken ct)
    {
        var sessionId = reader.SessionId;
        var distinct = ids.Distinct().ToList();
        var received = new List<Guid>();
        var sem = GetLock(sessionId);
        await sem.WaitAsync(ct);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            // The receipt uses a set-based update. A failed stamp must leave the page retryable.
            await using var tx = await store.BeginAsync(ct);
            // CARD-1600: findings and runner reset take tasks first. Re-read the lease
            // under the reader lock before writing any queue rows or receipts.
            await store.LockLeasedNoteTasksAsync(sessionId, distinct, leaseUntil, ct);
            var generation = await LockReaderAsync(store, reader, ct);
            var now = UtcNow();
            var marked = await store.ListLeasedNotesAsync(sessionId, distinct, leaseUntil, ct);
            marked.RemoveAll(m => m.LastDeliveryGeneration != generation);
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
            await tx.CommitAsync(ct);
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
