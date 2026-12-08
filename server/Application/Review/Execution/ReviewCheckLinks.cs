using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// GitHub #202: check ids in PR comments (round summary reasons, the approval rationale, finding threads, the summary's selected
/// checks) as links to the check's detail page on the instance (<c>/review-checks/{id}?run={runId}</c>), with the check's title
/// after the first mention in a body. Made only when <c>Review:PublicBaseUrl</c> is a valid public URL; without one there is no
/// linker and every body keeps its plain text.
/// </summary>
public sealed partial class ReviewCheckLinks
{
    private readonly string publicBaseUrl;
    private readonly Guid? runId;
    private readonly IReadOnlyDictionary<string, string> titles;

    private ReviewCheckLinks(string publicBaseUrl, Guid? runId, IReadOnlyDictionary<string, string> titles)
    {
        this.publicBaseUrl = publicBaseUrl;
        this.runId = runId;
        this.titles = titles;
    }

    /// <summary>The linker for <paramref name="publicBaseUrl"/>, or null when it is absent or invalid (plain text stays).</summary>
    public static ReviewCheckLinks? For(string? publicBaseUrl, Guid? runId, IEnumerable<(string Id, string Title)>? titles = null)
    {
        if (ReviewRunUrl.Root(publicBaseUrl) is null)
            return null;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, title) in titles ?? [])
        {
            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(title))
                map.TryAdd(id, title);
        }

        return new ReviewCheckLinks(publicBaseUrl!, runId, map);
    }

    /// <summary>The check's detail page.</summary>
    public string Url(string checkId) => ReviewRunUrl.CheckUrl(publicBaseUrl, checkId, runId)!;

    /// <summary>The check's title when the run's selection named it, else null.</summary>
    public string? Title(string checkId) => titles.GetValueOrDefault(checkId);

    /// <summary>A fresh scope for one comment body: the first mention of each check carries its title.</summary>
    public Mentions Body() => new(this);

    /// <summary>The mentions of checks in one comment body.</summary>
    public sealed class Mentions(ReviewCheckLinks links)
    {
        private readonly HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The id as a link (<c>[ID](&lt;url&gt;)</c>), with <c> (Title)</c> the first time the body names it.</summary>
        public string Mention(string checkId)
        {
            var first = seen.Add(checkId);
            var link = Link(checkId);
            return first && links.Title(checkId) is { } title ? $"{link} ({ReviewSummaryRenderer.Literal(title)})" : link;
        }

        /// <summary>The id as a link without its title (where the title follows anyway); counts as its first mention.</summary>
        public string Link(string checkId)
        {
            seen.Add(checkId);
            return $"[{ReviewSummaryRenderer.Literal(checkId)}](<{links.Url(checkId)}>)";
        }

        /// <summary>
        /// One gate reason as literal Markdown with the check it names linked: <c>check X requires a human</c> and
        /// <c>high-severity check X was marked unverified (...)</c>; any other reason is literal text, as without a linker.
        /// </summary>
        public string Reason(string reason)
        {
            if (CheckReason().Match(reason) is not { Success: true } match)
                return ReviewSummaryRenderer.Literal(reason);
            return ReviewSummaryRenderer.Literal(match.Groups["pre"].Value) + " " + Mention(match.Groups["id"].Value)
                + " " + ReviewSummaryRenderer.Literal(match.Groups["post"].Value);
        }
    }

    [GeneratedRegex(@"^(?<pre>(?:high-severity )?check) (?<id>[^\s()]+) (?<post>(?:requires a human|was marked unverified\b.*))$",
        RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex CheckReason();
}
