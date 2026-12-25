using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #142: one broken convention in one file: the rule, the 1-based line it starts at, a title and the detail.</summary>
public sealed record ReviewConventionViolation(string Rule, int Line, string Title, string Message);

/// <summary>
/// GitHub #142: the deterministic file-conventions step (no model call). Each eligible changed file at the head is compared with the
/// repo's declared text conventions (<c>.gitattributes</c>, <c>.editorconfig</c>, <c>.yamllint</c>, read at the base so a PR
/// cannot relax its own standard) and with its own base version: line endings, final newline, trailing whitespace on added
/// lines and indentation on added lines. A rule no config declares is inferred from the majority of sibling files in the same
/// folder (a bounded number of reads). Resolved line-ending and final-newline rules report violations introduced since the
/// base. Without a resolved rule, the step still reports line-ending flips and removed final newlines. Findings
/// carry check ids <c>file-conventions/&lt;rule&gt;</c>, one per rule anchored in the first affected file. Multi-file findings
/// show up to five examples and store every path in the check detail. They join collate as one more group (like the SARIF
/// step). Runs before <c>simple-change</c>, so a convention finding takes the normal review. GitHub #195: for an edited
/// file, its own dominant style at the base wins over a config value it disagrees with (<see cref="WithFileStyle"/>); each
/// rule has its own switch and Exclude globs, and Exclude globs skip whole files.
/// </summary>
public static class ReviewFileConventions
{
    public const string Step = "FileConventions";
    public const string Group = "file-conventions";
    public const string CheckPrefix = "file-conventions/";

    /// <summary>The checks a finding is filed under: <c>file-conventions/line-endings</c> and so on.</summary>
    public static string CheckId(string rule) => CheckPrefix + rule;

    // ---- evaluation (pure)

    /// <summary>
    /// Newly introduced violations of <paramref name="standard"/> in <paramref name="headText"/> compared with
    /// <paramref name="baseText"/> (null for an added file or a base without readable text). Without a matching rule, report
    /// line-ending flips and final-newline removals from the base. At most one violation per rule.
    /// </summary>
    public static IReadOnlyList<ReviewConventionViolation> Evaluate(string? baseText, string headText, ReviewFileStandard standard)
    {
        if (standard.Binary || headText.Length == 0)
            return [];
        var head = ReviewRawText.Split(headText);
        var before = baseText is null ? null : ReviewRawText.Split(baseText);
        var violations = new List<ReviewConventionViolation>();
        LineEndings(head, before, standard, violations);
        FinalNewline(head, before, standard, violations);

        var added = Added(head, before);
        if (standard.TrimTrailingWhitespace is { Value: true } trim)
        {
            var trailing = added.Where(i => head[i].Text.Length > 0 && head[i].Text[^1] is ' ' or '\t').ToList();
            if (trailing.Count > 0)
                violations.Add(new(ReviewFileConventionsSettings.TrailingWhitespaceRule, trailing[0] + 1, "Trailing whitespace on added lines",
                    $"{Lines(trailing.Count)} added or changed by this PR end with spaces or tabs (first at line {trailing[0] + 1}); " +
                    $"the repository trims trailing whitespace ({trim.Source})."));
        }

        if (standard.IndentStyle is { } indent)
        {
            var wrong = added.Where(i => WrongIndent(head[i].Text, indent.Value)).ToList();
            if (wrong.Count > 0)
            {
                var used = indent.Value == "space" ? "tabs" : "spaces";
                violations.Add(new(ReviewFileConventionsSettings.IndentStyleRule, wrong[0] + 1, $"Indentation uses {used}",
                    $"{Lines(wrong.Count)} added or changed by this PR indent with {used} (first at line {wrong[0] + 1}); " +
                    $"{Whose(indent.FileOwn)} indents with {(indent.Value == "space" ? "spaces" : "tabs")} ({indent.Source})."));
            }
        }

        // GitHub #195: the opt-in indent-size rule (space indentation only).
        if (standard.IndentSize is { } size && standard.IndentStyle?.Value != "tab")
        {
            var wrong = added.Where(i => WrongSize(head[i].Text, size.Value)).ToList();
            if (wrong.Count > 0)
            {
                violations.Add(new(ReviewFileConventionsSettings.IndentSizeRule, wrong[0] + 1, $"Indentation is not a multiple of {size.Value} spaces",
                    $"{Lines(wrong.Count)} added or changed by this PR indent by a number of spaces that is not a multiple of {size.Value} " +
                    $"(first at line {wrong[0] + 1}: {Leading(head[wrong[0]].Text).Length}); {Whose(size.FileOwn)} indents by {size.Value} ({size.Source})."));
            }
        }

        return violations;
    }

    private static string Whose(bool fileOwn) => fileOwn ? "the file" : "the repository";

