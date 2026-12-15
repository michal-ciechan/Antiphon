using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Antiphon.Server.Application.Review.Workflows;

/// <summary>
/// GitHub #135: which body a summary template renders. <see cref="Publish"/> is the round's PR review summary; <see cref="Gate"/>
/// is the round summary posted when a gate opens for a person (<c>gate.*</c> slots); <see cref="Approval"/> is the bot approval
/// body (<c>approval.rationale</c>). Each kind has its own closed slot list and its own coverage slot.
/// </summary>
internal enum ReviewSummaryTemplateKind
{
    Publish,
    Gate,
    Approval,
}

internal sealed partial class ReviewSummaryTemplate
{
    public const int MaxTemplateBytes = 8 * 1024;

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UsePreciseSourceLocation()
        .Build();

    private readonly string _text;
    private readonly IReadOnlyList<Match> _slots;
    private readonly Match _coverage;

    private ReviewSummaryTemplate(string text, IReadOnlyList<Match> slots, Match coverage)
    {
        _text = text;
        _slots = slots;
        _coverage = coverage;
    }

    public static bool TryParse(object? value, ReviewPublishConfiguration? configuration, out ReviewSummaryTemplate? template,
        ReviewSummaryTemplateKind kind = ReviewSummaryTemplateKind.Publish)
    {
        template = null;
        if (value is not string raw)
            return false;
        var text = raw.ReplaceLineEndings("\n");
        if (Encoding.UTF8.GetByteCount(text) > MaxTemplateBytes)
            return false;

        var slots = Slot().Matches(text).ToList();
        var position = 0;
        Match? coverage = null;
        foreach (var slot in slots)
        {
            var name = slot.Groups["name"].Value;
            if (HasDelimiters(text.AsSpan(position, slot.Index - position)))
                return false;
            position = slot.Index + slot.Length;

            if (IsInline(name, kind))
                continue;
            if (!IsSection(name, configuration, kind) || !StandsAlone(text, slot))
                return false;
            if (IsCoverage(name, kind))
            {
                if (coverage is not null)
                    return false;
                coverage = slot;
            }
        }

        if (coverage is null || HasDelimiters(text.AsSpan(position)) || !InVisibleParagraph(text, coverage.Index, coverage.Value))
            return false;

        template = new(text, slots, coverage);
        return true;
    }

    public bool TryRender(Func<string, string> resolve, int maxBytes, out string body)
    {
        var result = new StringBuilder();
        var position = 0;
        var bytes = 0;
        var coverageStart = 0;
        var coverageLength = 0;
        foreach (var slot in _slots)
        {
            var literal = _text.AsSpan(position, slot.Index - position);
            var value = resolve(slot.Groups["name"].Value);
            bytes += Encoding.UTF8.GetByteCount(literal) + Encoding.UTF8.GetByteCount(value);
            if (bytes > maxBytes)
            {
                body = "";
                return false;
            }
            result.Append(literal);
            if (slot == _coverage)
            {
                coverageStart = result.Length;
                coverageLength = value.Length;
            }
            result.Append(value);
            position = slot.Index + slot.Length;
        }

        var tail = _text.AsSpan(position);
        if (bytes + Encoding.UTF8.GetByteCount(tail) > maxBytes)
        {
            body = "";
            return false;
        }
        body = result.Append(tail).ToString();
        var prefix = body.AsSpan(0, coverageStart);
        if (prefix.Contains('<'))
        {
            // Substitutions can complete authored markup, even when values are escaped.
            var probe = string.Concat(prefix, _coverage.Value, body.AsSpan(coverageStart + coverageLength));
            if (!InVisibleParagraph(probe, coverageStart, _coverage.Value))
            {
                body = "";
                return false;
            }
        }
        return true;
    }

    private static bool HasDelimiters(ReadOnlySpan<char> segment) =>
        segment.Contains("{{", StringComparison.Ordinal) || segment.Contains("}}", StringComparison.Ordinal);

    /// <summary>
    /// Slots that may sit inside a line. GitHub #114 adds the server-rendered usage figures, durations and the run link; their
    /// values are numbers, escaped model names or the server-built link, never model-written text.
    /// </summary>
    private static bool IsInline(string name, ReviewSummaryTemplateKind kind) => kind switch
    {
        // GitHub #135: the round's outcome, the gate's kind, team and link are server-written and escaped.
        ReviewSummaryTemplateKind.Gate => name is "run.title" or "run.subject" or "round" or "iteration" or "runLink"
            or "round.outcome" or "gate.kind" or "gate.team" or "gate.link",
        // GitHub #278: the verdict, its emoji, the open count and the bare run URL (escaped for an attribute).
        ReviewSummaryTemplateKind.Approval => name is "run.title" or "run.subject" or "round" or "iteration" or "runLink"
            or "verdict" or "verdict.emoji" or "counts.open" or "runUrl",
        _ => name is "run.title" or "run.subject" or "round" or "iteration"
            // GitHub #278: the round's verdict and emoji, the open findings by severity and the bare run URL (escaped for an attribute).
            or "verdict" or "verdict.emoji" or "counts.blocker" or "counts.major" or "counts.minor" or "counts.nit" or "counts.open" or "runUrl"
            or "cost.total" or "cost.actual" or "cost.estimated" or "cost.round" or "cost.iteration"
            or "tokens.input" or "tokens.output" or "calls" or "models" or "duration.run" or "duration.iteration" or "runLink"
            // GitHub #194: the run's time split into work, model calls, waits (by who was waited on) and the wall clock.
            or "duration.sinceStart" or "duration.work" or "duration.models" or "duration.waited" or "duration.waited.author"
            or "duration.waited.human" or "duration.waited.ci" or "duration.waited.base"
            // GitHub #201: the reviewer calls' counts and their one-line summary (numbers, escaped group and tool names).
            or "reviewers.calls" or "reviewers.turns" or "reviewers.toolCalls" or "reviewers.activity"
            // GitHub #162 follow-up: each reviewer call's prefix hit and first-turn cache read and write (numbers, escaped group names).
            or "reviewers.prefixHits"
            // GitHub #172 follow-up: the latest iteration's context metrics (numbers and the plan's mode).
            or "reviewers.context",
    };

