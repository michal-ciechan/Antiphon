using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed record DeadlineTranscriptEntry(long Sequence, string Kind, DateTime At);

internal static class DeadlineTranscript
{
    internal static async Task<DeadlineTranscriptEntry?> LoadLastEntryAsync(
        AppDbContext db, Guid sessionId, CancellationToken ct)
    {
        var bySequence = await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId)
            .OrderByDescending(t => t.Sequence)
            .Select(t => new DeadlineTranscriptEntry(t.Sequence, t.Kind, t.Timestamp ?? t.CreatedAt))
            .FirstOrDefaultAsync(ct);
        if (bySequence is null)
            return null;

        var byTimestamp = await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId)
            .OrderByDescending(t => t.Timestamp ?? t.CreatedAt)
            .ThenByDescending(t => t.Sequence)
            .Select(t => new DeadlineTranscriptEntry(t.Sequence, t.Kind, t.Timestamp ?? t.CreatedAt))
            .FirstOrDefaultAsync(ct);

        return byTimestamp is not null && byTimestamp.At > bySequence.At ? byTimestamp : bySequence;
    }
}
