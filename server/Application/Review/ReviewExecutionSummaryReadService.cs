using System.Text;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Application.Review;

public sealed record ReviewExecutionSummaryPageDto(string Text, int? NextOffset);

public sealed class ReviewExecutionSummaryReadService(AppDbContext db, ReviewReadScope reads, ReviewViewer viewer)
{
    private const int MinPageBytes = 4;
    private const int MaxPageBytes = 4096;

    public async Task<ReviewExecutionSummaryPageDto> ReadPageAsync(
        Guid runId, Guid executionId, int offset, int? limit, CancellationToken ct)
    {
        var pageBytes = limit ?? MaxPageBytes;
        if (pageBytes is < MinPageBytes or > MaxPageBytes)
            throw new ValidationException(nameof(limit), $"limit must be between {MinPageBytes} and {MaxPageBytes} UTF-8 bytes.");
        if (offset < 0)
            throw new ValidationException(nameof(offset), "offset must be non-negative.");

        // PostgreSQL substr counts Unicode scalars. Read one character ahead for CRLF and EOF,
        // and one behind a nonzero offset to reject offsets inside a CRLF pair.
        var windowOffset = Math.Max(0, offset - 1);
        var windowLength = pageBytes + (offset > 0 ? 2 : 1);
        var runIds = reads.RunIds(viewer);
        var window = await db.ReviewNodeExecutions.AsNoTracking()
            .Where(execution => execution.Id == executionId && execution.RunId == runId && runIds.Contains(execution.RunId))
            .Select(execution => execution.Summary!.Substring(windowOffset, windowLength))
            .SingleOrDefaultAsync(ct)
            ?? throw reads.NotFound("Review execution summary", executionId);

        if (offset > 0 && (window.Length == 0 || window.StartsWith("\r\n", StringComparison.Ordinal)))
            throw new ValidationException(nameof(offset), "offset must be within the summary and cannot split a CRLF pair.");

        var start = offset == 0 ? 0 : Rune.GetRuneAt(window, 0).Utf16SequenceLength;
        var end = start;
        var nextOffset = offset;
        var remaining = pageBytes;
        while (end < window.Length)
        {
            var rune = Rune.GetRuneAt(window, end);
            var isCrLf = rune.Value == '\r' && end + 1 < window.Length && window[end + 1] == '\n';
            var bytes = isCrLf ? 2 : rune.Utf8SequenceLength;
            if (bytes > remaining)
                break;

            end += isCrLf ? 2 : rune.Utf16SequenceLength;
            nextOffset += isCrLf ? 2 : 1;
            remaining -= bytes;
        }

        return new ReviewExecutionSummaryPageDto(window[start..end], end < window.Length ? nextOffset : null);
    }
}