    /// <summary>The slots exactly one of which must stand alone in visible Markdown text: what the body is for.</summary>
    private static bool IsCoverage(string name, ReviewSummaryTemplateKind kind) => kind switch
    {
        ReviewSummaryTemplateKind.Gate => name is "defaultBody" or "gate.reasons",
        ReviewSummaryTemplateKind.Approval => name is "defaultBody",
        _ => name is "defaultBody" or "findings",
    };

    private static bool IsSection(string name, ReviewPublishConfiguration? configuration, ReviewSummaryTemplateKind kind) => kind switch
    {
        ReviewSummaryTemplateKind.Gate => name is "defaultBody" or "gate.reasons",
        ReviewSummaryTemplateKind.Approval => name is "defaultBody" or "approval.rationale" or "cost.footer" or "cost.details",
        _ => IsPublishSection(name, configuration),
    };

    private static bool IsPublishSection(string name, ReviewPublishConfiguration? configuration) => name switch
    {
        "defaultBody" or "findings" or "verification" or "belowBar" or "blastRadius" or "categories" => true,
        // GitHub #114 and #132: multi-line usage breakdowns, and the escalated decision answers (GitHub #104 traces).
        "cost.byStage" or "cost.byModel" or "decisions.escalations" => true,
        // GitHub #201: the reviewer calls to look at, one entry each.
        "reviewers.callouts" => true,
        // GitHub #278: the fix check, the findings carried from earlier rounds, and the ShowCost footer whole or its collapsed block alone.
        "fixCheck" or "carried" or "cost.footer" or "cost.details" => true,
        "categorisation" => configuration?.Categorise is not null,
        "selectedChecks" => configuration?.Select is not null,
        "composedText" => configuration?.Prompt is not null,
        _ => false,
    };

    private static bool StandsAlone(string text, Match slot)
    {
        var first = text.LastIndexOf('\n', slot.Index) + 1;
        var last = text.IndexOf('\n', slot.Index + slot.Length);
        return text.AsSpan(first, (last < 0 ? text.Length : last) - first).Trim().SequenceEqual(slot.Value);
    }

    private static bool InVisibleParagraph(string text, int slotStart, string slot)
    {
        var document = Markdown.Parse(text, Pipeline);
        var topLevelText = document.OfType<ParagraphBlock>().Any(paragraph =>
            paragraph.Inline is { } inlines && inlines.OfType<LiteralInline>().Any(inline =>
                inline.Span.Start <= slotStart && inline.Span.End >= slotStart + slot.Length - 1));
        return topLevelText && (!text.AsSpan(0, slotStart).Contains('<') || OutsideHtmlContainers(document, slot));
    }

    private static bool OutsideHtmlContainers(MarkdownDocument document, string slot)
    {
        // Raw opening and closing tags can render around a sibling Markdown paragraph.
        // Check the emitted tags so escapes, code and image alt text cannot supply closures.
        var html = Markdown.ToHtml(document, Pipeline);
        var slotStart = html.IndexOf(slot, StringComparison.Ordinal);
        if (slotStart < 0 || html.LastIndexOf(slot, StringComparison.Ordinal) != slotStart)
            return false;

        var openTags = new Stack<string>();
        var position = 0;
        while ((position = html.IndexOf('<', position, slotStart - position)) >= 0)
        {
            var token = HtmlToken().Match(html, position);
            if (!token.Success || token.Index + token.Length > slotStart)
                return false;
            position += token.Length;

            var tag = token.Groups["tag"].Value.ToLowerInvariant();
            if (token.Groups["close"].Success)
            {
                if (!openTags.TryPop(out var opening) || opening != tag)
                    return false;
            }
            else if (tag is "a" or "b" or "blockquote" or "code" or "del" or "details" or "div" or "em"
                or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "i" or "ins" or "kbd" or "li"
                or "mark" or "ol" or "p" or "pre" or "s" or "span" or "strong" or "sub" or "summary" or "sup"
                or "table" or "tbody" or "td" or "th" or "thead" or "tr" or "ul")
                openTags.Push(tag);
            else if (tag is not ("" or "br" or "hr" or "img" or "wbr"))
                return false;
        }

        // Require only the paragraph Markdig generated, regardless of authored attributes
        // or which elements the host sanitizer keeps. Unknown or malformed tags fail closed.
        return openTags.Count == 1 && openTags.Peek() == "p";
    }

    [GeneratedRegex(
        """
        \G(?:
            <!-- (?! > | -> ) (?:(?! -- )[\s\S])* -->
          | < (?<close>/) (?<tag>[A-Za-z][A-Za-z0-9]*) [\t\n\f\r\x20]* >
          | < (?<tag>[A-Za-z][A-Za-z0-9]*)
              (?> [\t\n\f\r\x20]+ [A-Za-z_:][A-Za-z0-9_.:-]*
                  (?: [\t\n\f\r\x20]* = [\t\n\f\r\x20]*
                      (?:"[^"]*" | '[^']*' | [^\t\n\f\r\x20"'=<>`]+)
                  )?
              )*
              [\t\n\f\r\x20]* /? >
        )
        """,
        RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlToken();

    [GeneratedRegex(@"\{\{(?<name>[A-Za-z.]+)\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Slot();
}
