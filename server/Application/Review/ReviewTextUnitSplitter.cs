using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Review;

internal sealed partial class ReviewTextUnitSplitter : IReviewUnitSplitter
{
    public bool Supports(string path) => Path.GetExtension(path).ToLowerInvariant() is ".md" or ".yaml" or ".yml" or ".json" or ".sql";

    public IReadOnlyList<ReviewUnitSpan> Split(string path, string text, int preferredMaxChars, CancellationToken ct) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".md" => MarkdownSpans(text),
            ".yaml" or ".yml" or ".json" => ReviewStructuredUnitSpans.Split(text, preferredMaxChars, ct),
            ".sql" => ReviewSqlUnitSpans.Split(text, ct),
            _ => [],
        };

    private static IReadOnlyList<ReviewUnitSpan> MarkdownSpans(string text)
    {
        var headings = Heading().Matches(text);
        return headings.Select((heading, i) => new ReviewUnitSpan("heading", heading.Groups[1].Value.Trim(), heading.Index,
            i + 1 < headings.Count ? headings[i + 1].Index : text.Length)).ToList();
    }

    [GeneratedRegex(@"(?m)^ {0,3}#{1,6}[ \t]+([^\n]+)")]
    private static partial Regex Heading();
}
