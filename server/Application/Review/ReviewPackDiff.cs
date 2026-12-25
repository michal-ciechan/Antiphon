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

    /// <summary>
    /// GitHub #327: an added file over the diff budget, shown as an outline (its type and member signatures with their line numbers, or
    /// its first lines) instead of its one <c>@@ -0,0 +1,N @@</c> header.
    /// </summary>
    Outlined,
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
                ReviewPackDiffState.Outlined => $"{label}, added; over the diff budget, outlined (member signatures)",
                _ => "changed, no diff text",
            };
        }
    }
}

/// <summary>How one file class fared in the reviewer pack diff (GitHub #161).</summary>
public sealed record ReviewPackDiffClass(ReviewFileClass Class, int Files, int Included, int Headers, bool Summarised)
{
    /// <summary>GitHub #327: the added files over the budget shown as outlines.</summary>
    public int Outlined { get; init; }

    /// <summary>
    /// "3 of 3 production files", "1 of 4 test files (3 as hunk headers)", "2 of 9 production files (5 outlined, 2 as hunk headers)",
    /// "0 of 218 snapshot/fixture files (summarised)".
    /// </summary>
    public string Describe()
    {
        var text = $"{Included} of {Files} {ReviewFileClassifier.Label(Class)} {DiffWindowClass.Noun(Files)}";
        if (Summarised)
            return text + " (summarised)";
        var parts = new List<string>();
        if (Outlined > 0)
            parts.Add($"{Outlined} outlined");
        if (Headers > 0)
            parts.Add($"{Headers} as hunk headers");
        return parts.Count == 0 ? text : $"{text} ({string.Join(", ", parts)})";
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
/// GitHub #331: a summarised class stays a count line when the whole diff fits too (its <c>InPack</c> is <c>summary</c> by default), so a
/// large budget does not put every snapshot whole into every group's prefix; <c>InPack: whole</c> keeps the old behaviour for a class.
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

    // Each group describes its own share against the same prefix.
    internal IReadOnlySet<string> OutlinedPaths { get; } = Files.Where(f => f.State == ReviewPackDiffState.Outlined)
        .Select(f => f.Path).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// GitHub #331: the characters of summarised-class files that went whole into the diff (a class whose <c>InPack</c> is <c>whole</c>, or a
    /// diff of summarised files alone); 0 when they were all counted. Not serialized.
    /// </summary>
    [JsonIgnore]
    public long SummarisedWholeChars { get; init; }

    /// <summary>"3 of 3 production files, 1 of 1 test file, 0 of 218 snapshot/fixture files (summarised)".</summary>
    public string DescribeByClass() => Classes.Count == 0 ? "no diff" : string.Join(", ", Classes.Select(c => c.Describe()));

    /// <summary>The files over the budget that are not summarised: the ones a reviewer may need to open.</summary>
    public IEnumerable<ReviewPackDiffFile> LeftOut =>
        Files.Where(f => f.State is ReviewPackDiffState.Headers or ReviewPackDiffState.LeftOut or ReviewPackDiffState.Outlined);

    /// <summary>
    /// GitHub #327: while a file class does not fit, a file over this share of the budget (1/<c>N</c>) waits until the smaller files of its
    /// class had their turn, so one very large file does not leave many small ones unseen.
    /// </summary>
    public const int LargeFileShare = 4;

    /// <summary>GitHub #327: the outlines of added files over the budget take at most this share of the budget (1/<c>N</c>) in all, outside it.</summary>
    public const int OutlineShare = 4;

    /// <summary>GitHub #327: the longest one outline, in characters, and its most signature lines.</summary>
    public const int MaxOutlineChars = 1_500;

    public const int MaxOutlineLines = 40;

    /// <summary>GitHub #327: the lines an outline of an added file with no signature to show holds (a config or text file).</summary>
    public const int OutlineFirstLines = 12;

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
            // GitHub #331: the summarised classes stay count lines (unless no other class changed, or their InPack is whole).
            var counted = files.Any(f => !classifier.IsSummarisedInPack(f.Class))
                ? files.Where(f => classifier.IsSummarisedInPack(f.Class)).ToList()
                : [];
            foreach (var file in files.Except(counted))
            {
                parts.Add(new("diff", file.Text));
                states[file.Path] = ReviewPackDiffState.Full;
            }

            foreach (var file in counted)
                states[file.Path] = ReviewPackDiffState.Summarised;
            parts.AddRange(counted.GroupBy(f => f.Class).OrderBy(g => g.Key)
                .Select(g => new ReviewPackDiffPart(null, ReviewDiffRanking.SummaryLine(g.Key, g.ToList(), "; see the changed files list"))));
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
        // outside the budget, so a file that does not fit is never named only. GitHub #327: class by class, a file over a quarter of the
        // budget waits until the smaller files of its class had their turn (a deck keeps plain rank order).
        var used = 0L;
        var large = forDeck ? long.MaxValue : budget / LargeFileShare;
        var whole = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rank in ordered.GroupBy(f => f.Rank))
        {
            foreach (var file in rank.Where(f => f.Text.Length <= large).Concat(rank.Where(f => f.Text.Length > large)))
            {
                if (used + file.Text.Length > budget)
                    continue;
                whole.Add(file.Path);
                used += file.Text.Length;
            }
        }