    private static void LineEndings(IReadOnlyList<ReviewRawLine> head, IReadOnlyList<ReviewRawLine>? before, ReviewFileStandard standard,
        List<ReviewConventionViolation> violations)
    {
        var terminated = head.Count(l => l.Terminator.Length > 0);
        var problems = new List<string>();
        int? line = null;
        var title = "Line endings do not match the repository standard";

        if (standard.EndOfLine is { } eol && ReviewRawText.Terminator(eol.Value) is { } wanted)
        {
            // A terminator kind already present at base stays inherited even when the contents or line count change.
            var baseTerminators = before?.Select(l => l.Terminator).ToHashSet(StringComparer.Ordinal);
            var wrong = head.Select((l, i) => (l, i)).Where(x => x.l.Terminator.Length > 0
                && x.l.Terminator != wanted && baseTerminators?.Contains(x.l.Terminator) != true).ToList();
            if (wrong.Count == 0)
                return;

            problems.Add($"{wrong.Count} of {terminated} lines end with {ReviewRawText.Name(ReviewRawText.Of(wrong[0].l.Terminator))} " +
                $"where {(eol.FileOwn ? "the file's" : "the repository")} standard is {eol.Value.ToUpperInvariant()} ({eol.Source})");
            line = wrong[0].i + 1;
        }

        if (before is not null)
        {
            var baseStyle = ReviewRawText.Style(before);
            var headStyle = ReviewRawText.Style(head);
            if (baseStyle is ReviewLineEndings.Lf or ReviewLineEndings.Crlf or ReviewLineEndings.Cr
                && headStyle is not ReviewLineEndings.None && headStyle != baseStyle)
            {
                var baseTerminator = before.First(l => l.Terminator.Length > 0).Terminator;
                var changed = head.Select((l, i) => (l, i)).Where(x => x.l.Terminator.Length > 0 && x.l.Terminator != baseTerminator).ToList();
                title = $"Line endings changed {ReviewRawText.Name(baseStyle)} -> {ReviewRawText.Name(headStyle)}";
                problems.Insert(0, $"the line endings changed from {ReviewRawText.Name(baseStyle)} to {ReviewRawText.Name(headStyle)}: " +
                    $"{changed.Count} of {terminated} lines now end with {ReviewRawText.Name(ReviewRawText.Of(changed[0].l.Terminator))} " +
                    "(invisible in most diff views)");
                line ??= changed[0].i + 1;
            }
        }

        if (problems.Count > 0)
            violations.Add(new(ReviewFileConventionsSettings.LineEndingsRule, line!.Value, title, Capitalise(string.Join("; ", problems)) + "."));
    }

    private static void FinalNewline(IReadOnlyList<ReviewRawLine> head, IReadOnlyList<ReviewRawLine>? before, ReviewFileStandard standard,
        List<ReviewConventionViolation> violations)
    {
        var ends = head[^1].Terminator.Length > 0;
        bool? baseEnds = before is { Count: > 0 } ? before[^1].Terminator.Length > 0 : null;
        var last = head.Count;
        switch (standard.FinalNewline)
        {
            case { Value: true } rule when !ends && baseEnds is not false:
                violations.Add(new(ReviewFileConventionsSettings.FinalNewlineRule, last, "No newline at end of file",
                    $"The file does not end with a newline; the repository asks for one ({rule.Source})."));
                break;
            case { Value: false } rule when ends && baseEnds is not true:
                violations.Add(new(ReviewFileConventionsSettings.FinalNewlineRule, last, "Newline at end of file",
                    $"The file ends with a newline; the repository asks for none ({rule.Source})."));
                break;
            case null when !ends && baseEnds is true:
                violations.Add(new(ReviewFileConventionsSettings.FinalNewlineRule, last, "Final newline removed",
                    "The file no longer ends with a newline; its base version did."));
                break;
        }
    }

    /// <summary>The 0-based indexes of head lines not in the base (by text, whitespace kept, terminator ignored); every line for an added file.</summary>
    internal static IReadOnlyList<int> Added(IReadOnlyList<ReviewRawLine> head, IReadOnlyList<ReviewRawLine>? before)
    {
        if (before is null)
            return Enumerable.Range(0, head.Count).ToList();
        var remaining = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in before)
            remaining[line.Text] = remaining.GetValueOrDefault(line.Text) + 1;
        var added = new List<int>();
        for (var i = 0; i < head.Count; i++)
        {
            if (remaining.TryGetValue(head[i].Text, out var count) && count > 0)
                remaining[head[i].Text] = count - 1;
            else
                added.Add(i);
        }

        return added;
    }

    private static bool WrongIndent(string text, string style)
    {
        if (text.Trim().Length == 0)
            return false;
        var leading = Leading(text);
        return style == "space" ? leading.Contains('\t') : leading.Length >= 2 && leading[0] == ' ' && !leading.Contains('\t');
    }

    /// <summary>GitHub #195: a line indented with spaces only, by a width that is not a multiple of <paramref name="size"/>.</summary>
    private static bool WrongSize(string text, int size)
    {
        if (text.Trim().Length == 0)
            return false;
        var leading = Leading(text);
        return leading.Length > 0 && !leading.Contains('\t') && leading.Length % size != 0;
    }

    private static string Leading(string text) => text[..(text.Length - text.TrimStart(' ', '\t').Length)];

    private static bool Untrimmed(string text) => text.Length > 0 && text[^1] is ' ' or '\t';

    /// <summary>
    /// The 1-based line to anchor a finding on: <paramref name="line"/> when it has text, else the nearest line before it with
    /// text, else after it; null when every line is blank.
    /// </summary>
    public static int? AnchorLine(IReadOnlyList<ReviewRawLine> lines, int line)
    {
        var index = Math.Clamp(line - 1, 0, Math.Max(0, lines.Count - 1));
        for (var i = index; i >= 0; i--)
        {
            if (lines[i].Text.Trim().Length > 0)
                return i + 1;
        }

        for (var i = index + 1; i < lines.Count; i++)
        {
            if (lines[i].Text.Trim().Length > 0)
                return i + 1;
        }

        return null;
    }

    // ---- inference (pure)

    /// <summary>
    /// <paramref name="declared"/> with each rule no config declares filled from the majority of <paramref name="siblings"/>
    /// (more than half of at least two files that show the property). Only a rule that would report something is inferred:
    /// LF or CRLF, a final newline, trimmed trailing whitespace, and spaces or tabs.
    /// </summary>
    public static ReviewFileStandard Infer(ReviewFileStandard declared, string directory, IReadOnlyList<string> siblings, bool endOfLine = true)
    {
        if (declared.Binary || declared.DeclaresAll || siblings.Count < 2)
            return declared;
        var where = WhereOf(directory);
        var files = siblings.Where(s => s.Length > 0).Select(ReviewRawText.Split).ToList();
        var result = declared;

        if (declared.EndOfLine is null && endOfLine)
        {
            var styles = files.Select(ReviewRawText.Style).Where(s => s is ReviewLineEndings.Lf or ReviewLineEndings.Crlf).ToList();
            if (Majority(styles) is (var style, var styleCount))
                result = result with { EndOfLine = new(style == ReviewLineEndings.Lf ? "lf" : "crlf", Inferred(styleCount, styles.Count, where)) };
        }

        if (declared.FinalNewline is null)
        {
            var ends = files.Where(f => f.Count > 0).Select(f => f[^1].Terminator.Length > 0).ToList();
            if (Majority(ends) is (true, var endCount))
                result = result with { FinalNewline = new(true, Inferred(endCount, ends.Count, where)) };
        }

        if (declared.TrimTrailingWhitespace is null)
        {
            var clean = files.Where(f => f.Count > 0).Select(f => !f.Any(l => l.Text.Length > 0 && l.Text[^1] is ' ' or '\t')).ToList();
            if (Majority(clean) is (true, var cleanCount))
                result = result with { TrimTrailingWhitespace = new(true, Inferred(cleanCount, clean.Count, where)) };
        }

        if (declared.IndentStyle is null)
        {
            var indents = files.Select(IndentOf).OfType<string>().ToList();
            if (Majority(indents) is (var indent, var indentCount))
                result = result with { IndentStyle = new(indent, Inferred(indentCount, indents.Count, where)) };
        }

        return result;

        static string Inferred(int count, int of, string where) => $"inferred from {count} of {of} files in {where}";
    }

