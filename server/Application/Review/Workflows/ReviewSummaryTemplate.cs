using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Review.Execution;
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
    private readonly Fold? _fold;

    private ReviewSummaryTemplate(string text, IReadOnlyList<Match> slots, Match coverage, Fold? fold)
    {
        _text = text;
        _slots = slots;
        _coverage = coverage;
        _fold = fold;
    }

    /// <summary>
    /// CARD-2501: the one <c>&lt;details&gt;</c> block an authored Publish or approval template may fold its coverage slot into. Its opening
    /// line (<see cref="OpenStart"/> to <see cref="InsideStart"/>) is <c>&lt;details&gt;&lt;summary&gt;LINE&lt;/summary&gt;</c>, LINE only authored
    /// text, inline formatting tags and server-written inline slots; its closing line (<see cref="InsideEnd"/> to <see cref="CloseEnd"/>) is
    /// <c>&lt;/details&gt;</c>. <see cref="Probe"/> is the template with both lines blanked, the text the coverage checks read.
    /// </summary>
    private sealed record Fold(int OpenStart, int InsideStart, int InsideEnd, int CloseEnd, string Probe)
    {
        public bool Blanked(int index) => (index >= OpenStart && index < InsideStart) || (index >= InsideEnd && index < CloseEnd);

        public bool Inside(int index) => index >= InsideStart && index < InsideEnd;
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

        if (coverage is null || HasDelimiters(text.AsSpan(position)))
            return false;
        Fold? fold = null;
        if (!InVisibleParagraph(text, coverage.Index, coverage.Value))
        {
            // CARD-2501 (GitHub #278 point 5): a Publish or approval template may fold its coverage slot into one details block whose
            // summary line is server-written; without the block's two lines the slot must stand in visible text as before. A template the
            // old rule accepts never takes this path, so its body is byte for byte what it was.
            fold = kind is ReviewSummaryTemplateKind.Gate ? null : CoverageFold(text, coverage);
            if (fold is null || !InVisibleParagraph(fold.Probe, coverage.Index, coverage.Value))
                return false;
        }

        template = new(text, slots, coverage, fold);
        return true;
    }

    private static Fold? CoverageFold(string text, Match coverage)
    {
        var open = text.LastIndexOf("<details", coverage.Index, StringComparison.OrdinalIgnoreCase);
        if (open < 0 || (open > 0 && text[open - 1] != '\n'))
            return null;
        var insideStart = text.IndexOf('\n', open) + 1;
        if (insideStart <= 0 || insideStart > coverage.Index
            || FoldOpening().Match(text, open, insideStart - 1 - open) is not { Success: true } opening
            || !InlineSummary(opening.Groups["line"].Value))
            return null;
        var close = text.IndexOf("</details", coverage.Index + coverage.Length, StringComparison.OrdinalIgnoreCase);
        if (close < 0 || text[close - 1] != '\n')
            return null;
        var closeEnd = text.IndexOf('\n', close) is var end and >= 0 ? end : text.Length;
        if (!text.AsSpan(close, closeEnd - close).TrimEnd().SequenceEqual("</details>")
            || FoldTag().IsMatch(text.Substring(insideStart, close - insideStart)))
            return null;

        // Both lines must be top-level HTML blocks of one line: not code, not a list item, not run on into the text after them.
        var blocks = Markdown.Parse(text, Pipeline).OfType<HtmlBlock>().ToList();
        if (!blocks.Any(b => b.Span.Start == open && b.Lines.Count == 1) || !blocks.Any(b => b.Span.Start == close && b.Lines.Count == 1))
            return null;

        var probe = new StringBuilder(text);
        for (var i = open; i < insideStart - 1; i++)
            probe[i] = ' ';
        for (var i = close; i < closeEnd; i++)
            probe[i] = ' ';
        return new(open, insideStart, close, closeEnd, probe.ToString());
    }

    /// <summary>The summary line's markup: only inline formatting and links, each closed on the line; no comment, no other element.</summary>
    private static bool InlineSummary(string line)
    {
        var openTags = new Stack<string>();
        var position = 0;
        while ((position = line.IndexOf('<', position)) >= 0)
        {
            var token = HtmlToken().Match(line, position);
            if (!token.Success)
                return false;
            position += token.Length;
            var tag = token.Groups["tag"].Value.ToLowerInvariant();
            if (tag is not ("a" or "b" or "code" or "em" or "i" or "kbd" or "s" or "span" or "strong" or "sub" or "sup")
                || token.Value.EndsWith("/>", StringComparison.Ordinal))
                return false;
            if (!token.Groups["close"].Success)
                openTags.Push(tag);
            else if (!openTags.TryPop(out var opening) || opening != tag)
                return false;
        }
        return openTags.Count == 0;
    }

    /// <summary>
    /// CARD-2501: a section's value inside the coverage fold, made safe for it as CARD-2487's compact shape does: unbalanced details tags
    /// (a model-written <c>&lt;/details&gt;</c>) are made inert, and a fence the value opens and never closes is closed. A server-written
    /// balanced block (the cost details, a finding's folded detail) is kept.
    /// </summary>
    private static string FoldSafe(string value)
    {
        var depth = 0;
        var balanced = true;
        foreach (Match tag in FoldTag().Matches(value))
        {
            if (!tag.Value.EndsWith("details", StringComparison.OrdinalIgnoreCase))
                continue;
            depth += tag.Value.StartsWith("</", StringComparison.Ordinal) ? -1 : 1;
            if (depth < 0)
                balanced = false;
        }
        var safe = balanced && depth == 0 ? value : ReviewCompactSummary.Inert(value);
        return ReviewCompactSummary.UnclosedFence(safe.Split('\n')) is { } fence ? $"{safe}\n{fence}" : safe;
    }

    public bool TryRender(Func<string, string> resolve, int maxBytes, out string body)
    {
        var values = new string[_slots.Count];
        var position = 0;
        var bytes = 0;
        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            var value = resolve(slot.Groups["name"].Value);
            if (_fold is not null && _fold.Inside(slot.Index))
                value = FoldSafe(value);
            bytes += Encoding.UTF8.GetByteCount(_text.AsSpan(position, slot.Index - position)) + Encoding.UTF8.GetByteCount(value);
            if (bytes > maxBytes)
            {
                body = "";
                return false;
            }
            values[i] = value;
            position = slot.Index + slot.Length;
        }

        if (bytes + Encoding.UTF8.GetByteCount(_text.AsSpan(position)) > maxBytes)
        {
            body = "";
            return false;
        }
        body = Assemble(_text, values, out _);

        // Substitutions can complete authored markup, even when values are escaped. The probe puts the coverage slot back; with a fold it
        // reads the template without the fold's two lines (and their summary slots), as the parse did.
        var probeValues = values.Select((value, i) => _slots[i] == _coverage ? _coverage.Value
            : _fold is not null && _fold.Blanked(_slots[i].Index) ? "" : value).ToArray();
        var probe = Assemble(_fold?.Probe ?? _text, probeValues, out var coverageStart);
        if (probe.AsSpan(0, coverageStart).Contains('<') && !InVisibleParagraph(probe, coverageStart, _coverage.Value))
        {
            body = "";
            return false;
        }
        return true;
    }

    private string Assemble(string source, string[] values, out int coverageStart)
    {
        var result = new StringBuilder();
        var position = 0;
        coverageStart = 0;
        for (var i = 0; i < _slots.Count; i++)
        {
            result.Append(source.AsSpan(position, _slots[i].Index - position));
            if (_slots[i] == _coverage)
                coverageStart = result.Length;
            result.Append(values[i]);
            position = _slots[i].Index + _slots[i].Length;
        }
        return result.Append(source.AsSpan(position)).ToString();
    }

    private static bool HasDelimiters(ReadOnlySpan<char> segment) =>
        segment.Contains("{{", StringComparison.Ordinal) || segment.Contains("}}", StringComparison.Ordinal);

    /// <summary>
    /// Slots that may sit inside a line. GitHub #114 adds the server-rendered usage figures, durations and the run link; their
    /// values are numbers, escaped model names or the server-built link, never model-written text.
    /// </summary>
    internal static bool IsInline(string name, ReviewSummaryTemplateKind kind) => IsShared(name) || kind switch
    {
        // GitHub #135: the round's outcome, the gate's kind, team and link are server-written and escaped.
        ReviewSummaryTemplateKind.Gate => name is "run.title" or "run.subject" or "round" or "iteration" or "runLink"
            or "round.outcome" or "gate.kind" or "gate.team" or "gate.link" or "cost.total",
        ReviewSummaryTemplateKind.Approval => name is "run.title" or "run.subject" or "round" or "iteration" or "runLink" or "cost.total",
        _ => name is "run.title" or "run.subject" or "round" or "iteration"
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

    /// <summary>
    /// GitHub #278: the inline slots every kind has, for a summary line or a layout title. Server-written values only: the verdict's
    /// label (<c>APPROVED</c>, <c>BLOCKERS</c>, <c>MAJOR</c>, <c>HUMAN REQUIRED</c>, <c>MINOR</c>, <c>CLEAN</c>) and emoji, the open findings by
    /// severity and the findings this round's fix check closed, the bare run URL (escaped for an attribute) and an HTML link to it, the PR
    /// number and the repo.
    /// </summary>
    internal static bool IsShared(string name) => name is "verdict.label" or "verdict.emoji"
        or "counts.blocker" or "counts.major" or "counts.minor" or "counts.nit" or "counts.open" or "counts.fixed"
        or "run.url" or "run.link" or "pr.number" or "repo";

    /// <summary>
    /// GitHub #278: the placeholders a summary layout's title takes: the inline slots, and <c>human.reasons</c> as its short form (a few words
    /// per reason, empty unless a gate is waiting for a person). In an authored template <c>{{human.reasons}}</c> is the CARD-2501 section
    /// slot instead, one list item per reason.
    /// </summary>
    internal static bool IsTitleSlot(string name, ReviewSummaryTemplateKind kind) => IsInline(name, kind) || name == "human.reasons";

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
        // CARD-2501: the reasons a person must approve, as the needs-human question recorded them this iteration.
        ReviewSummaryTemplateKind.Approval => name is "defaultBody" or "approval.rationale" or "cost.footer" or "costDetails" or "human.reasons",
        _ => IsPublishSection(name, configuration),
    };

    private static bool IsPublishSection(string name, ReviewPublishConfiguration? configuration) => name switch
    {
        "defaultBody" or "findings" or "verification" or "belowBar" or "blastRadius" or "categories" => true,
        // GitHub #114 and #132: multi-line usage breakdowns, and the escalated decision answers (GitHub #104 traces).
        "cost.byStage" or "cost.byModel" or "decisions.escalations" => true,
        // GitHub #201: the reviewer calls to look at, one entry each.
        "reviewers.callouts" => true,
        // GitHub #278: the fix check, the findings still open from earlier rounds, and the ShowCost footer whole or its collapsed block alone.
        "fixCheck" or "stillOpen" or "cost.footer" or "costDetails" => true,
        // CARD-2501: accepted so one template text serves Publish and approval; always empty here (the question runs after Publish).
        "human.reasons" => true,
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

    /// <summary>
    /// GitHub #278: the HTML token at <paramref name="position"/> (a tag, its name lower-cased, or a comment, with an empty name), or null
    /// when the <c>&lt;</c> there starts no well-formed token.
    /// </summary>
    internal static (string Tag, bool Close, int Length)? HtmlTag(string text, int position)
    {
        var token = HtmlToken().Match(text, position);
        return token.Success ? (token.Groups["tag"].Value.ToLowerInvariant(), token.Groups["close"].Success, token.Length) : null;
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

    /// <summary>CARD-2501: the fold's opening line, <c>&lt;details&gt;&lt;summary&gt;LINE&lt;/summary&gt;</c> and nothing else.</summary>
    [GeneratedRegex(@"\G<details><summary>(?<line>.*)</summary>[\t ]*$", RegexOptions.CultureInvariant)]
    private static partial Regex FoldOpening();

    /// <summary>CARD-2501: a details or summary tag, opening or closing, in any case.</summary>
    [GeneratedRegex("</?(?:details|summary)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FoldTag();

    [GeneratedRegex(@"\{\{(?<name>[A-Za-z.]+)\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Slot();
}
