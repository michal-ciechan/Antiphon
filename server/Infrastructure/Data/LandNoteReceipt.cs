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

    private sealed record PromptRow(long Sequence, string Text);

    private static IQueryable<PromptRow> Ordered(IQueryable<TranscriptEntry> prompts) =>
        prompts.OrderBy(p => p.Sequence).Select(p => new PromptRow(p.Sequence, p.Text!));

    internal static async Task<ReceiptPrompt?> FirstMatchingAsync(
        AppDbContext db, IQueryable<TranscriptEntry> prompts, Func<string, bool> matches, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            // Preserve the original SELECT's snapshot, including across backfills into gaps.
            await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            // The input is one session, unique on (AgentSessionId, Sequence). A strict
            // lower bound removes exactly the prefix already tested, even with sparse keys.
            var receipt = await ScanAsync(cursor => Ordered(cursor is long after
                ? prompts.Where(p => p.Sequence > after) : prompts).Take(PageSize), matches, ct);
            await snapshot.CommitAsync(ct);
            return receipt;
        }

        // Provider warnings already own a READ COMMITTED transaction. A PostgreSQL cursor
        // keeps one snapshot without changing the writer's isolation. Use EF's parameterized
        // SELECT unchanged, including the delivery floor and the accepted prompt kinds.
        await using var declare = Ordered(prompts).CreateDbCommand();
        declare.CommandText = "DECLARE antiphon_receipt NO SCROLL CURSOR FOR " + declare.CommandText;
        await declare.ExecuteNonQueryAsync(ct);
        var fetch = FormattableString.Invariant($"FETCH FORWARD {PageSize} FROM antiphon_receipt");
        var page = db.Database.SqlQueryRaw<PromptRow>(fetch);
        var found = await ScanAsync(_ => page, matches, ct);
        // On a failed scan, rollback of the enclosing transaction closes its cursor.
        await db.Database.ExecuteSqlRawAsync("CLOSE antiphon_receipt", ct);
        return found;
    }

    private static async Task<ReceiptPrompt?> ScanAsync(
        Func<long?, IQueryable<PromptRow>> next, Func<string, bool> matches, CancellationToken ct)
    {
        long? cursor = null;
        while (true)
        {
            var count = 0;
            await foreach (var row in next(cursor).AsAsyncEnumerable().WithCancellation(ct))
            {
                if (matches(row.Text)) return new ReceiptPrompt(row.Sequence, row.Text);
                cursor = row.Sequence;
                count++;
            }
            if (count < PageSize) return null;
        }
    }

    /// <summary>Identity (head window) and completeness (whole expected text), CARD-0055/CARD-0024.</summary>
    public static bool IsReceipt(string expected, string promptText) =>
        LandNoteReceiptMatch.IsReceipt(expected, promptText);
}
