using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.FileSystemGlobbing;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// CARD-2280: <c>kind: regex</c> over the raw added lines of a diff. One finding per active check per file,
/// on the first matching added line. No model call.
/// </summary>
public static partial class ReviewRegexChecks
{
    public const string Step = "RegexChecks";
    public const string Group = "regex-checks";

    /// <summary>A pattern longer than this is refused at parse.</summary>
    public const int PatternMaxChars = 1024;

    /// <summary>An added line longer than this is not matched.</summary>
    public const int AddedLineMaxChars = 8192;

    /// <summary>The default of <c>RegexMaxFiles</c>: files after this many, in diff order, are counted and not matched.</summary>
    public const int MaxFiles = 300;

    /// <summary>Added lines after this many in one file are counted and not matched.</summary>
    public const int MaxAddedLinesPerFile = 2000;

    /// <summary>One added line of a diff: the new path, the new-file line number, and the text after the leading <c>+</c>.</summary>
    public readonly record struct AddedLine(string Path, int Line, string Text);

    [GeneratedRegex("^@@ -\\d+(?:,\\d+)? \\+(?<start>\\d+)(?:,\\d+)? @@", RegexOptions.CultureInvariant)]
    private static partial Regex HunkHeader();

    /// <summary>
    /// Compiles <paramref name="pattern"/> for a catalogue check. Non-backtracking, culture-invariant, 100ms per match.
    /// Backreferences and lookaround throw; the caller omits the check.
    /// </summary>
    internal static Regex Compile(string pattern) =>
        new(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>
    /// Added lines of <paramref name="diff"/>. Split on LF only. When every non-empty row ends in CR, the separators
    /// are CRLF and one trailing CR is removed, so a CR that was in the file remains. Context, removed lines, hunk
    /// headers and <c>\ No newline</c> are not added lines. <c>+++ /dev/null</c> contributes none.
    /// </summary>
    public static IReadOnlyList<AddedLine> AddedLines(string diff)
    {
        if (string.IsNullOrEmpty(diff))
            return [];
        var rows = diff.Split('\n');
        if (rows.All(row => row.Length == 0 || row[^1] == '\r'))
        {
            for (var i = 0; i < rows.Length; i++)
            {
                if (rows[i].Length > 0)
                    rows[i] = rows[i][..^1];
            }
        }

        var lines = new List<AddedLine>();
        string? path = null;
        var number = 0;
        foreach (var line in rows)
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                var b = line.LastIndexOf(" b/", StringComparison.Ordinal);
                path = b >= 0 ? line[(b + 3)..] : null;
                number = 0;
                continue;
            }

            if (line.StartsWith("+++ ", StringComparison.Ordinal) && line.Length > 4)
            {
                path = line[4..] == "/dev/null" ? null
                    : line[4..].StartsWith("b/", StringComparison.Ordinal) ? line[6..] : line[4..];
                number = 0;
                continue;
            }

            if (HunkHeader().Match(line) is { Success: true } header)
            {
                int.TryParse(header.Groups["start"].Value, out number);
                continue;
            }

            if (number <= 0 || line.Length == 0 || line[0] is not ('+' or ' ' or '-'))
                continue;
            if (line[0] == '+' && !line.StartsWith("+++", StringComparison.Ordinal) && path is not null)
                lines.Add(new AddedLine(path, number, line[1..]));
            if (line[0] is '+' or ' ')
                number++;
        }