    private static string WhereOf(string directory) => directory.Length == 0 ? "the repository root" : directory;

    /// <summary>
    /// GitHub #186: the line ending more than half of at least two stored files at the base use (LF or CRLF; files with no
    /// terminator or mixed endings do not count), cited as stored in <paramref name="where"/>; null with no clear majority.
    /// </summary>
    public static ReviewConventionRule<string>? Stored(IReadOnlyList<ReviewLineEndings> styles, string where)
    {
        var counted = styles.Where(s => s is ReviewLineEndings.Lf or ReviewLineEndings.Crlf).ToList();
        return Majority(counted) is (var style, var count)
            ? new(style == ReviewLineEndings.Lf ? "lf" : "crlf", $"{count} of {counted.Count} files stored at the base in {where} use {ReviewRawText.Name(style)}")
            : null;
    }

    /// <summary>
    /// GitHub #186: <paramref name="standard"/> with the stored files' line ending: it fills an undeclared rule, and replaces
    /// an EditorConfig (working-tree) rule it disagrees with; a .gitattributes or .yamllint rule, or an agreeing one, stays.
    /// </summary>
    public static ReviewFileStandard WithStored(ReviewFileStandard standard, ReviewConventionRule<string>? stored)
    {
        if (stored is null || standard.Binary)
            return standard;
        if (standard.EndOfLine is null)
            return standard with { EndOfLine = stored };
        if (!standard.EndOfLineIsWorkingTree || string.Equals(standard.EndOfLine.Value, stored.Value, StringComparison.OrdinalIgnoreCase))
            return standard;
        return standard with
        {
            EndOfLine = new(stored.Value, $"{stored.Source}; {standard.EndOfLine.Source} describes the working tree"),
            EndOfLineIsWorkingTree = false,
        };
    }

    /// <summary>
    /// GitHub #186: the one repository note when EditorConfig's <c>end_of_line</c> (<paramref name="editorValue"/>, from
    /// <paramref name="editorSource"/>) disagrees with the majority of the stored files sampled across the repository; null
    /// when they agree or show no majority.
    /// </summary>
    public static string? RepositoryNote(string editorValue, string editorSource, IReadOnlyList<ReviewLineEndings> styles, IReadOnlyList<string> extensions)
    {
        var counted = styles.Where(s => s is ReviewLineEndings.Lf or ReviewLineEndings.Crlf).ToList();
        if (Majority(counted) is not (var style, var count) || string.Equals(style == ReviewLineEndings.Lf ? "lf" : "crlf", editorValue, StringComparison.OrdinalIgnoreCase))
            return null;
        var share = count == counted.Count ? $"all {count}" : $"{count} of {counted.Count}";
        var kinds = string.Join(", ", extensions.Order(StringComparer.Ordinal).Select(e => e.Length == 0 ? "no extension" : "*" + e));
        return $"Repository note: EditorConfig says {editorValue.ToUpperInvariant()} ({editorSource}) but {share} stored files sampled at the base ({kinds}) " +
            $"use {ReviewRawText.Name(style)}; git client normalisation (core.autocrlf) is likely, so line endings are checked against the stored files, " +
            "not EditorConfig.";
    }

    /// <summary>The value more than half of <paramref name="items"/> share (at least two items), with its count; null otherwise.</summary>
    private static (T Key, int Count)? Majority<T>(IReadOnlyList<T> items) where T : notnull
    {
        if (items.Count < 2)
            return null;
        var top = items.GroupBy(item => item).Select(g => (g.Key, Count: g.Count())).OrderByDescending(g => g.Count).First();
        return top.Count * 2 > items.Count ? (top.Key, top.Count) : null;
    }

    /// <summary>The indentation most of a file's indented lines use, <c>space</c> or <c>tab</c>; null with no clear majority.</summary>
    private static string? IndentOf(IReadOnlyList<ReviewRawLine> lines)
    {
        var tabs = 0;
        var spaces = 0;
        foreach (var line in lines.Where(l => l.Text.Trim().Length > 0))
        {
            if (line.Text[0] == '\t')
                tabs++;
            else if (line.Text.StartsWith("  ", StringComparison.Ordinal))
                spaces++;
        }

        return tabs + spaces == 0 ? null : tabs * 2 > tabs + spaces ? "tab" : spaces * 2 > tabs + spaces ? "space" : null;
    }

    // ---- the file's own style (pure, GitHub #195)

