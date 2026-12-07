using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Antiphon.Server.Application.Review;

/// <summary>What the reviewer pack diff did with one changed file (GitHub #161).</summary>
public enum ReviewPackDiffState
{
    /// <summary>The whole diff section is in the pack.</summary>
    Full,

    /// <summary>Over the diff budget: only a line of counts and the hunk headers are in the pack.</summary>
    Headers,

    /// <summary>Over the diff budget, with no room left even for its hunk headers: named only.</summary>
    LeftOut,

    /// <summary>A summarised class (snapshots, fixtures, generated files by default): one count line per class.</summary>
    Summarised,

    /// <summary>The code host gave no diff text for it (binary, too large to render).</summary>
    NoText,
}

/// <summary>One changed file in the reviewer pack diff (GitHub #161).</summary>
public sealed record ReviewPackDiffFile(string Path, ReviewFileClass Class, ReviewPackDiffState State, int Chars, double Relevance)
{
    /// <summary>The pack ledger reason, naming the file class.</summary>
    public string Reason
    {
        get
        {
            var label = ReviewFileClassifier.Label(Class) + " file";
            return State switch
            {
                ReviewPackDiffState.Full => $"{label}, changed in this scope",
                ReviewPackDiffState.Headers => $"{label}, changed; over the diff budget, hunk headers only",
                ReviewPackDiffState.LeftOut => $"{label}, changed; over the diff budget",
                ReviewPackDiffState.Summarised => $"{label}, changed; summarised as a count",
                _ => "changed, no diff text",
            };
        }
    }
}

/// <summary>How one file class fared in the reviewer pack diff (GitHub #161).</summary>
public sealed record ReviewPackDiffClass(ReviewFileClass Class, int Files, int Included, int Headers, bool Summarised)
{
    /// <summary>"3 of 3 production files", "1 of 4 test files (3 as hunk headers)", "0 of 218 snapshot/fixture files (summarised)".</summary>
    public string Describe()
    {
        var text = $"{Included} of {Files} {ReviewFileClassifier.Label(Class)} {DiffWindowClass.Noun(Files)}";
        return Summarised ? text + " (summarised)" : Headers > 0 ? $"{text} ({Headers} as hunk headers)" : text;
    }
}

/// <summary>One piece of the pack's <c>## Diff</c> section; <see cref="Source"/> is <c>diff</c> for text from the diff, null for the engine's own lines.</summary>
public sealed record ReviewPackDiffPart(string? Source, string Text);

