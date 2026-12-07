using System.Diagnostics.CodeAnalysis;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #142: one broken convention in one file: the rule, the 1-based line it starts at, a title and the detail.</summary>
public sealed record ReviewConventionViolation(string Rule, int Line, string Title, string Message);

/// <summary>
/// GitHub #142: the deterministic file-conventions step (no model call). Each changed file at the head is compared with the
/// repo's declared text conventions (<c>.gitattributes</c>, <c>.editorconfig</c>, <c>.yamllint</c>, read at the base so a PR
/// cannot relax its own standard) and with its own base version: line endings, final newline, trailing whitespace on added
/// lines and indentation on added lines. A rule no config declares is inferred from the majority of sibling files in the same
/// folder (a bounded number of reads). Resolved line-ending and final-newline rules report violations introduced since the
/// base. Without a resolved rule, the step still reports line-ending flips and removed final newlines. Findings
/// carry check ids <c>file-conventions/&lt;rule&gt;</c>, one per file and rule, anchored to the first line that breaks it, and
/// join collate as one more group (like the SARIF step). Runs before <c>simple-change</c>, so it runs on every path: a change
/// with a convention finding is not simple and takes the normal review, which posts the finding.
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
                    $"the repository indents with {(indent.Value == "space" ? "spaces" : "tabs")} ({indent.Source})."));
            }
        }

        return violations;
    }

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
                $"where the repository standard is {eol.Value.ToUpperInvariant()} ({eol.Source})");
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
        var leading = text[..(text.Length - text.TrimStart(' ', '\t').Length)];
        return style == "space" ? leading.Contains('\t') : leading.Length >= 2 && leading[0] == ' ' && !leading.Contains('\t');
    }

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

    // ---- the step

    /// <summary>
    /// The FileConventions step: checks every changed file (up to <c>MaxFiles</c>) and returns its findings as a
    /// <see cref="ReviewerOutput"/>, which collate joins and simple-change reads.
    /// </summary>
    public static async Task<NodeResult> CheckAsync(ReviewWalk walk, Workflows.WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var settings = walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy.FileConventions ?? new ReviewFileConventionsSettings();
        if (!settings.Enabled)
            return NodeResult.Ok(null, "Off (Review:Policy:FileConventions:Enabled is false)", Empty("off"));
        // Like simple-change, the step reads files whatever the host advertises; a read it refuses counts as absent.

        var range = walk.WholeRange;
        var changed = (await walk.Host.ListChangedFilesAsync(walk.Binding.Target, range, ct))
            .Where(f => f.Status != CodeHostFileStatus.Deleted).OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
        var lineEndings = settings.LineEndingsSourceName();
        var reader = new ConventionReader(walk.Host, walk.Binding.Target, range.BaseSha, settings.InferenceSamples, settings.RepositorySamples, lineEndings);
        var findings = new List<AbfFinding>();
        var checkedFiles = 0;
        var skipped = 0;
        foreach (var file in changed.Take(settings.MaxFiles))
        {
            var head = await reader.ReadAsync(range.HeadSha, file.Path, ct);
            if (!IsReviewableText(head, settings.MaxFileChars))
            {
                skipped++;
                continue;
            }

            var before = file.Status is CodeHostFileStatus.Modified or CodeHostFileStatus.Renamed or CodeHostFileStatus.Copied
                ? await reader.ReadAsync(range.BaseSha, file.PreviousPath ?? file.Path, ct)
                : null;
            var standard = await reader.StandardAsync(file.Path, ct);
            if (standard.Binary)
            {
                skipped++;
                continue;
            }

            var baseline = IsReviewableText(before, settings.MaxFileChars) ? before : null;
            checkedFiles++;
            var lines = ReviewRawText.Split(head);
            foreach (var violation in Evaluate(baseline, head, standard))
            {
                // GitHub #186: LineEndingsSource off turns off the line-endings rule alone, flips included.
                if (lineEndings == ReviewFileConventionsSettings.OffLineEndings && violation.Rule == ReviewFileConventionsSettings.LineEndingsRule)
                    continue;
                if (AnchorLine(lines, violation.Line) is not { } line)
                    continue;
                findings.Add(new AbfFinding($"C{findings.Count + 1}", CheckId(violation.Rule), settings.SeverityFor(violation.Rule), 1.0, file.Path,
                    lines[line - 1].Text.Trim(), violation.Message, violation.Title, [Group], new AbfLineRange(line, line), null, line));
            }
        }

        var checks = findings.GroupBy(f => f.Check, StringComparer.Ordinal)
            .Select(g => new AbfCheckStatus(g.Key, "ran", null, g.Select(f => f.Id).ToList(), 0)).ToList();
        var summary = findings.Count == 0
            ? $"No file-convention findings in {checkedFiles} files"
            : $"{findings.Count} file-convention findings in {findings.Select(f => f.File).Distinct(StringComparer.Ordinal).Count()} of {checkedFiles} files: "
                + string.Join(", ", findings.GroupBy(f => f.Check[CheckPrefix.Length..], StringComparer.Ordinal).Select(g => $"{g.Count()} {g.Key}"));
        if (skipped > 0)
            summary += $"; {skipped} skipped (unreadable, binary or over {settings.MaxFileChars} characters)";
        if (changed.Count > settings.MaxFiles)
            summary += $"; {changed.Count - settings.MaxFiles} over the cap of {settings.MaxFiles} files not checked";
        if (reader.Declared.Count > 0)
            summary += "\nDeclared by: " + string.Join(", ", reader.Declared.Order(StringComparer.Ordinal));
        if (lineEndings != ReviewFileConventionsSettings.AutoLineEndings)
            summary += $"\nLine endings from: {lineEndings} (Review:Policy:FileConventions:LineEndingsSource)";

        // GitHub #186: an EditorConfig end_of_line the stored files disagree with is one repository note on the step (the
        // executor adds walk warnings to the step summary), never a finding per file.
        var notes = await reader.RepositoryNotesAsync(ct);
        walk.Warnings.AddRange(notes.Where(n => !walk.Warnings.Contains(n)).ToList());
        return NodeResult.Ok(null, summary, new ReviewerOutput(findings, checks, summary, notes));

        static ReviewerOutput Empty(string why) => new([], [], why, []);
    }

    private static bool IsReviewableText([NotNullWhen(true)] string? text, int maxFileChars) =>
        text is not null && text.Length <= maxFileChars && !text.Contains('\0');

    private static string Lines(int count) => count == 1 ? "1 line" : $"{count} lines";

    private static string Capitalise(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary>
    /// Reads files for the step through the code host, once each: the config files at the base, the changed files, the
    /// sibling samples for inference, and (GitHub #186) a sample of stored files per extension across the repository. A read
    /// the host refuses counts as absent.
    /// </summary>
    private sealed class ConventionReader(ICodeHost host, CodeHostTarget target, string baseSha, int samples, int repositorySamples, string lineEndings)
    {
        private const int MaxDepth = 16;
        private const int MaxSampleChars = 1_000_000;
        private readonly Dictionary<(string Sha, string Path), string?> _files = new();
        private readonly Dictionary<string, IReadOnlyList<string>> _siblings = new(StringComparer.Ordinal);
        private readonly Dictionary<string, IReadOnlyDictionary<string, ReviewLineEndings>> _repository = new(StringComparer.OrdinalIgnoreCase);
        private readonly SortedDictionary<string, (string Value, SortedSet<string> Extensions)> _workingTreeRules = new(StringComparer.Ordinal);
        private IReadOnlyList<string>? _allFiles;
        private IReadOnlyList<ReviewGitAttributesLine>? _attributes;
        private bool _attributesRead;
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

        public async Task<ReviewFileStandard> StandardAsync(string path, CancellationToken ct)
        {
            if (!_attributesRead)
            {
                _attributesRead = true;
                if (await ReadAsync(baseSha, ".gitattributes", ct) is { } text)
                {
                    _attributes = ReviewFileConventionSources.ParseGitAttributes(text);
                    Declared.Add(".gitattributes");
                }
            }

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

            var declared = ReviewFileConventionSources.Resolve(path, _attributes, configs, _yamlLint, lineEndings);
            if (declared.Binary)
                return declared;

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

            if (declared.DeclaresAll || samples <= 0)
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
            if (samples > 0)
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
                if (await ReadAsync(baseSha, file, ct) is { } text && text.Length <= MaxSampleChars && !text.Contains('\0'))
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
                if (texts.Count >= samples)
                    break;
                if (await ReadAsync(baseSha, sibling, ct) is { } text && text.Length <= 1_000_000 && !text.Contains('\0'))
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
