using System.Text;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>The summary the run detail sends for one execution (GH-61 S-PAY).</summary>
public readonly record struct ReviewSummaryPreview(string? Summary, bool Truncated, int? Length);

/// <summary>
/// Cuts a long execution summary to a preview for the run detail (GH-61 S-PAY). A body over
/// <see cref="WholeBodyBytes"/> UTF-8 bytes is sent as its first <see cref="PreviewChars"/> characters
/// with <c>summaryTruncated</c> and <c>summaryLength</c>, the body length in Unicode scalars (the
/// paged summary read's offset unit), so the client pages the rest from the server and stops before
/// the warning block the executor appends. The body is the summary without that block, split as
/// <c>executionOutput.ts</c> <c>summaryWithoutLegacyWarnings</c> splits it. Short summaries and
/// route failures (the missing-edge line follows the warning block) stay whole.
/// </summary>
public static class ReviewExecutionPreview
{
    public const int WholeBodyBytes = 4096;
    public const int PreviewChars = 1024;

    public static ReviewSummaryPreview Read(ReviewNodeExecution execution)
    {
        var summary = execution.Summary;
        if (summary is null || Encoding.UTF8.GetByteCount(summary) <= WholeBodyBytes || IsRouteFailure(execution, summary))
            return new ReviewSummaryPreview(summary, false, null);

        var body = summary;
        if (execution.Warnings is { Length: > 0 } warnings)
        {
            var block = "\n" + string.Join("\n", warnings);
            if (summary.EndsWith(block, StringComparison.Ordinal))
                body = summary[..^block.Length];
        }
        if (Encoding.UTF8.GetByteCount(body) <= WholeBodyBytes)
            return new ReviewSummaryPreview(summary, false, null);

        var length = 0;
        foreach (var _ in body.EnumerateRunes())
            length++;
        return new ReviewSummaryPreview(body[..Boundary(body, PreviewChars)], true, length);
    }

    private static bool IsRouteFailure(ReviewNodeExecution execution, string summary) =>
        execution.Status == ReviewNodeStatus.Failed
        && summary.EndsWith($"No edge leaves '{execution.NodeId}' for outcome '{execution.Outcome ?? "(none)"}'.", StringComparison.Ordinal);

    /// <summary>Moves a cut at <paramref name="index"/> back so it splits no surrogate pair or CRLF pair.</summary>
    private static int Boundary(string text, int index) =>
        index > 0 && index < text.Length
        && ((char.IsHighSurrogate(text[index - 1]) && char.IsLowSurrogate(text[index])) || (text[index - 1] == '\r' && text[index] == '\n'))
            ? index - 1
            : index;
}
