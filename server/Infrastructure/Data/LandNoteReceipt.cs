using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-0641's transcript receipt contract for one land/completion note, shared by the reconciler
/// that confirms it and the CARD-0650 watchdog that only reads it. A prompt is receipt only when it
/// is in the note's destination session, above the keyed row's delivery floor, of a kind the note
/// accepts, and carries the complete expected text. Arrival alone, or the text quoted in a prompt
/// that is not this delivery, is never receipt.
/// </summary>
internal static class LandNoteReceipt
{
    /// <summary>
    /// CARD-0641 D-2: a submitted QueuedUserPrompt is receipt for non-legacy Held, Aged, Conflict
    /// and Outcome notes. Every other kind, including a legacy Outcome, stays on UserPrompt.
    /// </summary>
    public static bool AcceptsQueuedPrompt(bool isLegacy, LandNotificationKind kind) =>
        !isLegacy && kind is LandNotificationKind.Held
            or LandNotificationKind.Aged or LandNotificationKind.Conflict or LandNotificationKind.Outcome;

    /// <summary>
    /// Candidate prompts in <paramref name="session"/> above the delivery floor: the baseline
    /// sequence when the keyed row recorded one, else its delivery start less the clock tolerance.
    /// Null when the row has neither, so nothing can be receipt yet.
    /// </summary>
    public static IQueryable<TranscriptEntry>? Prompts(
        IQueryable<TranscriptEntry> entries,
        Guid session,
        bool isLegacy,
        LandNotificationKind kind,
        long? baselineSequence,
        DateTime? deliveryStartedAt,
        int clockToleranceSeconds)
    {
        var prompts = entries.Where(p => p.AgentSessionId == session && p.Text != null);
        prompts = AcceptsQueuedPrompt(isLegacy, kind)
            ? prompts.Where(p => p.Kind == TranscriptKinds.UserPrompt || p.Kind == TranscriptKinds.QueuedUserPrompt)
            : prompts.Where(p => p.Kind == TranscriptKinds.UserPrompt);
        if (baselineSequence is long floor)
            return prompts.Where(p => p.Sequence > floor);
        if (deliveryStartedAt is DateTime started)
        {
            var floorTime = started.AddSeconds(-Math.Max(0, clockToleranceSeconds));
            return prompts.Where(p => p.Timestamp >= floorTime);
        }

        return null;
    }

    /// <summary>
    /// CARD-1073. Same rows as <see cref="Prompts"/>, in sequence order, projecting sequence and
    /// text only and stopping at the first <see cref="IsReceipt"/> match.
    /// </summary>
    public static Task<ReceiptPrompt?> FirstReceiptAsync(
        AppDbContext db, IQueryable<TranscriptEntry> prompts, string expected, CancellationToken ct) =>
        FirstMatchingAsync(db, prompts, text => IsReceipt(expected, text), ct);

    // One page covers the 1,506-candidate miss budget (CARD-1121). Stream even the
    // first page so we stop matching immediately. The limit also bounds Npgsql's drain.
    private const int PageSize = 1536;

    internal static async Task<ReceiptPrompt?> FirstMatchingAsync(
        AppDbContext db, IQueryable<TranscriptEntry> prompts, Func<string, bool> matches, CancellationToken ct)
    {
        // Preserve the original SELECT's snapshot across page boundaries, including late
        // inserts into gaps. A caller-owned transaction (e.g. provider wait) may already
        // be READ COMMITTED. Keep one statement there instead of changing its isolation.
        if (db.Database.CurrentTransaction is not null)
            return await ScanAsync(prompts, matches, page: false, ct);

        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var receipt = await ScanAsync(prompts, matches, page: true, ct);
        await snapshot.CommitAsync(ct);
        return receipt;
    }

    private static async Task<ReceiptPrompt?> ScanAsync(
        IQueryable<TranscriptEntry> prompts, Func<string, bool> matches, bool page, CancellationToken ct)
    {
        long? cursor = null;
        while (true)
        {
            // The input is one session, unique on (AgentSessionId, Sequence). Each
            // full page removes exactly the prefix just tested, even with sparse keys.
            var remaining = cursor is long after ? prompts.Where(p => p.Sequence > after) : prompts;
            var query = remaining.OrderBy(p => p.Sequence).Select(p => new ReceiptPrompt(p.Sequence, p.Text!));
            if (page) query = query.Take(PageSize);

            var count = 0;
            await foreach (var row in query.AsAsyncEnumerable().WithCancellation(ct))
            {
                if (matches(row.Text)) return row;
                cursor = row.Sequence;
                count++;
            }
            if (!page || count < PageSize) return null;
        }
    }

    /// <summary>Identity (head window) and completeness (whole expected text), CARD-0055/CARD-0024.</summary>
    public static bool IsReceipt(string expected, string promptText) =>
        LandNoteReceiptMatch.IsReceipt(expected, promptText);
}
