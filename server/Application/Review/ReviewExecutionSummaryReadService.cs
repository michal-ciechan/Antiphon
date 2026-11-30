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
        var pageBytes = PageBytes(offset, limit);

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

        return PageWindow(window, offset, pageBytes);
    }

    /// <summary>The page size in UTF-8 bytes, after checking the offset and limit.</summary>
    internal static int PageBytes(int offset, int? limit)
    {
        var pageBytes = limit ?? MaxPageBytes;
        if (pageBytes is < MinPageBytes or > MaxPageBytes)
            throw new ValidationException(nameof(limit), $"limit must be between {MinPageBytes} and {MaxPageBytes} UTF-8 bytes.");
        if (offset < 0)
            throw new ValidationException(nameof(offset), "offset must be non-negative.");
        return pageBytes;
    }

    /// <summary>
    /// One page from <paramref name="window"/>, the text starting at scalar <c>max(0, offset - 1)</c>.
    /// The page keeps Unicode scalars and CRLF pairs whole; <c>NextOffset</c> is null at the end.
    /// </summary>
    internal static ReviewExecutionSummaryPageDto PageWindow(string window, int offset, int pageBytes)
    {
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