/// <summary>
/// The reviewer pack's <c>## Diff</c> section and what it did with each changed file (GitHub #161). The pack used to fill
/// <c>PackDiffTokenBudget</c> in changed-file order, first fit, so a PR whose snapshot folder sorts before the production code
/// carried only snapshot hunks. Now, when the whole diff does not fit, the files are ranked as the decision window ranks them
/// (<see cref="ReviewDiffRanking"/>, GitHub #138): production first, then tests, then config and docs; within a class by
/// relevance to the run's selected checks, then by size. The summarised classes (snapshots, fixtures and generated files by
/// default) are shown as one count line per class, unless no other class changed. A production file that does not fit is shown
/// as a line of counts and its hunk headers, from a share of the budget held for that; other classes get hunk headers when room
/// is left. When the whole diff fits, it is shown in changed-file order, as before, so the shared prefix does not change.
/// </summary>
public sealed record ReviewPackDiff(IReadOnlyList<ReviewPackDiffPart> Parts, IReadOnlyList<ReviewPackDiffFile> Files,
    IReadOnlyList<ReviewPackDiffClass> Classes)
{
    /// <summary>False when the whole diff fit and it kept the changed-file order, as before GitHub #161.</summary>
    public bool Ranked { get; init; }

    /// <summary>Each file's diff section, for per-group relevance (symbol triggers); not serialized.</summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, string> Sections { get; init; } = new Dictionary<string, string>();

    /// <summary>"3 of 3 production files, 1 of 1 test file, 0 of 218 snapshot/fixture files (summarised)".</summary>
    public string DescribeByClass() => Classes.Count == 0 ? "no diff" : string.Join(", ", Classes.Select(c => c.Describe()));

    /// <summary>The files over the budget that are not summarised: the ones a reviewer may need to open.</summary>
    public IEnumerable<ReviewPackDiffFile> LeftOut =>
        Files.Where(f => f.State is ReviewPackDiffState.Headers or ReviewPackDiffState.LeftOut);

    /// <summary>The most hunk headers one left-out file shows.</summary>
    public const int MaxHunkHeaders = 12;

    /// <summary>The longest hunk header line shown, in characters.</summary>
    public const int MaxHeaderChars = 200;

    /// <summary>The share of the budget held for the hunk headers of production files that do not fit: one in four.</summary>
    public const int HeaderShareDivisor = 4;

    /// <summary>
    /// The diff section for <paramref name="paths"/> (the scope's changed files, in order) within <paramref name="budget"/>
    /// characters. <paramref name="relevance"/> scores (path, section) against the selected checks; null ranks by size alone.
    /// </summary>
    public static ReviewPackDiff Build(IReadOnlyList<string> paths, IReadOnlyDictionary<string, string> sections, int budget,
        ReviewFileClassifier? classifier = null, Func<string, string, double>? relevance = null)
    {
        budget = Math.Max(1, budget);
        classifier ??= ReviewFileClassifier.Default;
        var present = paths.Distinct(StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p, sections.GetValueOrDefault(p) ?? ""))
            .Where(p => p.Value.Length > 0).ToList();
        var files = ReviewDiffRanking.Classify(present, classifier, relevance);
        var states = new Dictionary<string, ReviewPackDiffState>(StringComparer.Ordinal);
        var parts = new List<ReviewPackDiffPart>();

        if (files.Sum(f => (long)f.Text.Length) <= budget)
        {
            foreach (var file in files)
            {
                parts.Add(new("diff", file.Text));
                states[file.Path] = ReviewPackDiffState.Full;
            }

            return Result(paths, classifier, files, states, parts, ranked: false);
        }

        var summarised = ReviewDiffRanking.Summarises(classifier, files, fits: false)
            ? files.Where(f => classifier.IsSummarised(f.Class)).ToList()
            : [];
        var ordered = ReviewDiffRanking.Order(summarised.Count == 0 ? files : files.Where(f => !classifier.IsSummarised(f.Class)));
        var summaryLines = summarised.GroupBy(f => f.Class).OrderBy(g => g.Key)
            .Select(g => ReviewDiffRanking.SummaryLine(g.Key, g.ToList(), "; see the changed files list")).ToList();
        foreach (var file in summarised)
            states[file.Path] = ReviewPackDiffState.Summarised;

        var used = summaryLines.Sum(l => l.Length);
        var stubs = ordered.Select(Headers).ToArray();
        // Hold room for the hunk headers of production files, so a large one that does not fit is still named with its hunks.
        var held = new bool[ordered.Count];
        var reserved = 0;
        for (var i = 0; i < ordered.Count; i++)
        {
            if (ordered[i].Class != ReviewFileClass.Production || reserved + stubs[i].Length > budget / HeaderShareDivisor
                || used + reserved + stubs[i].Length > budget)
                continue;
            held[i] = true;
            reserved += stubs[i].Length;
        }

        for (var i = 0; i < ordered.Count; i++)
        {
            var hold = held[i] ? stubs[i].Length : 0;
            reserved -= hold;
            if (used + ordered[i].Text.Length + reserved <= budget)
            {
                states[ordered[i].Path] = ReviewPackDiffState.Full;
                used += ordered[i].Text.Length;
            }
            else if (hold > 0)
            {
                states[ordered[i].Path] = ReviewPackDiffState.Headers;
                used += hold;
            }
            else
            {
                states[ordered[i].Path] = ReviewPackDiffState.LeftOut;
            }
        }

        // What room is left goes to the hunk headers of the other files over the budget, in rank order.
        for (var i = 0; i < ordered.Count; i++)
        {
            if (states[ordered[i].Path] != ReviewPackDiffState.LeftOut || used + stubs[i].Length > budget)
                continue;
            states[ordered[i].Path] = ReviewPackDiffState.Headers;
            used += stubs[i].Length;
        }

        for (var i = 0; i < ordered.Count; i++)
        {
            var state = states[ordered[i].Path];
            if (state == ReviewPackDiffState.Full)
                parts.Add(new("diff", ordered[i].Text));
            else if (state == ReviewPackDiffState.Headers)
                parts.Add(new("diff", stubs[i]));
        }

        var leftOut = ordered.Where(f => states[f.Path] == ReviewPackDiffState.LeftOut).Select(f => f.Path).ToList();
        if (leftOut.Count > 0)
            parts.Add(new(null, $"... ({leftOut.Count} more {DiffWindowClass.Noun(leftOut.Count)} over the diff budget, not shown: "
                + string.Join(", ", leftOut.Take(8)) + (leftOut.Count > 8 ? ", ..." : "") + ")\n"));
        parts.AddRange(summaryLines.Select(line => new ReviewPackDiffPart(null, line)));
        return Result(paths, classifier, files, states, parts, ranked: true);
    }

    /// <summary>A left-out file as a line of counts and its first hunk headers, so the reviewer knows what to open.</summary>
    internal static string Headers(RankedDiffFile file)
    {
        var text = new StringBuilder().Append("### ").Append(file.Path).Append(": ").Append(ReviewFileClassifier.Label(file.Class))
            .Append(" file over the diff budget, +").Append(file.Added.ToString(CultureInfo.InvariantCulture)).Append(" -")
            .Append(file.Removed.ToString(CultureInfo.InvariantCulture)).Append(" lines; hunk headers only, open the file to review it\n");
        var headers = file.Text.Split('\n').Where(l => l.StartsWith("@@", StringComparison.Ordinal)).Select(l => l.TrimEnd('\r')).ToList();
        foreach (var header in headers.Take(MaxHunkHeaders))
            text.Append(header.Length > MaxHeaderChars ? header[..MaxHeaderChars] + " ..." : header).Append('\n');
        if (headers.Count > MaxHunkHeaders)
            text.Append("... (").Append((headers.Count - MaxHunkHeaders).ToString(CultureInfo.InvariantCulture)).Append(" more hunks)\n");
        return text.ToString();
    }

    /// <summary>The files in changed-file order, a file the host gave no diff text for included, and the per-class counts.</summary>
    private static ReviewPackDiff Result(IReadOnlyList<string> paths,
        ReviewFileClassifier classifier, IReadOnlyList<RankedDiffFile> files, Dictionary<string, ReviewPackDiffState> states,
        List<ReviewPackDiffPart> parts, bool ranked)
    {
        var byPath = files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var entries = paths.Select(path => byPath.TryGetValue(path, out var file)
                ? new ReviewPackDiffFile(path, file.Class, states[path], file.Text.Length, file.Relevance)
                : new ReviewPackDiffFile(path, classifier.Classify(path), ReviewPackDiffState.NoText, 0, 0))
            .ToList();
        var classes = entries.Where(e => e.State != ReviewPackDiffState.NoText).DistinctBy(e => e.Path).GroupBy(e => e.Class)
            .Select(g => new ReviewPackDiffClass(g.Key, g.Count(), g.Count(e => e.State == ReviewPackDiffState.Full),
                g.Count(e => e.State == ReviewPackDiffState.Headers), g.Any(e => e.State == ReviewPackDiffState.Summarised)))
            .OrderBy(c => ReviewFileClassifier.Rank(c.Class)).ThenBy(c => c.Class).ToList();
        return new ReviewPackDiff(parts, entries, classes)
        {
            Ranked = ranked,
            Sections = files.ToDictionary(f => f.Path, f => f.Text, StringComparer.Ordinal),
        };
    }
}
