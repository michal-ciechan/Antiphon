using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

internal interface IReviewCSharpUnitSplitter
{
    IReadOnlyList<ReviewUnitSpan> Split(string text, CancellationToken ct);
}

internal sealed record ReviewUnitSpan(string Kind, string Name, int Start, int End);

public sealed record ReviewSelectedUnit(string Id, string Kind, string Name, string Path, int StartLine, int EndLine,
    int Tokens, int Score, bool Anchor);

public sealed record ReviewFindingContext(string CandidateId, string Scorer, IReadOnlyList<ReviewSelectedUnit> Units);

internal sealed record ReviewUnitContext(string Text, ReviewFindingContext Selection);

internal static partial class ReviewVerifyUnits
{
    private sealed record Unit(string Path, string Kind, string Name, int Start, int End, string Source, int[] LineStarts,
        HashSet<string> Identifiers)
    {
        public int LineAt(int offset)
        {
            var index = Array.BinarySearch(LineStarts, offset);
            return index >= 0 ? index + 1 : ~index;
        }

        public int StartLine => LineAt(Start);
        public int EndLine => LineAt(End - 1);
        public string Header => $"[{Path}:{StartLine}-{EndLine} {Kind} {Name}]\n";
    }

    public static async Task<IReadOnlyList<ReviewUnitContext>> BuildAsync(
        ICodeHost host, CodeHostTarget target, CodeHostRange range, IReadOnlyList<FindingCandidate> candidates,
        ReviewContextSelectionSettings settings, IReviewCSharpUnitSplitter csharp, CancellationToken ct)
    {
        if (!host.Capabilities.CanReadFiles)
            return [];

        IReadOnlyList<CodeHostChangedFile> files;
        try
        {
            files = await host.ListChangedFilesAsync(target, range, ct);
        }
        catch (CodeHostException)
        {
            return [];
        }

        var pool = new List<Unit>();
        foreach (var path in files.Where(f => f.Status != CodeHostFileStatus.Deleted).Select(f => f.Path).Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            string? source;
            try
            {
                source = await host.ReadFileAsync(target, range.HeadSha, path, ct);
            }
            catch (CodeHostException)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(source) && !source.Contains('\0'))
                pool.AddRange(Split(path, source.ReplaceLineEndings("\n"), settings.Splitters.MaxUnitTokens * 4, csharp, ct));
        }

