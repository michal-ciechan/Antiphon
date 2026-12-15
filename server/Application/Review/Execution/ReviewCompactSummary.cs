using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// GitHub #278: <c>Review:Policy:SummaryShape</c> <c>compact</c> folds the review summary, the bot approval and the gate round summary into
/// one <c>&lt;details&gt;</c> block. Its <c>&lt;summary&gt;</c> line is server-written only: a verdict emoji, an HTML link to the run, the
/// round, the verdict, the open counts by severity and (when ShowCost shows figures) the run's cost. The whole default body sits inside,
/// and the GitHub #233 cost footer is nested as its last element. Unset or <c>default</c> leaves every body byte for byte.
/// </summary>
internal static partial class ReviewCompactSummary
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
        var name = runUrl is null ? "Antiphon review" : $"<a href=\"{AttributeUrl(runUrl)}\">Antiphon review</a>";
        var text = new StringBuilder(verdict.Emoji).Append(' ').Append(name)
            .Append(" · round ").Append(round.ToString(CultureInfo.InvariantCulture))
            .Append(" · ").Append(verdict.Verdict)
            .Append(" · ").Append(counts.Text());
        if (cost is not null)
            text.Append(" · ").Append(cost);
        return text.ToString();
    }

    /// <summary>GitHub #278 point 5: the run URL escaped for an HTML attribute (the <c>runUrl</c> template slot); empty without one.</summary>
    public static string AttributeUrl(string? runUrl) => runUrl is null ? "" : WebUtility.HtmlEncode(runUrl);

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

    /// <summary>
    /// CARD-2487 review D-1: model-written text (finding titles and body lines, the advice titles and rationale on the approval, file
    /// paths) with every <c>&lt;details</c> and <c>&lt;/details</c> made inert by encoding its <c>&lt;</c> as <c>&amp;lt;</c>, in any case.
    /// The compact body is one <c>&lt;details&gt;</c> block, so a model-written tag could otherwise close it (or a nested block) early.
    /// Applied in compact mode only: off, every body keeps the text as written, byte for byte.
    /// </summary>
    public static string Inert(string? text) => string.IsNullOrEmpty(text) ? text ?? "" : DetailsTag().Replace(text, "&lt;");

    [GeneratedRegex("<(?=/?details)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DetailsTag();

    /// <summary>
    /// CARD-2487 review D-1: a model-written body's lines as they go into a folded per-finding block, with a closing fence added when
    /// they open a fence they never close. Without it the block's own <c>&lt;/details&gt;</c>, every later finding, the footer and the
    /// compact block's close would read as code. A fence is a line indented at most three spaces that starts with three or more
    /// backticks or tildes (a backtick fence's info string has no backtick); it closes on a line of at least as many of the same
    /// character and nothing else. Null when every fence the lines open is closed.
    /// </summary>
    public static string? UnclosedFence(IEnumerable<string> lines)
    {
        string? open = null;
        foreach (var line in lines)
        {
            var indent = line.Length - line.TrimStart(' ').Length;
            var text = line.TrimStart(' ');
            if (indent > 3 || text.Length < 3 || text[0] is not ('`' or '~'))
                continue;
            var run = text.TakeWhile(c => c == text[0]).Count();
            if (run < 3)
                continue;
            if (open is null)
            {
                if (text[0] != '`' || text.IndexOf('`', run) < 0)
                    open = new string(text[0], run);
            }
            else if (text[0] == open[0] && run >= open.Length && string.IsNullOrWhiteSpace(text[run..]))
                open = null;
        }
        return open;
    }

    /// <summary>The run's total cost for the line, or null when ShowCost is off (the line then names no figure).</summary>
    public static string? Cost(ReviewWalk walk, ReviewPolicySettings policy)
    {
        var display = ReviewCostDisplay.For(policy);
        return display.ShowsSlots ? ReviewRunUsage.Money(ReviewRunUsage.From(walk).Run.Total, display) : null;
    }
}
