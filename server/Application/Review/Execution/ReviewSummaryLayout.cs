using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// GitHub #278 (operator follow-up): <c>Review:Policy:SummaryShape</c> <c>layout</c> posts the review summary, the bot approval and the gate
/// round summary in the shape <c>Review:Policy:SummaryLayout</c> describes, set per layer (instance, org, team, repo) key by key:
/// <list type="bullet">
/// <item>a one-line title from a template of inline placeholders (the same names the summary templates use) and
/// <c>{{#if x}}...{{/if}}</c>, true when <c>x</c> renders non-empty and not <c>0</c>;</item>
/// <item>the sections, in order; a section left out is not posted, and each comment's required block (the findings, the approval's
/// advice, the gate's reasons) must be named;</item>
/// <item>folded (one <c>&lt;details&gt;</c> block under the title, the default) or open (the title as the first line);</item>
/// <item>the cost details and the below-bar findings each in their own folded block, or open;</item>
/// <item>the verdict emoji.</item>
/// </list>
/// The title is checked when the policy is read (startup and every layer), so a layout that cannot render never reaches a run; one that
/// still fails to render falls back to the default body with a warning. docs/features/012-review-engine/summary-layouts.md is the reference.
/// </summary>
internal static partial class ReviewSummaryLayout
{
    public const string Shape = "layout";

    public const int MaxTitleCharacters = 1024;

    /// <summary>The default title of every comment kind.</summary>
    public const string DefaultTitle =
        "{{verdict.emoji}} {{run.link}} · round {{round}} · {{verdict.label}} · {{counts.open}} open{{#if cost.total}} · {{cost.total}}{{/if}}";

    /// <summary>The review summary's sections, in the default body's order.</summary>
    public static readonly IReadOnlyList<string> PublishSections =
        ["humanReasons", "overview", "findings", "belowBar", "factsHeld", "verification", "fixCheck", "stillOpen", "policyPaths", "runLink", "cost"];

    /// <summary>The bot approval's sections, in the default body's order.</summary>
    public static readonly IReadOnlyList<string> ApprovalSections = ["approval", "rationale", "rationaleDetail", "policyPaths", "advice", "cost"];

    /// <summary>The gate round summary's sections, in the default body's order.</summary>
    public static readonly IReadOnlyList<string> GateSections = ["outcome", "humanReasons", "waiting"];

    /// <summary>True when the effective (per-repo, layered) policy asks for the layout shape.</summary>
    public static bool IsOn(ReviewPolicySettings? policy) => ReviewCompactSummary.ParseShape(policy?.SummaryShape) == Shape;

    /// <summary>One comment kind's layout with every default filled in.</summary>
    public sealed record Resolved(bool Collapsed, string Title, IReadOnlyList<string> Sections, bool NestCost, bool NestBelowBar);

    public static IReadOnlyList<string> Known(ReviewSummaryTemplateKind kind) => kind switch
    {
        ReviewSummaryTemplateKind.Approval => ApprovalSections,
        ReviewSummaryTemplateKind.Gate => GateSections,
        _ => PublishSections,
    };

    /// <summary>The block a comment kind's layout must keep: what the comment is for.</summary>
    public static string Required(ReviewSummaryTemplateKind kind) => kind switch
    {
        ReviewSummaryTemplateKind.Approval => "advice",
        ReviewSummaryTemplateKind.Gate => "humanReasons",
        _ => "findings",
    };

    public static Resolved For(ReviewSummaryLayoutSettings? layout, ReviewSummaryTemplateKind kind)
    {
        var own = kind switch
        {
            ReviewSummaryTemplateKind.Approval => layout?.Approval,
            ReviewSummaryTemplateKind.Gate => layout?.Gate,
            _ => null,
        };
        var title = kind == ReviewSummaryTemplateKind.Publish ? layout?.Title : own?.Title;
        var sections = kind == ReviewSummaryTemplateKind.Publish ? layout?.Sections : own?.Sections;
        return new(own?.Collapsed ?? layout?.Collapsed ?? true, string.IsNullOrWhiteSpace(title) ? DefaultTitle : title.Trim(),
            sections is { Count: > 0 } ? sections.Select(s => s.Trim()).ToList() : Known(kind),
            layout?.Nested?.Cost ?? true, layout?.Nested?.BelowBar ?? false);
    }