        // Share the extra quarter among cut additions in rank order. A short excerpt leaves more for the next file.
        var outlineRoom = forDeck ? 0 : budget / OutlineShare;
        var additions = outlineRoom > 0 ? ordered.Where(f => !whole.Contains(f.Path) && IsAdded(f)).ToList() : [];
        var outlines = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < additions.Count && outlineRoom > 0; i++)
        {
            var target = outlineRoom / (additions.Count - i);
            if (Outline(additions[i], target, outlineRoom) is not { } outline)
                continue;
            outlines.Add(additions[i].Path, outline);
            outlineRoom -= outline.Length;
        }

        foreach (var file in ordered)
        {
            string text;
            if (whole.Contains(file.Path))
            {
                states[file.Path] = ReviewPackDiffState.Full;
                text = file.Text;
            }
            else if (outlines.TryGetValue(file.Path, out var outline))
            {
                states[file.Path] = ReviewPackDiffState.Outlined;
                text = outline;
            }
            else
            {
                states[file.Path] = ReviewPackDiffState.Headers;
                text = Headers(file);
            }

            parts.Add(new("diff", text));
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
        AppendHeaders(text, file);
        return text.ToString();
    }

    private static void AppendHeaders(StringBuilder text, RankedDiffFile file)
    {
        foreach (var header in file.Text.Split('\n').Where(l => l.StartsWith("@@", StringComparison.Ordinal)).Select(l => l.TrimEnd('\r')))
            text.Append(header.Length > MaxHeaderChars ? header[..MaxHeaderChars] + " ..." : header).Append('\n');
    }

    /// <summary>GitHub #327: whether every hunk of the file starts at <c>-0,0</c>: the file is new in this scope.</summary>
    internal static bool IsAdded(RankedDiffFile file) =>
        file.Removed == 0 && file.Text.Split('\n').Where(l => l.StartsWith("@@", StringComparison.Ordinal)).DefaultIfEmpty("")
            .All(l => l.StartsWith("@@ -0,0 ", StringComparison.Ordinal));

    /// <summary>
    /// GitHub #327: an added file over the budget as a line of counts, its hunk header and an outline: its type and member signatures with
    /// their line numbers at the head (<see cref="ReviewOutline"/>), or its first <see cref="OutlineFirstLines"/> lines when none is
    /// found, at most <see cref="MaxOutlineLines"/> lines and <see cref="MaxOutlineChars"/> characters. Allow the first useful
    /// entry to exceed the target. Return null if even that entry cannot fit in the remaining room.
    /// </summary>
    private static string? Outline(RankedDiffFile file, int target, int room)
    {
        var limit = Math.Min(room, MaxOutlineChars);
        target = Math.Min(target, limit);
        var added = ReviewOutline.AddedLines(file.Text);
        if (added.Count == 0)
            return null;
        var signatures = added.Where(l => ReviewOutline.IsSignature(file.Path, l.Text)).ToList();
        var shown = signatures.Count > 0 ? signatures : added.Take(OutlineFirstLines).ToList();
        var text = new StringBuilder().Append("### ").Append(file.Path).Append(": ").Append(ReviewFileClassifier.Label(file.Class))
            .Append(" file added, over the diff budget, +").Append(file.Added.ToString(CultureInfo.InvariantCulture)).Append(" lines; ");
        var labelStart = text.Length;
        var label = signatures.Count > 0 ? "outline of its declarations" : $"its first {shown.Count} lines";
        text.Append(label).Append(" (line: text), open the file to review it\n");
        AppendHeaders(text, file);
        var listed = 0;
        var hasContent = false;
        foreach (var (line, body) in shown)
        {
            var entry = $"{line.ToString(CultureInfo.InvariantCulture),5}: {(body.Length > 160 ? body[..160] + " ..." : body)}\n";
            if (listed == MaxOutlineLines || text.Length + entry.Length > (hasContent ? target : limit))
                break;
            text.Append(entry);
            hasContent |= body.Length > 0;
            listed++;
        }

        if (!hasContent)
            return null;
        if (listed < shown.Count)
        {
            if (signatures.Count == 0)
                text.Replace(label, "head excerpt", labelStart, label.Length);
            var marker = $"   ... {(shown.Count - listed).ToString(CultureInfo.InvariantCulture)} more\n";
            if (text.Length + marker.Length <= target)
                text.Append(marker);
        }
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
                g.Count(e => e.State == ReviewPackDiffState.Headers), g.Any(e => e.State == ReviewPackDiffState.Summarised))
            {
                Outlined = g.Count(e => e.State == ReviewPackDiffState.Outlined),
            })
            .OrderBy(c => ReviewFileClassifier.Rank(c.Class)).ThenBy(c => c.Class).ToList();
        return new ReviewPackDiff(parts, entries, classes)
        {
            Ranked = ranked,
            Sections = files.ToDictionary(f => f.Path, f => f.Text, StringComparer.Ordinal),
            SummarisedWholeChars = files.Where(f => classifier.IsSummarised(f.Class) && states[f.Path] == ReviewPackDiffState.Full)
                .Sum(f => (long)f.Text.Length),
        };
    }
}