        var contexts = new List<ReviewUnitContext>();
        foreach (var finding in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (Rank(finding, pool, settings.Verify.BudgetTokens * 4) is { } context)
                contexts.Add(context);
        }
        return contexts;
    }

    private static IEnumerable<Unit> Split(string path, string text, int maxChars, IReviewCSharpUnitSplitter csharp, CancellationToken ct)
    {
        var lines = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
                lines.Add(i + 1);
        }

        IReadOnlyList<ReviewUnitSpan> spans = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".cs" => csharp.Split(text, ct),
            ".md" => MarkdownSpans(text),
            _ => [],
        };

        var lineStarts = lines.ToArray();
        var previousEnd = 0;
        foreach (var span in spans.Append(new ReviewUnitSpan("", "", text.Length, text.Length)))
        {
            foreach (var gap in Paragraphs(text, previousEnd, span.Start))
            foreach (var unit in Parts(gap))
                yield return unit;

            foreach (var unit in Parts(span))
                yield return unit;
            previousEnd = span.End;
        }

        IEnumerable<Unit> Parts(ReviewUnitSpan span)
        {
            for (var start = span.Start; start < span.End;)
            {
                ct.ThrowIfCancellationRequested();
                var end = start + Math.Min(maxChars, span.End - start);
                if (end < span.End)
                {
                    var newline = text.LastIndexOf('\n', end - 1, end - start);
                    if (newline >= start)
                        end = newline + 1;
                }
                var part = text[start..end];
                if (!string.IsNullOrWhiteSpace(part))
                    yield return new Unit(path, span.Kind, span.Name, start, end, text, lineStarts, Words(part));
                start = end;
            }
        }
    }

    private static ReviewUnitContext? Rank(FindingCandidate finding, IReadOnlyList<Unit> pool, int budget)
    {
        var anchor = pool.Where(unit => unit.Path == finding.File && unit.StartLine <= finding.Line && finding.Line <= unit.EndLine)
            .OrderBy(unit => unit.Kind == "paragraph")
            .ThenBy(unit => unit.End - unit.Start)
            .FirstOrDefault();
        if (anchor is null)
            return null;

        var terms = Words($"{finding.Title}\n{finding.Body}\n{finding.Anchor}");
        var name = MemberName(anchor);
        var type = Owner(anchor);
        int Score(Unit unit) =>
            3 * (unit.Identifiers.Count(terms.Contains) + terms.Count(term => term == MemberName(unit)))
            + (name.Length > 0 && unit.Identifiers.Contains(name) ? 12 : 0)
            + (MemberName(unit).Length > 0 && anchor.Identifiers.Contains(MemberName(unit)) ? 12 : 0)
            + (type.Length > 0 && unit.Path == anchor.Path && Owner(unit) == type ? 6 : 0)
            + (unit.Path == finding.File ? 2 : 0);

        var ranked = pool.Where(unit => unit != anchor)
            .Select(unit => (Unit: unit, Score: Score(unit)))
            .OrderByDescending(entry => entry.Score)
            .ThenBy(entry => entry.Unit.Path, StringComparer.Ordinal)
            .ThenBy(entry => entry.Unit.Start);

        var available = budget - anchor.Header.Length - 2;
        if (available <= 0)
            return null;
        var pinned = anchor;
        if (pinned.End - pinned.Start > available)
        {
            var lineStart = Math.Max(pinned.Start, pinned.LineStarts[finding.Line - 1]);
            var lineEnd = Math.Min(pinned.End, finding.Line < pinned.LineStarts.Length ? pinned.LineStarts[finding.Line] : pinned.End);
            var preceding = Math.Max(0, (available - (lineEnd - lineStart)) / 2);
            var start = Math.Clamp(lineStart - preceding, pinned.Start, pinned.End - available);
            pinned = pinned with { Start = start, End = start + available };
        }

        var selected = new List<ReviewSelectedUnit>();
        var blocks = new List<string>();
        Add(pinned, Score(anchor), true);
        foreach (var (unit, score) in ranked)
        {
            if (unit.Header.Length + unit.End - unit.Start + 2 <= budget)
                Add(unit, score, false);
        }

        return new ReviewUnitContext(string.Join("\n\n", blocks), new(finding.Cid, "heuristic", selected));

        void Add(Unit unit, int score, bool isAnchor)
        {
            var block = unit.Header + unit.Source[unit.Start..unit.End];
            budget -= block.Length + 2;
            blocks.Add(block);
            selected.Add(new($"{unit.Path}:{unit.Start}-{unit.End}", unit.Kind, unit.Name, unit.Path, unit.StartLine, unit.EndLine,
                (block.Length + 3) / 4, score, isAnchor));
        }
    }

    private static string MemberName(Unit unit) => unit.Name[(unit.Name.LastIndexOf('.') + 1)..];

    private static string Owner(Unit unit) => unit.Kind is "member" or "fields" && unit.Name.LastIndexOf('.') is >= 0 and var dot
        ? unit.Name[..dot]
        : unit.Kind == "type" ? unit.Name : "";

    private static HashSet<string> Words(string text) =>
        Identifier().Matches(text).Select(match => match.Value).ToHashSet(StringComparer.Ordinal);

    private static IReadOnlyList<ReviewUnitSpan> MarkdownSpans(string text)
    {
        var headings = Heading().Matches(text);
        return headings.Select((heading, i) => new ReviewUnitSpan("heading", heading.Groups[1].Value.Trim(), heading.Index,
            i + 1 < headings.Count ? headings[i + 1].Index : text.Length)).ToList();
    }

    private static IEnumerable<ReviewUnitSpan> Paragraphs(string text, int start, int end)
    {
        for (var separator = BlankLine().Match(text, start, end - start); separator.Success; separator = separator.NextMatch())
        {
            yield return new("paragraph", "", start, separator.Index);
            start = separator.Index + separator.Length;
        }
        yield return new("paragraph", "", start, end);
    }

    [GeneratedRegex(@"[\p{L}_][\p{L}\p{Nd}_]*")]
    private static partial Regex Identifier();

    [GeneratedRegex(@"(?m)^ {0,3}#{1,6}[ \t]+([^\n]+)")]
    private static partial Regex Heading();

    [GeneratedRegex(@"\n[ \t]*\n")]
    private static partial Regex BlankLine();
}
