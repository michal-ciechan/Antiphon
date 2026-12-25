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

    /// <summary>
    /// The shape a value names, or null when it names none (startup and layer validation refuse it). GitHub #278 follow-up: <c>layout</c>
    /// posts <c>Review:Policy:SummaryLayout</c> (<see cref="ReviewSummaryLayout"/>).
    /// </summary>
    public static string? ParseShape(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Default => Default,
        Compact => Compact,
        ReviewSummaryLayout.Shape => ReviewSummaryLayout.Shape,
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
        var text = new StringBuilder(verdict.Emoji).Append(' ').Append(RunLink(runUrl))
            .Append(" · round ").Append(round.ToString(CultureInfo.InvariantCulture))
            .Append(" · ").Append(verdict.Verdict)
            .Append(" · ").Append(counts.Text());
        if (cost is not null)
            text.Append(" · ").Append(cost);
        return text.ToString();
    }

    /// <summary>GitHub #278 point 5: the run URL escaped for an HTML attribute (the <c>run.url</c> template slot); empty without one.</summary>
    public static string AttributeUrl(string? runUrl) => runUrl is null ? "" : WebUtility.HtmlEncode(runUrl);

    /// <summary>
    /// GitHub #278: <c>&lt;a href="RUN_URL"&gt;Antiphon review&lt;/a&gt;</c> (the <c>run.link</c> slot), an HTML link because GitHub renders no
    /// Markdown inside <c>&lt;summary&gt;</c>; plain <c>Antiphon review</c> without a public run URL.
    /// </summary>
    public static string RunLink(string? runUrl) => runUrl is null ? "Antiphon review" : $"<a href=\"{AttributeUrl(runUrl)}\">Antiphon review</a>";

    /// <summary>
    /// GitHub #278 (operator follow-up): the verdict as the template slots and summary layouts name it, as a key (for the layout's emoji
    /// overrides) and a label, in the card's order: a bot approval is <c>approved</c>; else any open blocker (<c>BLOCKERS</c>), then a person
    /// required (<c>HUMAN REQUIRED</c>), then any open major (<c>MAJOR</c>), then only minors or nits (<c>MINOR</c>), else <c>CLEAN</c>.
    /// </summary>
    public static (string Key, string Label) LabelOf(Counts counts, bool humanRequired, bool approval = false)
    {
        if (approval)
            return (Approved, "APPROVED");
        if (counts.Blocker > 0)
            return (Blockers, "BLOCKERS");
        if (humanRequired)
            return (HumanRequired, "HUMAN REQUIRED");
        if (counts.Major > 0)
            return (Major, "MAJOR");
        if (counts.Minor + counts.Nit > 0)
            return (MinorOnly, "MINOR");
        return (Clean, "CLEAN");
    }

    public const string Approved = "approved";
    public const string Blockers = "blockers";
    public const string HumanRequired = "humanRequired";
    public const string Major = "major";
    public const string MinorOnly = "minorOnly";
    public const string Clean = "clean";

    /// <summary>
    /// The emoji for a verdict key: the policy's <c>SummaryLayout:Emoji</c> override when set (a clean round takes the approved one), else
    /// ✅ approved or clean, ❌ blockers, 👤 human required, ⚠️ major, 💬 minor only.
    /// </summary>
    public static string EmojiOf(string key, ReviewSummaryLayoutEmoji? overrides)
    {
        var chosen = key switch
        {
            Blockers => overrides?.Blockers,
            HumanRequired => overrides?.HumanRequired,
            Major => overrides?.Major,
            MinorOnly => overrides?.MinorOnly,
            _ => overrides?.Approved,
        };
        return string.IsNullOrWhiteSpace(chosen) ? key switch
        {
            Blockers => "❌",
            HumanRequired => "👤",
            Major => "⚠️",
            MinorOnly => "💬",
            _ => "✅",
        } : chosen.Trim();
    }

    /// <summary>
    /// GitHub #278: the inline slots every summary kind shares (<see cref="Workflows.ReviewSummaryTemplate.IsShared"/>), or null for any
    /// other name. <paramref name="fixedCount"/> and <paramref name="runUrl"/> are read only when a template places them.
    /// </summary>
    public static string? SharedSlot(string name, Counts counts, (string Key, string Label) verdict, ReviewSummaryLayoutEmoji? emoji,
        Func<int> fixedCount, Func<string?> runUrl, int? prNumber, string repo, string humanReasons) => name switch
    {
        "verdict.label" => verdict.Label,
        "verdict.emoji" => EmojiOf(verdict.Key, emoji),
        "counts.blocker" => Number(counts.Blocker),
        "counts.major" => Number(counts.Major),
        "counts.minor" => Number(counts.Minor),
        "counts.nit" => Number(counts.Nit),
        "counts.open" => Number(counts.Open),
        "counts.fixed" => Number(fixedCount()),
        "run.url" => AttributeUrl(runUrl()),
        "run.link" => RunLink(runUrl()),
        // The PR's own number: GitHub links #N in its own repo to the PR itself.
        "pr.number" => prNumber is { } number ? "#" + Number(number) : "",
        "repo" => ReviewSummaryRenderer.Literal(repo),
        "human.reasons" => humanReasons,
        _ => null,
    };

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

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
    /// paths) with every <c>&lt;details</c> and <c>&lt;/details</c> made inert, in any case. The compact body is one <c>&lt;details&gt;</c>
    /// block, so a model-written tag could otherwise close it (or a nested block) early. CARD-2508 A-4: the <c>&lt;</c> stays and a
    /// zero-width space follows it, so the text looks the same inside a fence or a code span as outside (an entity would show as
    /// <c>&amp;lt;</c> in code). Applied in compact mode only: off, every body keeps the text as written, byte for byte.
    /// </summary>
    public static string Inert(string? text) => string.IsNullOrEmpty(text) ? text ?? "" : DetailsTag().Replace(text, "<" + ZeroWidthSpace);

    private const string ZeroWidthSpace = "​";

    [GeneratedRegex("<(?=/?details)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DetailsTag();

    /// <summary>
    /// CARD-2487 review D-1: a model-written body's lines, as they go into a folded per-finding block, need a closing fence added when
    /// they open a fence they never close. Without it the block's own <c>&lt;/details&gt;</c>, every later finding, the footer and the
    /// compact block's close would read as code. A fence is a line indented at most three spaces that starts with three or more
    /// backticks or tildes (a backtick fence's info string has no backtick); it closes on a line of at least as many of the same
    /// character and nothing else. CARD-2508 A-3: a fence line inside a raw HTML block is HTML, not a fence. Null when every fence the
    /// lines open is closed.
    /// </summary>
    public static string? UnclosedFence(IEnumerable<string> lines)
    {
        var scan = new BlockScan();
        foreach (var line in lines)
            scan.Next(line);
        return scan.Fence;
    }

    /// <summary>
    /// CARD-2508 A-5, both shapes: a body line that opens a raw HTML block of CommonMark types 1 to 5 (<c>&lt;pre</c>, <c>&lt;script</c>,
    /// <c>&lt;style</c>, <c>&lt;textarea</c>, <c>&lt;!--</c>, <c>&lt;?</c>, <c>&lt;!X</c>, <c>&lt;![CDATA[</c>) that no line of the body
    /// closes would be raw HTML to the end of the finding's list item, hiding the rest of the summary. Such a line gets a zero-width space
    /// after its <c>&lt;</c>, so it is text that reads as written. CARD-2508 review D-1: a line of a raw HTML block (any type, the line
    /// that opens it included) is HTML to the browser, so a type 1 to 5 start anywhere in it whose end marker the rest of that block never
    /// holds gets the same zero-width space (round 2: after the block ends, an end marker is escaped Markdown and closes nothing). The
    /// caller passes the lines as shown (compact mode: after <see cref="Inert"/>), so an inert <c>&lt;details&gt;</c> line is read as the
    /// text it is. A block the body closes, a line inside a fence and every other line are left as written.
    /// </summary>
    public static IReadOnlyList<string> Unhide(IReadOnlyList<string> lines)
    {
        var shown = lines.ToArray();
        var scan = new BlockScan();
        for (var i = 0; i < shown.Length; i++)
        {
            if (scan.Raw(shown[i]) is { } end && !shown.Skip(i).Any(end))
                shown[i] = Break(shown[i], shown[i].IndexOf('<'));
            if (scan.Html(shown[i]))
            {
                // Round-2 D-1: only the lines still inside the enclosing block can close a start in it; after it, an end marker is
                // escaped Markdown or code.
                var block = scan.Through(shown[i]) is { } blockEnd ? Inside(shown.Skip(i + 1), blockEnd) : [];
                // Right to left, so a break does not move the starts still to check.
                for (var at = shown[i].LastIndexOf('<'); at >= 0; at = at == 0 ? -1 : shown[i].LastIndexOf('<', at - 1))
                {
                    if (BlockScan.RawStart(shown[i][at..]) is { } inner && !inner(shown[i][at..]) && !block.Any(inner))
                        shown[i] = Break(shown[i], at);
                }
            }
            scan.Next(shown[i]);
        }
        return shown;

        static string Break(string line, int at) => line[..(at + 1)] + ZeroWidthSpace + line[(at + 1)..];

        static List<string> Inside(IEnumerable<string> later, Func<string, bool> blockEnd)
        {
            var inside = new List<string>();
            foreach (var line in later)
            {
                inside.Add(line);
                if (blockEnd(line))
                    break;
            }
            return inside;
        }
    }

    /// <summary>
    /// The block structure Markdown reads, a line at a time: an open fence, an open raw HTML block (with the condition that ends it), and
    /// whether a paragraph is open (a lone complete tag, HTML block type 7, cannot interrupt one). Containers are not modelled: the lines
    /// are one finding's body, inside its list item.
    /// </summary>
    private sealed class BlockScan
    {
        private Func<string, bool>? html;
        private bool paragraph;

        /// <summary>The fence the lines so far leave open, or null.</summary>
        public string? Fence { get; private set; }

        /// <summary>The end condition of a type 1 to 5 HTML block <paramref name="line"/> would open here, or null.</summary>
        public Func<string, bool>? Raw(string line) =>
            Fence is null && html is null && Indent(line) <= 3 && Start(line.TrimStart(' '), paragraph) is { Raw: true } start ? start.End : null;

        /// <summary>Whether <paramref name="line"/> is a line of a raw HTML block here: inside an open one, or opening one.</summary>
        public bool Html(string line) =>
            Fence is null && (html is not null || (Indent(line) <= 3 && Start(line.TrimStart(' '), paragraph) is not null));

        /// <summary>
        /// The end condition of the raw HTML block <paramref name="line"/> is a line of (an open one, or the one it opens), when that block
        /// runs past the line; null when the line is in none or ends it.
        /// </summary>
        public Func<string, bool>? Through(string line)
        {
            var end = Fence is not null ? null
                : html ?? (Indent(line) <= 3 && Start(line.TrimStart(' '), paragraph) is { } start ? start.End : null);
            return end is not null && !end(line) ? end : null;
        }

        /// <summary>The end condition of a type 1 to 5 HTML start at the head of <paramref name="text"/>, or null.</summary>
        public static Func<string, bool>? RawStart(string text) => Start(text, paragraph: true) is { Raw: true } start ? start.End : null;

        public void Next(string line)
        {
            var text = line.TrimStart(' ');
            var indent = line.Length - text.Length;
            if (Fence is not null)
            {
                if (indent <= 3 && Run(text) is { } close && close[0] == Fence[0] && close.Length >= Fence.Length
                    && string.IsNullOrWhiteSpace(text[close.Length..]))
                    Fence = null;
                return;
            }
            if (html is not null)
            {
                if (html(line))
                    html = null;
                paragraph = false;
                return;
            }
            if (string.IsNullOrWhiteSpace(line))
            {
                paragraph = false;
                return;
            }
            if (indent > 3)
                return;
            if (Run(text) is { } open && (open[0] != '`' || text.IndexOf('`', open.Length) < 0))
            {
                Fence = open;
                paragraph = false;
                return;
            }
            if (Start(text, paragraph) is { } start)
            {
                html = start.End(line) ? null : start.End;
                paragraph = false;
                return;
            }
            paragraph = !LeafLine().IsMatch(text);
        }

        private static int Indent(string line) => line.Length - line.TrimStart(' ').Length;

        /// <summary>The run of three or more backticks or tildes <paramref name="text"/> starts with, or null.</summary>
        private static string? Run(string text)
        {
            if (text.Length < 3 || text[0] is not ('`' or '~'))
                return null;
            var run = text.TakeWhile(c => c == text[0]).Count();
            return run < 3 ? null : new string(text[0], run);
        }

        /// <summary>The CommonMark HTML block <paramref name="text"/> (indentation removed) starts, or null.</summary>
        private static (Func<string, bool> End, bool Raw)? Start(string text, bool paragraph)
        {
            if (!text.StartsWith('<'))
                return null;
            if (RawTag().IsMatch(text))
                return (EndsWith("</pre>", "</script>", "</style>", "</textarea>"), true);
            if (text.StartsWith("<!--", StringComparison.Ordinal))
                return (EndsWith("-->"), true);
            if (text.StartsWith("<?", StringComparison.Ordinal))
                return (EndsWith("?>"), true);
            if (text.StartsWith("<![CDATA[", StringComparison.Ordinal))
                return (EndsWith("]]>"), true);
            if (text.Length > 2 && text[1] == '!' && char.IsAsciiLetter(text[2]))
                return (EndsWith(">"), true);
            if (BlockTag().IsMatch(text) || (!paragraph && LoneTag().IsMatch(text) && !RawName().IsMatch(text)))
                return (string.IsNullOrWhiteSpace, false);
            return null;
        }

        private static Func<string, bool> EndsWith(params string[] ends) =>
            line => ends.Any(end => line.Contains(end, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>HTML block type 1.</summary>
    [GeneratedRegex(@"^<(?:pre|script|style|textarea)(?:[ \t>]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RawTag();

    [GeneratedRegex(@"^</?(?:pre|script|style|textarea)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RawName();

    /// <summary>HTML block type 6.</summary>
    [GeneratedRegex(@"^</?(?:address|article|aside|base|basefont|blockquote|body|caption|center|col|colgroup|dd|details|dialog|dir|div|dl|dt|"
        + "fieldset|figcaption|figure|footer|form|frame|frameset|h[1-6]|head|header|hr|html|iframe|legend|li|link|main|menu|menuitem|nav|"
        + @"noframes|ol|optgroup|option|p|param|search|section|summary|table|tbody|td|tfoot|th|thead|title|tr|track|ul)(?:[ \t>]|/>|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BlockTag();

    /// <summary>HTML block type 7: one complete open or closing tag and nothing else on the line.</summary>
    [GeneratedRegex(@"^(?:<[A-Za-z][A-Za-z0-9-]*(?:\s+[A-Za-z_:][A-Za-z0-9_.:-]*(?:\s*=\s*(?:[^\s""'=<>`]+|'[^']*'|""[^""]*""))?)*\s*/?>"
        + @"|</[A-Za-z][A-Za-z0-9-]*\s*>)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex LoneTag();

    /// <summary>A line that is a block of its own, so no paragraph follows it open: an ATX heading or a thematic break.</summary>
    [GeneratedRegex(@"^(?:#{1,6}(?:[ \t]|$)|(?:\*[ \t]*){3,}$|(?:-[ \t]*){3,}$|(?:_[ \t]*){3,}$)", RegexOptions.CultureInvariant)]
    private static partial Regex LeafLine();

    /// <summary>The run's total cost for the line, or null when ShowCost is off (the line then names no figure).</summary>
    public static string? Cost(ReviewWalk walk, ReviewPolicySettings policy)
    {
        var display = ReviewCostDisplay.For(policy);
        return display.ShowsSlots ? ReviewRunUsage.Money(ReviewRunUsage.From(walk).Run.Total, display) : null;
    }
}