    /// <summary>
    /// GitHub #195: <paramref name="standard"/> with each rule an edited file's own style at the base (<paramref name="baseText"/>)
    /// disagrees with replaced by that style, when the style is dominant: at least <paramref name="threshold"/> of at least
    /// <paramref name="minLines"/> lines (indented lines for indent style, space-indented lines for indent size, terminated lines
    /// for line endings, non-empty lines for trailing whitespace; the base's last line for the final newline). The replaced
    /// rule's source names the evidence and the value it overrides, and is marked <see cref="ReviewConventionRule{T}.FileOwn"/>.
    /// A rule stays when the head follows it everywhere (the PR converted the file to the config's style), and a rule no
    /// config or inference set is not created, so new files and files with no dominant style keep the config's standard.
    /// <paramref name="endOfLine"/> false leaves line endings alone (LineEndingsSource <c>gitattributes</c> or <c>editorconfig</c>).
    /// </summary>
    public static ReviewFileStandard WithFileStyle(ReviewFileStandard standard, string baseText, string headText, double threshold, int minLines,
        bool endOfLine = true)
    {
        if (standard.Binary)
            return standard;
        var before = ReviewRawText.Split(baseText);
        var head = ReviewRawText.Split(headText);
        if (before.Count == 0 || head.Count == 0)
            return standard;
        var result = standard;

        if (standard.IndentStyle is { } indent && IndentStyleAt(before) is (var style, var styleCount, var indented)
            && Dominant(styleCount, indented) && style != indent.Value && head.Any(l => WrongIndent(l.Text, indent.Value)))
            result = result with { IndentStyle = Own(style, $"{styleCount} of {indented} indented lines at base", indent.Source) };

        if (standard.IndentSize is { } size && result.IndentStyle?.Value != "tab" && IndentSizeAt(before, threshold) is (var width, var widthCount, var spaced)
            && Dominant(widthCount, spaced) && width % size.Value != 0 && head.Any(l => WrongSize(l.Text, size.Value)))
            result = result with { IndentSize = Own(width, $"{widthCount} of {spaced} space-indented lines at base indent by multiples of {width}", size.Source) };

        if (endOfLine && standard.EndOfLine is { } eol && ReviewRawText.Terminator(eol.Value) is { } wanted)
        {
            var terminated = before.Where(l => l.Terminator.Length > 0).ToList();
            var top = terminated.GroupBy(l => l.Terminator, StringComparer.Ordinal).OrderByDescending(g => g.Count()).FirstOrDefault();
            if (top is not null && Dominant(top.Count(), terminated.Count) && top.Key != wanted
                && head.Any(l => l.Terminator.Length > 0 && l.Terminator != wanted))
            {
                var name = ReviewRawText.Name(ReviewRawText.Of(top.Key));
                result = result with
                {
                    EndOfLine = Own(name.ToLowerInvariant(), $"{top.Count()} of {terminated.Count} lines at base end with {name}", eol.Source),
                    EndOfLineIsWorkingTree = false,
                };
            }
        }

        if (standard.FinalNewline is { } final)
        {
            var baseEnds = before[^1].Terminator.Length > 0;
            if (baseEnds != final.Value && (head[^1].Terminator.Length > 0) != final.Value)
                result = result with { FinalNewline = Own(baseEnds, baseEnds ? "the base ends with a newline" : "the base does not end with a newline", final.Source) };
        }

        if (standard.TrimTrailingWhitespace is { Value: true } trim)
        {
            var nonEmpty = before.Count(l => l.Text.Length > 0);
            var untrimmed = before.Count(l => Untrimmed(l.Text));
            if (Dominant(untrimmed, nonEmpty) && head.Any(l => Untrimmed(l.Text)))
                result = result with { TrimTrailingWhitespace = Own(false, $"{untrimmed} of {nonEmpty} non-empty lines at base end with spaces or tabs", trim.Source) };
        }

        return result;

        bool Dominant(int count, int of) => of >= minLines && of > 0 && (double)count / of >= threshold - 1e-9;

        static ReviewConventionRule<T> Own<T>(T value, string evidence, string overrides) =>
            new(value, $"file's own style, {evidence}; overrides {overrides}") { FileOwn = true };
    }

    /// <summary>GitHub #195: each rule of <paramref name="standard"/> that is the file's own style, with its value and source, for the node summary.</summary>
    public static IEnumerable<(string Rule, string Text)> FileOwnRules(ReviewFileStandard standard)
    {
        if (standard.EndOfLine is { FileOwn: true } eol)
            yield return (ReviewFileConventionsSettings.LineEndingsRule, $"{eol.Value.ToUpperInvariant()} ({eol.Source})");
        if (standard.FinalNewline is { FileOwn: true } final)
            yield return (ReviewFileConventionsSettings.FinalNewlineRule, $"{(final.Value ? "a final newline" : "no final newline")} ({final.Source})");
        if (standard.TrimTrailingWhitespace is { FileOwn: true } trim)
            yield return (ReviewFileConventionsSettings.TrailingWhitespaceRule, $"not trimmed ({trim.Source})");
        if (standard.IndentStyle is { FileOwn: true } indent)
            yield return (ReviewFileConventionsSettings.IndentStyleRule, $"{(indent.Value == "tab" ? "tabs" : "spaces")} ({indent.Source})");
        if (standard.IndentSize is { FileOwn: true } size)
            yield return (ReviewFileConventionsSettings.IndentSizeRule, $"{size.Value} spaces ({size.Source})");
    }

    /// <summary>
    /// GitHub #195: the indentation most of a file's indented lines use (<c>tab</c> when the indentation starts with a tab,
    /// <c>space</c> for two or more spaces and no tab), its count, and the indented lines (spaces then a tab count as neither).
    /// </summary>
    private static (string Style, int Count, int Of)? IndentStyleAt(IReadOnlyList<ReviewRawLine> lines)
    {
        int tabs = 0, spaces = 0, of = 0;
        foreach (var line in lines.Where(l => l.Text.Trim().Length > 0))
        {
            var leading = Leading(line.Text);
            if (leading.Length == 0 || leading == " ")
                continue;
            of++;
            if (leading[0] == '\t')
                tabs++;
            else if (!leading.Contains('\t'))
                spaces++;
        }

        return of == 0 ? null : tabs >= spaces ? ("tab", tabs, of) : ("space", spaces, of);
    }

    /// <summary>
    /// GitHub #195: the widest indentation step (8, 4, 3 or 2 spaces, used at least once as a whole level) that at least
    /// <paramref name="threshold"/> of a file's space-indented lines are a multiple of, its count and the space-indented lines.
    /// </summary>
    private static (int Width, int Count, int Of)? IndentSizeAt(IReadOnlyList<ReviewRawLine> lines, double threshold)
    {
        var widths = lines.Where(l => l.Text.Trim().Length > 0).Select(l => Leading(l.Text)).Where(w => w.Length > 0 && !w.Contains('\t'))
            .Select(w => w.Length).ToList();
        if (widths.Count == 0)
            return null;
        foreach (var width in (int[])[8, 4, 3, 2])
        {
            var count = widths.Count(w => w % width == 0);
            if (widths.Contains(width) && (double)count / widths.Count >= threshold - 1e-9)
                return (width, count, widths.Count);
        }

        return null;
    }

    // ---- the step

