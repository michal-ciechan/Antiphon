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

    /// <summary>Over the diff budget, with no room left even for its hunk headers: named only. Packs before GitHub #295 only: hunk headers
    /// sit outside the budget now, so every file not shown in full is <see cref="Headers"/>.</summary>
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
/// GitHub #295: the budget is for whole sections only. Every file not shown in whole (and not summarised) shows its counts and every
/// hunk header, outside the budget, so no changed file is named only: on a 518-file PR the headers are about 2k tokens.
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

    /// <summary>The longest hunk header line shown, in characters.</summary>
    public const int MaxHeaderChars = 200;

    /// <summary>
    /// The diff section for <paramref name="paths"/> (the scope's changed files, in order) within <paramref name="budget"/>
    /// characters. <paramref name="relevance"/> scores (path, section) against the selected checks; null ranks by size alone.
    /// A PR deck always ranks sections and also summarises tests when the diff overflows and other classes remain.
    /// </summary>
    public static ReviewPackDiff Build(IReadOnlyList<string> paths, IReadOnlyDictionary<string, string> sections, int budget,
        ReviewFileClassifier? classifier = null, Func<string, string, double>? relevance = null, bool forDeck = false)
    {
        budget = Math.Max(1, budget);
        classifier ??= ReviewFileClassifier.Default;
        var present = paths.Distinct(StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p, sections.GetValueOrDefault(p) ?? ""))
            .Where(p => p.Value.Length > 0).ToList();
        var files = ReviewDiffRanking.Classify(present, classifier, relevance);
        var states = new Dictionary<string, ReviewPackDiffState>(StringComparer.Ordinal);
        var parts = new List<ReviewPackDiffPart>();

        var fits = files.Sum(f => (long)f.Text.Length) <= budget;
        if (fits && !forDeck)
        {
            foreach (var file in files)
            {
                parts.Add(new("diff", file.Text));
                states[file.Path] = ReviewPackDiffState.Full;
            }

            return Result(paths, classifier, files, states, parts, ranked: false);
        }

        bool Summarise(RankedDiffFile file) => classifier.IsSummarised(file.Class) || forDeck && file.Class == ReviewFileClass.Test;
        var summarised = !fits && files.Any(f => !Summarise(f))
            ? files.Where(Summarise).ToList()
            : [];
        var ordered = ReviewDiffRanking.Order(summarised.Count == 0 ? files : files.Where(f => !Summarise(f)));
        var summaryLines = summarised.GroupBy(f => f.Class).OrderBy(g => g.Key)
            .Select(g => ReviewDiffRanking.SummaryLine(g.Key, g.ToList(), "; see the changed files list")).ToList();
        foreach (var file in summarised)
            states[file.Path] = ReviewPackDiffState.Summarised;

        // GitHub #295: whole sections fill the budget in rank order (first fit); every other file shows its hunk headers, which are
        // outside the budget, so a file that does not fit is never named only.
        var used = 0L;
        foreach (var file in ordered)
        {
            var whole = used + file.Text.Length <= budget;
            states[file.Path] = whole ? ReviewPackDiffState.Full : ReviewPackDiffState.Headers;
            if (whole)
                used += file.Text.Length;
            parts.Add(new("diff", whole ? file.Text : Headers(file)));
        }

        parts.AddRange(summaryLines.Select(line => new ReviewPackDiffPart(null, line)));
        return Result(paths, classifier, files, states, parts, ranked: true);
    }

    /// <summary>A file over the budget as a line of counts and every hunk header (GitHub #295), so the reviewer knows what to open.</summary>
    internal static string Headers(RankedDiffFile file)
    {
        var text = new StringBuilder().Append("### ").Append(file.Path).Append(": ").Append(ReviewFileClassifier.Label(file.Class))
            .Append(" file over the diff budget, +").Append(file.Added.ToString(CultureInfo.InvariantCulture)).Append(" -")
            .Append(file.Removed.ToString(CultureInfo.InvariantCulture)).Append(" lines; hunk headers only, open the file to review it\n");
        var headers = file.Text.Split('\n').Where(l => l.StartsWith("@@", StringComparison.Ordinal)).Select(l => l.TrimEnd('\r')).ToList();
        foreach (var header in headers)
            text.Append(header.Length > MaxHeaderChars ? header[..MaxHeaderChars] + " ..." : header).Append('\n');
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