        return lines;
    }

    public static ReviewerOutput Evaluate(string diff, IReadOnlyList<ReviewCheck> checks, int maxFiles = MaxFiles)
    {
        maxFiles = Math.Max(1, maxFiles);
        var active = new List<ReviewCheck>();
        var inactive = 0;
        foreach (var check in checks)
        {
            if (!string.Equals(check.Kind, ReviewCheck.RegexKind, StringComparison.Ordinal))
                continue;
            if (!check.IsActive)
            {
                inactive++;
                continue;
            }

            active.Add(check);
        }

        var findings = new List<AbfFinding>();
        var longLines = 0;
        var filesSkipped = 0;
        IReadOnlyList<string> skippedPaths = [];
        var cappedLines = 0;
        if (active.Count > 0)
        {
            var byFile = new List<(string Path, List<AddedLine> Lines)>();
            foreach (var line in AddedLines(diff))
            {
                if (byFile.Count == 0 || byFile[^1].Path != line.Path)
                    byFile.Add((line.Path, []));
                byFile[^1].Lines.Add(line);
            }

            if (byFile.Count > maxFiles)
            {
                filesSkipped = byFile.Count - maxFiles;
                skippedPaths = byFile.Skip(maxFiles).Take(Execution.ReviewDiffCoverage.MaxListed).Select(f => f.Path).ToList();
                byFile.RemoveRange(maxFiles, filesSkipped);
            }

            foreach (var (path, lines) in byFile)
            {
                var scanned = lines;
                if (lines.Count > MaxAddedLinesPerFile)
                {
                    cappedLines += lines.Count - MaxAddedLinesPerFile;
                    scanned = lines.GetRange(0, MaxAddedLinesPerFile);
                }

                longLines += scanned.Count(line => line.Text.Length > AddedLineMaxChars);
                foreach (var check in active)
                {
                    if (!InScope(check, path, scanned))
                        continue;
                    var pattern = Compiled(check);
                    if (pattern is null)
                        continue;
                    AddedLine? first = null;
                    var matches = 0;
                    foreach (var line in scanned)
                    {
                        if (line.Text.Length > AddedLineMaxChars)
                            continue;
                        bool matched;
                        try
                        {
                            matched = pattern.IsMatch(line.Text);
                        }
                        catch (RegexMatchTimeoutException)
                        {
                            matched = false;
                        }

                        if (!matched)
                            continue;
                        matches++;
                        first ??= line;
                    }

                    if (first is not { } hit)
                        continue;
                    var body = $"{matches} added lines match; anchored to the first";
                    if (check.HumansWhy is { Length: > 0 } why)
                        body += "\n" + why;
                    findings.Add(new AbfFinding($"R{findings.Count + 1}", check.Id, check.Severity.ToString().ToLowerInvariant(), 1,
                        hit.Path, hit.Text.Trim(), body, check.Title, check.Flags, new AbfLineRange(hit.Line, hit.Line), null, hit.Line));
                }
            }
        }

        var summary = new List<string> { findings.Count == 0 ? "No regex findings" : $"{findings.Count} regex findings" };
        if (inactive > 0)
            summary.Add($"{inactive} regex checks not active were not evaluated");
        if (longLines > 0)
            summary.Add($"{longLines} added lines over {AddedLineMaxChars} characters were not matched");
        if (filesSkipped > 0)
            summary.Add($"{filesSkipped} files over the cap of {maxFiles} were not matched (RegexMaxFiles)");
        if (cappedLines > 0)
            summary.Add($"{cappedLines} added lines over the cap of {MaxAddedLinesPerFile} per file were not matched");
        // GitHub #295: the files over the cap are reported in the run's diff coverage.
        return new(findings, [], string.Join("; ", summary), [])
        {
            NotChecked = filesSkipped > 0 ? new Execution.ReviewNotChecked(filesSkipped, maxFiles, skippedPaths) : null,
        };
    }

    /// <summary>The regex-checks step: catalogue checks, then the whole-PR diff. A missing diff does not fail the review.</summary>
    public static async Task<NodeResult> CheckAsync(ReviewWalk walk, Workflows.WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        // GitHub #362: the ownership findings (no owner team, no resolved author) ride on this step's output whatever the regex checks
        // do, and an open one whose condition cleared is settled first.
        if (walk.PolicyOrNull is not { } policy)
            return await RegexAsync(walk, node, execution, ct);
        var ownership = policy.ForRepo(walk.Run.Subject.Repo).Policy.Ownership;
        var settled = await ReviewOwnershipFindings.SettleAsync(walk, ownership, ct);
        var raised = ReviewOwnershipFindings.Raise(walk.Run.Subject, ownership, ReviewIntake.OwnersSource(walk.Run.Nodes));
        var result = await RegexAsync(walk, node, execution, ct);
        if (raised.Count == 0 && settled == 0)
            return result;
        var output = result.Output as ReviewerOutput ?? new ReviewerOutput([], [], null, []);
        var note = string.Join("; ", new[]
        {
            raised.Count > 0 ? $"ownership: {string.Join(", ", raised.Select(f => f.Title))}" : null,
            settled > 0 ? $"{settled} ownership finding{(settled == 1 ? "" : "s")} settled" : null,
        }.OfType<string>());
        var summary = result.Summary is { Length: > 0 } s ? $"{s}; {note}" : note;
        return NodeResult.Ok(null, summary, output with { Findings = [.. output.Findings, .. raised] });
    }

    private static async Task<NodeResult> RegexAsync(ReviewWalk walk, Workflows.WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        _ = node;
        _ = execution;
        ReviewCheckSet set;
        try
        {
            set = await walk.ChecksAsync(ct);
        }
        catch (CodeHostException ex)
        {
            return Unavailable(walk, ex);
        }

        string? diff;
        try
        {
            diff = await walk.DiffAsync(walk.WholeRange, ct);
        }
        catch (CodeHostException ex)
        {
            return Unavailable(walk, ex);
        }

        if (diff is null)
        {
            const string summary = "The diff is too large; regex checks were not matched";
            return NodeResult.Ok(null, summary, new ReviewerOutput([], [], summary, []));
        }

        var output = Evaluate(diff, set.Checks, walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy.RegexMaxFiles);
        return NodeResult.Ok(null, output.Summary ?? "No regex findings", output);

        static NodeResult Unavailable(ReviewWalk walk, CodeHostException ex)
        {
            if (!walk.Warnings.Contains(ex.Message))
                walk.Warnings.Add(ex.Message);
            return NodeResult.Ok(null, ex.Message, new ReviewerOutput([], [], null, [ex.Message]));
        }
    }

    private static Regex? Compiled(ReviewCheck check)
    {
        if (check.CompiledPattern is { } compiled)
            return compiled;
        if (check.Pattern is not { Length: > 0 } pattern)
            return null;
        try
        {
            return Compile(pattern);
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static bool InScope(ReviewCheck check, string path, IReadOnlyList<AddedLine> lines)
    {
        var triggers = check.Triggers;
        if (triggers.IsEmpty)
            return true;
        if (triggers.Globs.Count > 0)
        {
            var matcher = new Matcher(StringComparison.OrdinalIgnoreCase);
            matcher.AddIncludePatterns(triggers.Globs);
            if (matcher.Match(path).HasMatches)
                return true;
        }

        if (ReviewSelectionSteps.MatchesLanguage(check, path))
            return true;
        return triggers.Symbols.Any(symbol => lines.Any(line => line.Text.Contains(symbol, StringComparison.Ordinal)));
    }
}
