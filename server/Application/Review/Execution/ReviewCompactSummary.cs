using System.Globalization;
using System.Net;
using System.Text;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// GitHub #278: <c>Review:Policy:SummaryShape</c> <c>compact</c> folds the review summary, the bot approval and the gate round summary into
/// one <c>&lt;details&gt;</c> block. Its <c>&lt;summary&gt;</c> line is server-written only: a verdict emoji, an HTML link to the run, the
/// round, the verdict, the open counts by severity and (when ShowCost shows figures) the run's cost. The whole default body sits inside,
/// and the GitHub #233 cost footer is nested as its last element. Unset or <c>default</c> leaves every body byte for byte.
/// </summary>
internal static class ReviewCompactSummary
{
    public const string Default = "default";
    public const string Compact = "compact";

    /// <summary>The shape a value names, or null when it names none (startup and layer validation refuse it).</summary>
    public static string? ParseShape(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Default => Default,
        Compact => Compact,
        _ => null,
    };

    /// <summary>True when the effective (per-repo, layered) policy asks for the compact shape.</summary>
    public static bool IsOn(ReviewPolicySettings? policy) => ParseShape(policy?.SummaryShape) == Compact;

    /// <summary>The open findings a line counts, by severity.</summary>
    public sealed record Counts(int Blocker, int Major, int Minor, int Nit)
    {
        public int Open => Blocker + Major + Minor + Nit;

        public static Counts Of(IEnumerable<ReviewSeverity> severities)
        {
            int blocker = 0, major = 0, minor = 0, nit = 0;
            foreach (var severity in severities)
            {
                switch (severity)
                {
                    case ReviewSeverity.Blocker: blocker++; break;
                    case ReviewSeverity.Major: major++; break;
                    case ReviewSeverity.Minor: minor++; break;
                    default: nit++; break;
                }
            }
            return new(blocker, major, minor, nit);
        }

        /// <summary><c>0 open</c>, or <c>3 open (1 blocker, 2 major)</c>.</summary>
        public string Text()
        {
            var parts = new[] { (Blocker, "blocker"), (Major, "major"), (Minor, "minor"), (Nit, "nit") }
                .Where(p => p.Item1 > 0).Select(p => $"{p.Item1.ToString(CultureInfo.InvariantCulture)} {p.Item2}").ToList();
            var open = $"{Open.ToString(CultureInfo.InvariantCulture)} open";
            return parts.Count == 0 ? open : $"{open} ({string.Join(", ", parts)})";
        }
    }

    /// <summary>
    /// The verdict, in the card's order: any open blocker (❌ blockers), then a person required (👤 <paramref name="human"/>), then any open
    /// major (⚠️ majors), then only minors or nits (💬 minors only), else ✅ <paramref name="clean"/>.
    /// </summary>
    public static (string Emoji, string Verdict) Verdict(Counts counts, string? human, string clean)
    {
        if (counts.Blocker > 0)
            return ("❌", "blockers");
        if (human is not null)
            return ("👤", human);
        if (counts.Major > 0)
            return ("⚠️", "majors");
        if (counts.Minor + counts.Nit > 0)
            return ("💬", "minors only");
        return ("✅", clean);
    }

    /// <summary>
    /// The summary line: <c>⚠️ &lt;a href="RUN_URL"&gt;Antiphon review&lt;/a&gt; · round 2 · majors · 2 open (2 major) · &amp;#36;6.89</c>.
    /// GitHub renders no Markdown inside <c>&lt;summary&gt;</c>, so the run link is an HTML anchor, its URL attribute-encoded; without a
    /// public run URL the name is plain text. <paramref name="cost"/> is null unless ShowCost shows figures.
    /// </summary>
    public static string Line((string Emoji, string Verdict) verdict, int round, Counts counts, string? runUrl, string? cost)
    {
        var name = runUrl is null ? "Antiphon review" : $"<a href=\"{WebUtility.HtmlEncode(runUrl)}\">Antiphon review</a>";
        var text = new StringBuilder(verdict.Emoji).Append(' ').Append(name)
            .Append(" · round ").Append(round.ToString(CultureInfo.InvariantCulture))
            .Append(" · ").Append(verdict.Verdict)
            .Append(" · ").Append(counts.Text());
        if (cost is not null)
            text.Append(" · ").Append(cost);
        return text.ToString();
    }

    /// <summary>
    /// The compact body: one <c>&lt;details&gt;</c> block whose summary is <paramref name="line"/>, holding <paramref name="body"/>, then the
    /// cost footer (its headline and its own collapsed block) as the last element. Blank lines keep the Markdown inside rendering.
    /// </summary>
    public static string Wrap(string line, string body, string? costFooter, string newline)
    {
        var text = new StringBuilder("<details><summary>").Append(line).Append("</summary>").Append(newline).Append(newline)
            .Append(body.Trim()).Append(newline).Append(newline);
        if (!string.IsNullOrWhiteSpace(costFooter))
            text.Append(costFooter.Trim().ReplaceLineEndings(newline)).Append(newline).Append(newline);
        return text.Append("</details>").Append(newline).ToString();
    }

    /// <summary>The run's total cost for the line, or null when ShowCost is off (the line then names no figure).</summary>
    public static string? Cost(ReviewWalk walk, ReviewPolicySettings policy)
    {
        var display = ReviewCostDisplay.For(policy);
        return display.ShowsSlots ? ReviewRunUsage.Money(ReviewRunUsage.From(walk).Run.Total, display) : null;
    }
}