    /// <summary>
    /// A layout written as YAML or JSON (a bare layout, or one under a <c>summaryLayout</c> key), as a policy layer would hold it. Throws a
    /// <see cref="FormatException"/> naming every problem: unreadable text, an unknown key, or what <see cref="Problems"/> refuses.
    /// </summary>
    public static ReviewSummaryLayoutSettings Parse(string text)
    {
        System.Text.Json.Nodes.JsonNode? tree;
        try
        {
            var yaml = new YamlDotNet.RepresentationModel.YamlStream();
            yaml.Load(new StringReader(text));
            tree = yaml.Documents.Count == 0 ? null : ReviewPolicyLayering.FromYaml(yaml.Documents[0].RootNode);
        }
        catch (YamlDotNet.Core.YamlException ex)
        {
            throw new FormatException($"The layout is not valid YAML or JSON: {ex.Message}");
        }
        if (tree is not System.Text.Json.Nodes.JsonObject root)
            throw new FormatException("The layout must be a mapping (collapsed, title, sections, nested, emoji, approval, gate).");
        if (root.Count == 1 && root.FirstOrDefault().Key is { } key && string.Equals(key, "summaryLayout", StringComparison.OrdinalIgnoreCase))
            root = root[key] as System.Text.Json.Nodes.JsonObject ?? throw new FormatException("summaryLayout must be a mapping.");
        ReviewSummaryLayoutSettings layout;
        try
        {
            layout = System.Text.Json.JsonSerializer.Deserialize<ReviewSummaryLayoutSettings>(root, StrictJson) ?? new();
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new FormatException($"The layout has an unknown key or a value of the wrong type: {ex.Message}");
        }
        // Named by the policy key a layer would set, so the message reads the same as startup's.
        var problems = Problems(ReviewPolicySettings.SectionName, layout).ToList();
        return problems.Count == 0 ? layout : throw new FormatException(string.Join(" ", problems));
    }

    private static readonly System.Text.Json.JsonSerializerOptions StrictJson = new(ReviewPolicyLayering.TreeJson)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>What the policy reader refuses in a layout, each problem naming its key under <paramref name="prefix"/>.</summary>
    public static IEnumerable<string> Problems(string prefix, ReviewSummaryLayoutSettings? layout)
    {
        if (layout is null)
            yield break;
        foreach (var (kind, key, title, sections) in new[]
        {
            (ReviewSummaryTemplateKind.Publish, "", layout.Title, layout.Sections),
            (ReviewSummaryTemplateKind.Approval, ":Approval", layout.Approval?.Title, layout.Approval?.Sections),
            (ReviewSummaryTemplateKind.Gate, ":Gate", layout.Gate?.Title, layout.Gate?.Sections),
        })
        {
            if (title is not null && TitleProblem(title, kind) is { } problem)
                yield return $"{prefix}:SummaryLayout{key}:Title {problem}";
            if (sections is null)
                continue;
            var known = Known(kind);
            foreach (var section in sections.Select(s => s?.Trim() ?? ""))
            {
                if (!known.Contains(section, StringComparer.Ordinal))
                    yield return $"{prefix}:SummaryLayout{key}:Sections '{section}' is not one of {string.Join(", ", known)}.";
            }
            if (sections.Select(s => s?.Trim()).GroupBy(s => s, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } repeated)
                yield return $"{prefix}:SummaryLayout{key}:Sections names '{repeated.Key}' twice.";
            if (sections.Count > 0 && !sections.Any(s => s?.Trim() == Required(kind)))
                yield return $"{prefix}:SummaryLayout{key}:Sections must name {Required(kind)}: a layout cannot drop it.";
        }
        foreach (var (key, value) in new[]
        {
            ("Approved", layout.Emoji?.Approved), ("Blockers", layout.Emoji?.Blockers), ("Major", layout.Emoji?.Major),
            ("HumanRequired", layout.Emoji?.HumanRequired), ("MinorOnly", layout.Emoji?.MinorOnly),
        })
        {
            if (value is not null && !Emoji().IsMatch(value.Trim()))
                yield return $"{prefix}:SummaryLayout:Emoji:{key} '{value}' must be 1-32 characters with no space, markup or backtick (an emoji or a :shortcode:).";
        }
    }

    /// <summary>
    /// Why <paramref name="title"/> cannot be a title for <paramref name="kind"/>, or null: one line of at most
    /// <see cref="MaxTitleCharacters"/>; every placeholder and condition an inline slot of that kind; balanced <c>{{#if}}</c>; no code
    /// fence; and only balanced inline HTML (<c>a</c>, <c>b</c>, <c>i</c>, <c>em</c>, <c>strong</c>, <c>code</c>, <c>span</c>, <c>sub</c>,
    /// <c>sup</c>, <c>kbd</c>, <c>s</c>, <c>del</c>, <c>ins</c>, <c>mark</c>, and <c>br</c>), no comment, so the title cannot hide or swallow the body.
    /// </summary>
    public static string? TitleProblem(string title, ReviewSummaryTemplateKind kind)
    {
        var text = title.Trim();
        if (text.Length == 0)
            return "is empty.";
        if (text.Length > MaxTitleCharacters)
            return $"is longer than {MaxTitleCharacters} characters.";
        if (text.Contains('\n') || text.Contains('\r'))
            return "must be one line.";
        if (text.Contains("```", StringComparison.Ordinal) || text.Contains("~~~", StringComparison.Ordinal))
            return "cannot hold a code fence.";

        var depth = 0;
        var position = 0;
        foreach (Match token in Token().Matches(text))
        {
            if (HasDelimiters(text.AsSpan(position, token.Index - position)))
                return "has a {{ or }} that is not a placeholder.";
            position = token.Index + token.Length;
            if (token.Groups["close"].Success)
            {
                if (--depth < 0)
                    return "has {{/if}} without {{#if}}.";
                continue;
            }
            var name = token.Groups["if"].Success ? token.Groups["if"].Value : token.Groups["name"].Value;
            if (!ReviewSummaryTemplate.IsTitleSlot(name, kind))
                return $"names '{name}', which is not an inline placeholder of the {Label(kind)}.";
            if (token.Groups["if"].Success)
                depth++;
        }
        if (HasDelimiters(text.AsSpan(position)))
            return "has a {{ or }} that is not a placeholder.";
        if (depth != 0)
            return "has {{#if}} without {{/if}}.";
        return InlineHtmlProblem(text);
    }