    /// <summary>
    /// The FileConventions step: checks eligible changed files (up to <c>MaxFiles</c>) and returns its findings as a
    /// <see cref="ReviewerOutput"/>, which collate joins and simple-change reads.
    /// </summary>
    public static async Task<NodeResult> CheckAsync(ReviewWalk walk, Workflows.WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var settings = walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy.FileConventions ?? new ReviewFileConventionsSettings();
        if (!settings.Enabled)
            return NodeResult.Ok(null, "Off (Review:Policy:FileConventions:Enabled is false)", Empty("off"));
        // Like simple-change, the step reads files whatever the host advertises; a read it refuses counts as absent, except a
        // changed file's base, which leaves that file unverified (CARD-2308).

        var range = walk.WholeRange;
        var changed = (await walk.Host.ListChangedFilesAsync(walk.Binding.Target, range, ct))
            .Where(f => f.Status != CodeHostFileStatus.Deleted).OrderBy(f => f.Path, StringComparer.Ordinal);
        var lineEndings = settings.LineEndingsSourceName();
        var classifier = walk.Services.GetService<ReviewFileClassifier>() ?? ReviewFileClassifier.Default;
        var reader = new ConventionReader(walk.Host, walk.Binding.Target, range.BaseSha, classifier, settings, lineEndings);
        var groups = new OrderedDictionary<string, RuleHits>(StringComparer.Ordinal);
        var checkedFiles = 0;
        var skipped = 0;
        var excluded = new SortedSet<string>(StringComparer.Ordinal);
        var excludedFiles = 0;
        var automatic = 0;
        var overflow = 0;
        var overflowPaths = new List<string>();
        var fileOwn = new List<string>();
        var unverified = new List<string>();
        foreach (var file in changed)
        {
            ct.ThrowIfCancellationRequested();
            var admission = await reader.AdmissionAsync(file.Path, ct);
            if (admission.ExcludedBy is { } glob)
            {
                excludedFiles++;
                excluded.Add(glob);
                continue;
            }
            if (admission.Attributes is not { } attributes)
            {
                automatic++;
                continue;
            }

            // Skips spend a slot. Only path and root attribute decisions are needed beyond the cap.
            if (checkedFiles + skipped >= settings.MaxFiles)
            {
                overflow++;
                if (overflowPaths.Count < ReviewDiffCoverage.MaxListed)
                    overflowPaths.Add(file.Path);
                continue;
            }

            // CARD-2308: a file the base configs declare binary is skipped before any read of it.
            var declared = await reader.DeclaredAsync(file.Path, attributes, ct);
            if (declared.Binary)
            {
                skipped++;
                continue;
            }

            // CARD-2308: the head and base are read bounded by MaxFileChars at the host, never whole.
            var head = (await reader.ReadChangedAsync(range.HeadSha, file.Path, settings.MaxFileChars, ct)).Text;
            if (!IsReviewableText(head, settings.MaxFileChars))
            {
                skipped++;
                continue;
            }

            string? baseline = null;
            if (file.Status is CodeHostFileStatus.Modified or CodeHostFileStatus.Renamed or CodeHostFileStatus.Copied)
            {
                var basePath = file.PreviousPath ?? file.Path;
                var before = await reader.ReadChangedAsync(range.BaseSha, basePath, settings.MaxFileChars, ct);
                // CARD-2308: an unreadable base is not an added file: the head-only checks still run, and the file is unverified.
                if (before.Unreadable is { } why)
                    unverified.Add($"File conventions: {file.Path} is unverified: its base version{(basePath == file.Path ? "" : $" ({basePath})")} " +
                        $"could not be read ({why}), so line-ending flips and a removed final newline were not checked against it.");
                else if (IsReviewableText(before.Text, settings.MaxFileChars))
                    baseline = before.Text;
            }

            var standard = await reader.StandardAsync(file.Path, declared, ct);
            checkedFiles++;
            if (!settings.RuleOn(ReviewFileConventionsSettings.IndentSizeRule))
                standard = standard with { IndentSize = null };

            // GitHub #195: an edited file's own dominant style at the base wins over a config value it disagrees with.
            if (settings.PreferExistingFileStyle && baseline is not null)
            {
                standard = WithFileStyle(standard, baseline, head, settings.FileStyleThreshold, settings.FileStyleMinLines,
                    endOfLine: lineEndings is ReviewFileConventionsSettings.AutoLineEndings or ReviewFileConventionsSettings.BlobsLineEndings);
                fileOwn.AddRange(FileOwnRules(standard).Where(r => Applies(settings, r.Rule, file.Path)).Select(r => $"{file.Path} {r.Rule}: {r.Text}"));
            }

            var lines = ReviewRawText.Split(head);
            foreach (var violation in Evaluate(baseline, head, standard))
            {
                // GitHub #186: LineEndingsSource off turns off the line-endings rule alone, flips included.
                if (lineEndings == ReviewFileConventionsSettings.OffLineEndings && violation.Rule == ReviewFileConventionsSettings.LineEndingsRule)
                    continue;
                // GitHub #195: Rules:<rule>:Enabled false, or one of its Exclude globs, turns that rule alone off.
                if (!Applies(settings, violation.Rule, file.Path))
                    continue;
                if (AnchorLine(lines, violation.Line) is not { } line)
                    continue;
                if (!groups.TryGetValue(violation.Rule, out var hits))
                    groups[violation.Rule] = hits = new RuleHits(lines[line - 1].Text.Trim(), line);
                hits.Add(file.Path, violation);
            }
        }

        var findings = new List<AbfFinding>();
        var checks = new List<AbfCheckStatus>();
        foreach (var hits in groups.Values)
        {
            var finding = hits.Finding($"C{findings.Count + 1}", settings.SeverityFor(hits.Rule));
            findings.Add(finding);
            var detail = hits.Paths.Count > 1 ? JsonSerializer.Serialize(hits.Paths) : null;
            checks.Add(new AbfCheckStatus(finding.Check, "ran", detail, [finding.Id], 0));
        }
        var affectedFiles = groups.Values.SelectMany(g => g.Paths).Distinct(StringComparer.Ordinal).Count();
        // CARD-2308: a file whose base could not be read is never part of a clean "No file-convention findings" claim.
        var summary = findings.Count > 0
            ? $"{findings.Count} file-convention findings in {affectedFiles} of {checkedFiles} files: "
                + string.Join(", ", groups.Values.Select(g => $"{g.Paths.Count} {g.Rule}"))
                + (unverified.Count > 0 ? $"; {unverified.Count} unverified against their base (unreadable)" : "")
            : unverified.Count > 0
                ? $"{unverified.Count} of {checkedFiles} files unverified against their base (unreadable); the checks that ran found nothing"
                : $"No file-convention findings in {checkedFiles} files";
        if (skipped > 0)
            summary += $"; {skipped} skipped (unreadable, binary or over {settings.MaxFileChars} characters)";
        if (excludedFiles > 0)
            summary += $"; {excludedFiles} excluded by Exclude ({string.Join(", ", excluded)})";
        if (automatic > 0)
            summary += $"; {automatic} snapshot/generated excluded";
        if (overflow > 0)
            summary += $"; {overflow} over the cap of {settings.MaxFiles} files not checked";
        if (reader.Declared.Count > 0)
            summary += "\nDeclared by: " + string.Join(", ", reader.Declared.Order(StringComparer.Ordinal));
        if (lineEndings != ReviewFileConventionsSettings.AutoLineEndings)
            summary += $"\nLine endings from: {lineEndings} (Review:Policy:FileConventions:LineEndingsSource)";
        var off = ReviewFileConventionsSettings.RuleNames.Where(r => r != ReviewFileConventionsSettings.IndentSizeRule && !settings.RuleOn(r)).ToList();
        if (off.Count > 0)
            summary += $"\nRules off: {string.Join(", ", off)} (Review:Policy:FileConventions:Rules)";
        if (fileOwn.Count > 0)
            summary += "\nFile's own style over the config (PreferExistingFileStyle): " + string.Join("; ", fileOwn.Take(MaxFileOwnInSummary))
                + (fileOwn.Count > MaxFileOwnInSummary ? $"; and {fileOwn.Count - MaxFileOwnInSummary} more" : "");

        // GitHub #186: an EditorConfig end_of_line the stored files disagree with is one repository note on the step (the
        // executor adds walk warnings to the step summary), never a finding per file.
        var notes = (await reader.RepositoryNotesAsync(ct)).Concat(unverified).ToList();
        walk.Warnings.AddRange(notes.Where(n => !walk.Warnings.Contains(n)).ToList());
        // GitHub #295: the files over the cap are reported in the run's diff coverage.
        return NodeResult.Ok(null, summary, new ReviewerOutput(findings, checks, summary, notes)
        {
            NotChecked = overflow > 0 ? new ReviewNotChecked(overflow, settings.MaxFiles, overflowPaths) : null,
        });

        static ReviewerOutput Empty(string why) => new([], [], why, []);
    }

    private const int MaxFileOwnInSummary = 10;

    private sealed class RuleHits(string anchor, int line)
    {
        private const int MaxExamples = 5;
        private const int MaxFieldChars = 512;
        private readonly List<ReviewConventionViolation> _examples = [];
        public List<string> Paths { get; } = [];
        public string Rule => _examples[0].Rule;

        public void Add(string path, ReviewConventionViolation violation)
        {
            // The whole-range walk is ordinal, so a repeated path can only be the last one.
            if (Paths.Count > 0 && Paths[^1] == path)
                return;
            Paths.Add(path);
            if (_examples.Count < MaxExamples)
                _examples.Add(violation);
        }

        public AbfFinding Finding(string id, string severity)
        {
            var first = _examples[0];
            var title = Paths.Count == 1 ? first.Title : Rule switch
            {
                ReviewFileConventionsSettings.LineEndingsRule => "Line endings",
                ReviewFileConventionsSettings.FinalNewlineRule => "Final newline",
                ReviewFileConventionsSettings.TrailingWhitespaceRule => "Trailing whitespace",
                ReviewFileConventionsSettings.IndentStyleRule => "Indentation style",
                ReviewFileConventionsSettings.IndentSizeRule => "Indent width",
                _ => Rule,
            };
            return new AbfFinding(id, CheckId(Rule), severity, 1.0, Paths[0], anchor,
                Paths.Count == 1 ? first.Message : Body(), title, [Group], new AbfLineRange(line, line), null, line);
        }

        private string Body()
        {
            var clipped = false;
            var body = new StringBuilder($"{Paths.Count} files affected.\n");
            for (var i = 0; i < _examples.Count; i++)
            {
                var example = _examples[i];
                body.Append($"\n- `{Display(Paths[i])}`:{example.Line} — `{Display(example.Message)}`");
            }
            var remaining = Paths.Count - _examples.Count;
            if (remaining > 0)
                body.Append(remaining == 1 ? "\n\n1 more file." : $"\n\n{remaining} more files.");
            if (remaining > 0 || clipped)
                body.Append("\n\nSee the conventions node's check detail for the full file list.");
            return body.ToString();

            string Display(string value)
            {
                var escaped = value.ReplaceLineEndings("\\n").Replace("`", "\\u0060");
                if (escaped.Length <= MaxFieldChars)
                    return escaped;
                clipped = true;
                var end = MaxFieldChars - 1;
                if (char.IsHighSurrogate(escaped[end - 1]))
                    end--;
                return escaped[..end] + "…";
            }
        }
    }

    private static bool IsReviewableText([NotNullWhen(true)] string? text, int maxFileChars) =>
        text is not null && text.Length <= maxFileChars && !text.Contains('\0');

    /// <summary>GitHub #195: whether <paramref name="rule"/> checks <paramref name="path"/>: it is on and none of its <c>Exclude</c> globs match.</summary>
    private static bool Applies(ReviewFileConventionsSettings settings, string rule, string path) =>
        settings.RuleOn(rule) && Matching(settings.RuleExclude(rule), path) is null;

    /// <summary>GitHub #195: the first of <paramref name="globs"/> (EditorConfig syntax, against the repository path) that matches <paramref name="path"/>.</summary>
    private static string? Matching(IEnumerable<string>? globs, string path) =>
        globs?.FirstOrDefault(g => !string.IsNullOrWhiteSpace(g) && ReviewFileConventionSources.GlobMatches(g, path, braces: true));

    private static string Lines(int count) => count == 1 ? "1 line" : $"{count} lines";