    /// <summary>The title with its conditions decided and its placeholders filled; one line.</summary>
    public static string RenderTitle(string title, Func<string, string> resolve)
    {
        var text = new StringBuilder();
        var position = 0;
        // Each open {{#if}} and whether its text shows (an outer false hides every inner block).
        var shown = new Stack<bool>();
        var visible = true;
        foreach (Match token in Token().Matches(title))
        {
            if (visible)
                text.Append(title.AsSpan(position, token.Index - position));
            position = token.Index + token.Length;
            if (token.Groups["close"].Success)
            {
                visible = shown.Pop();
                continue;
            }
            if (token.Groups["if"].Success)
            {
                shown.Push(visible);
                visible = visible && Truthy(resolve(token.Groups["if"].Value));
                continue;
            }
            if (visible)
                text.Append(resolve(token.Groups["name"].Value));
        }
        if (visible)
            text.Append(title.AsSpan(position));
        return Whitespace().Replace(text.ToString(), " ").Trim();
    }

    /// <summary>
    /// The posted body: folded, <c>&lt;details&gt;&lt;summary&gt;TITLE&lt;/summary&gt;</c>, the sections separated by blank lines, then
    /// <c>&lt;/details&gt;</c>; open, the title as the first line and the sections under it. Empty sections are left out.
    /// </summary>
    public static string Compose(Resolved layout, string title, IEnumerable<string?> sections, string newline)
    {
        var blocks = sections.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim().ReplaceLineEndings(newline)).ToList();
        var text = new StringBuilder();
        if (layout.Collapsed)
            text.Append("<details><summary>").Append(title).Append("</summary>").Append(newline).Append(newline);
        else
            text.Append(title).Append(newline).Append(newline);
        foreach (var block in blocks)
            text.Append(block).Append(newline).Append(newline);
        if (layout.Collapsed)
            return text.Append("</details>").Append(newline).ToString();
        return text.ToString().TrimEnd() + newline;
    }

    /// <summary>A folded block of its own: <c>&lt;details&gt;&lt;summary&gt;SUMMARY&lt;/summary&gt;</c>, the body, <c>&lt;/details&gt;</c>.</summary>
    public static string Fold(string summary, string body, string newline) =>
        $"<details><summary>{summary}</summary>{newline}{newline}{body.Trim().ReplaceLineEndings(newline)}{newline}{newline}</details>";

    private static bool Truthy(string value) => !string.IsNullOrWhiteSpace(value) && value.Trim() != "0";

    private static string Label(ReviewSummaryTemplateKind kind) => kind switch
    {
        ReviewSummaryTemplateKind.Approval => "approval comment",
        ReviewSummaryTemplateKind.Gate => "gate round summary",
        _ => "review summary",
    };

    private static bool HasDelimiters(ReadOnlySpan<char> segment) =>
        segment.Contains("{{", StringComparison.Ordinal) || segment.Contains("}}", StringComparison.Ordinal);

    private static string? InlineHtmlProblem(string text)
    {
        var open = new Stack<string>();
        var position = 0;
        while ((position = text.IndexOf('<', position)) >= 0)
        {
            var token = ReviewSummaryTemplate.HtmlTag(text, position);
            if (token is null)
                return "has a < that is not an allowed inline tag (write &lt; for a literal <).";
            var (tag, close, length) = token.Value;
            position += length;
            if (tag.Length == 0)
                return "cannot hold an HTML comment.";
            if (tag == "br")
                continue;
            if (tag is not ("a" or "b" or "i" or "em" or "strong" or "code" or "span" or "sub" or "sup" or "kbd" or "s" or "del" or "ins" or "mark"))
                return $"cannot hold <{tag}>: only inline tags (a, b, i, em, strong, code, span, sub, sup, kbd, s, del, ins, mark, br).";
            if (!close)
                open.Push(tag);
            else if (!open.TryPop(out var opening) || opening != tag)
                return $"closes </{tag}> without opening it.";
        }
        return open.Count == 0 ? null : $"leaves <{open.Peek()}> open.";
    }

    [GeneratedRegex(@"\{\{(?:\#if[\x20]+(?<if>[A-Za-z.]+)|(?<close>/if)|(?<name>[A-Za-z.]+))\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^[^\s<>&`]{1,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex Emoji();
}