    private static string Capitalise(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    // A null match excludes the path. Explicit Exclude wins the summary count even on a snapshot.
    private readonly record struct Admission(string? ExcludedBy, ReviewFileConventionSources.GitAttributesMatch? Attributes);

    /// <summary>
    /// Reads files for the step through the code host, once each: the config files at the base, the changed files (bounded
    /// at the host, CARD-2308), the sibling samples for inference, and (GitHub #186) a sample of stored files per extension
    /// across the repository. A read the host refuses counts as absent; for a changed file the reason is kept.
    /// </summary>
    private sealed class ConventionReader(ICodeHost host, CodeHostTarget target, string baseSha, ReviewFileClassifier classifier,
        ReviewFileConventionsSettings settings, string lineEndings)
    {
        private const int MaxDepth = 16;
        private const int MaxSampleChars = 1_000_000;
        private static readonly string[] SnapshotGlobs =
        [
            "**/golden/**", "**/Golden/**", "*.golden", "*.golden.*",
            "**/snapshots/**", "**/Snapshots/**", "**/contract-snapshots/**", "**/ContractSnapshots/**", "*.snapshot", "*.snapshot.*",
        ];
        private readonly Dictionary<string, Admission> _admissions = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Sha, string Path), string?> _files = new();
        private readonly Dictionary<string, string?> _samples = new(StringComparer.Ordinal);
        private readonly Dictionary<string, IReadOnlyList<string>> _siblings = new(StringComparer.Ordinal);
        private readonly Dictionary<string, IReadOnlyDictionary<string, ReviewLineEndings>> _repository = new(StringComparer.OrdinalIgnoreCase);
        private readonly SortedDictionary<string, (string Value, SortedSet<string> Extensions)> _workingTreeRules = new(StringComparer.Ordinal);
        private IReadOnlyList<string>? _allFiles;
        private IReadOnlyList<ReviewGitAttributesLine>? _attributes;
        private ReviewYamlLint? _yamlLint;
        private bool _yamlLintRead;

        /// <summary>The config files that declared anything, for the summary.</summary>
        public HashSet<string> Declared { get; } = new(StringComparer.Ordinal);

        public async Task<string?> ReadAsync(string sha, string path, CancellationToken ct)
        {
            if (_files.TryGetValue((sha, path), out var cached))
                return cached;
            string? text;
            try
            {
                text = await host.ReadFileAsync(target, sha, path, ct);
            }
            catch (CodeHostException)
            {
                text = null;
            }

            _files[(sha, path)] = text;
            return text;
        }

        /// <summary>
        /// CARD-2308: a changed file read bounded at the host: its text, or no text (missing, or over <paramref name="maxChars"/>),
        /// with why it could not be read when it is missing or the host refused it (an over-cap file is readable, just too large).
        /// </summary>
        public async Task<(string? Text, string? Unreadable)> ReadChangedAsync(string sha, string path, int maxChars, CancellationToken ct)
        {
            try
            {
                var read = await host.ReadBoundedFileAsync(target, sha, path, maxChars, ct);
                return (read.Text, read is { Text: null, TooLarge: false } ? "not found at the base" : null);
            }
            catch (CodeHostException ex)
            {
                return (null, ex.Message);
            }
        }

        /// <summary>
        /// CARD-2308: a stored file at the base sampled for line endings or inference, read once and bounded at the host by
        /// <see cref="MaxSampleChars"/>: its text, or null when it is missing, refused, over the cap or has a NUL character.
        /// </summary>
        private async Task<string?> ReadSampleAsync(string path, CancellationToken ct)
        {
            if (_samples.TryGetValue(path, out var cached))
                return cached;
            if ((await AdmissionAsync(path, ct)).Attributes is not { Binary: false })
                return _samples[path] = null;
            var text = (await ReadChangedAsync(baseSha, path, MaxSampleChars, ct)).Text;
            return _samples[path] = text is not null && !text.Contains('\0') ? text : null;
        }

        public async ValueTask<Admission> AdmissionAsync(string path, CancellationToken ct)
        {
            if (_admissions.TryGetValue(path, out var cached))
                return cached;
            if (Matching(settings.Exclude, path) is { } glob)
                return _admissions[path] = new(glob, null);
            if (classifier.Classify(path) is ReviewFileClass.Snapshot or ReviewFileClass.Generated
                || Matching(SnapshotGlobs, path) is not null)
                return _admissions[path] = default;

            if (_attributes is null)
            {
                if (await ReadAsync(baseSha, ".gitattributes", ct) is { } text)
                {
                    _attributes = ReviewFileConventionSources.ParseGitAttributes(text);
                    Declared.Add(".gitattributes");
                }
                else
                    _attributes = [];
            }
            var match = ReviewFileConventionSources.MatchGitAttributes(_attributes, path);
            return _admissions[path] = match.Generated ? default : new(null, match);
        }

        /// <summary>The rules the config files at the base declare for <paramref name="path"/>, binary included (no inference, no reads of the file).</summary>
        public async Task<ReviewFileStandard> DeclaredAsync(string path, ReviewFileConventionSources.GitAttributesMatch attributes, CancellationToken ct)
        {
            if (!_yamlLintRead)
            {
                _yamlLintRead = true;
                foreach (var name in ReviewFileConventionSources.YamlLintFiles)
                {
                    if (await ReadAsync(baseSha, name, ct) is not { } text)
                        continue;
                    _yamlLint = ReviewFileConventionSources.ParseYamlLint(text, name);
                    if (_yamlLint is not null)
                        Declared.Add(name);
                    break;
                }
            }

            var directory = DirectoryOf(path);
            var configs = new List<ReviewEditorConfig>();
            foreach (var folder in Ancestors(directory))
            {
                var file = folder.Length == 0 ? ".editorconfig" : folder + "/.editorconfig";
                if (await ReadAsync(baseSha, file, ct) is not { } text)
                    continue;
                configs.Add(ReviewFileConventionSources.ParseEditorConfig(text, folder));
                Declared.Add(file);
            }

            return ReviewFileConventionSources.ResolveMatched(path, attributes, configs, _yamlLint, lineEndings);
        }

        /// <summary><paramref name="declared"/> (from <see cref="DeclaredAsync"/>) with the stored files' line ending and the inferred rules.</summary>
        public async Task<ReviewFileStandard> StandardAsync(string path, ReviewFileStandard declared, CancellationToken ct)
        {
            if (declared.Binary)
                return declared;
            var directory = DirectoryOf(path);

            // GitHub #186: EditorConfig describes the working tree; the stored files at the base decide what git keeps.
            if (lineEndings is ReviewFileConventionsSettings.AutoLineEndings or ReviewFileConventionsSettings.BlobsLineEndings
                && (declared.EndOfLine is null || declared.EndOfLineIsWorkingTree))
            {
                if (declared is { EndOfLineIsWorkingTree: true, EndOfLine: { } editor })
                {
                    if (!_workingTreeRules.TryGetValue(editor.Source, out var rule))
                        _workingTreeRules[editor.Source] = rule = (editor.Value, new SortedSet<string>(StringComparer.OrdinalIgnoreCase));
                    rule.Extensions.Add(Path.GetExtension(path));
                }

                declared = ReviewFileConventions.WithStored(declared, await StoredAsync(directory, path, ct));
            }

            if (declared.DeclaresAll || settings.InferenceSamples <= 0)
                return declared;
            return ReviewFileConventions.Infer(declared, directory, await SiblingsAsync(directory, path, ct),
                endOfLine: lineEndings is not (ReviewFileConventionsSettings.GitAttributesLineEndings or ReviewFileConventionsSettings.OffLineEndings));
        }

        /// <summary>
        /// GitHub #186: the line ending the stored files at the base use: the majority of the folder's sampled siblings, else
        /// of the repository sample with the same extension (never <paramref name="path"/> itself); null with no majority.
        /// </summary>
        private async Task<ReviewConventionRule<string>?> StoredAsync(string directory, string path, CancellationToken ct)
        {
            if (settings.InferenceSamples > 0)
            {
                var siblings = await SiblingsAsync(directory, path, ct);
                var folder = siblings.Select(text => ReviewRawText.Style(ReviewRawText.Split(text))).ToList();
                if (ReviewFileConventions.Stored(folder, WhereOf(directory)) is { } stored)
                    return stored;
            }

            var extension = Path.GetExtension(path);
            var repository = await RepositoryStylesAsync(extension, ct);
            return ReviewFileConventions.Stored(repository.Where(r => r.Key != path).Select(r => r.Value).ToList(),
                $"the repository ({(extension.Length == 0 ? "files with no extension" : "*" + extension + " files")})");
        }

        /// <summary>
        /// GitHub #186: the line-ending style of up to <c>repositorySamples</c> files at the base with <paramref name="extension"/>,
        /// spread evenly over the repository in path order (dot files, unreadable and binary files left out).
        /// </summary>
        private async Task<IReadOnlyDictionary<string, ReviewLineEndings>> RepositoryStylesAsync(string extension, CancellationToken ct)
        {
            if (_repository.TryGetValue(extension, out var cached))
                return cached;
            var styles = new Dictionary<string, ReviewLineEndings>(StringComparer.Ordinal);
            _repository[extension] = styles;
            var repositorySamples = settings.RepositorySamples;
            if (repositorySamples <= 0)
                return styles;
            if (_allFiles is null)
            {
                try
                {
                    _allFiles = await host.ListFilesAsync(target, baseSha, "", ct);
                }
                catch (CodeHostException)
                {
                    _allFiles = [];
                }
            }

            var candidates = _allFiles.Where(p => !Path.GetFileName(p).StartsWith('.')
                && string.Equals(Path.GetExtension(p), extension, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var picked = candidates.Count <= repositorySamples ? candidates
                : Enumerable.Range(0, repositorySamples).Select(i => candidates[(int)((long)i * candidates.Count / repositorySamples)]).ToList();
            foreach (var file in picked)
            {
                if (await ReadSampleAsync(file, ct) is { } text)
                    styles[file] = ReviewRawText.Style(ReviewRawText.Split(text));
            }

            return styles;
        }

        /// <summary>GitHub #186: one note per EditorConfig <c>end_of_line</c> line the repository's stored files disagree with.</summary>
        public async Task<IReadOnlyList<string>> RepositoryNotesAsync(CancellationToken ct)
        {
            var notes = new List<string>();
            foreach (var (source, (value, extensions)) in _workingTreeRules)
            {
                var styles = new List<ReviewLineEndings>();
                foreach (var extension in extensions)
                    styles.AddRange((await RepositoryStylesAsync(extension, ct)).Values);
                if (ReviewFileConventions.RepositoryNote(value, source, styles, extensions.ToList()) is { } note)
                    notes.Add(note);
            }

            return notes;
        }

        /// <summary>Up to <c>samples</c> files at the base in <paramref name="directory"/> itself, same extension first, never <paramref name="path"/>.</summary>
        private async Task<IReadOnlyList<string>> SiblingsAsync(string directory, string path, CancellationToken ct)
        {
            if (!_siblings.TryGetValue(directory, out var names))
            {
                try
                {
                    names = (await host.ListFilesAsync(target, baseSha, directory, ct))
                        .Where(p => DirectoryOf(p) == directory).Order(StringComparer.Ordinal).ToList();
                }
                catch (CodeHostException)
                {
                    names = [];
                }

                _siblings[directory] = names;
            }

            var extension = Path.GetExtension(path);
            var texts = new List<string>();
            foreach (var sibling in names.Where(n => n != path && !Path.GetFileName(n).StartsWith('.'))
                         .OrderBy(n => string.Equals(Path.GetExtension(n), extension, StringComparison.OrdinalIgnoreCase) ? 0 : 1))
            {
                if (texts.Count >= settings.InferenceSamples)
                    break;
                if (await ReadSampleAsync(sibling, ct) is { } text)
                    texts.Add(text);
            }

            return texts;
        }

        private static IEnumerable<string> Ancestors(string directory)
        {
            yield return "";
            if (directory.Length == 0)
                yield break;
            var parts = directory.Split('/');
            for (var i = 1; i <= Math.Min(parts.Length, MaxDepth); i++)
                yield return string.Join('/', parts[..i]);
        }

        private static string DirectoryOf(string path) => path.LastIndexOf('/') is var slash and > 0 ? path[..slash] : "";
    }
}
