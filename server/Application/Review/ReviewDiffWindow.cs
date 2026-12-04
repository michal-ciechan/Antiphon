using System.Globalization;
using System.Text;

namespace Antiphon.Server.Application.Review;

/// <summary>How one file class fared in a diff window (GitHub #138).</summary>
public sealed record DiffWindowClass(ReviewFileClass Class, int Files, int Full, int Partial, int Cut, bool Summarised)
{
    /// <summary>"all 3 production files", "1 of 2 test files in full, 1 cut short", "218 snapshot/fixture files summarised".</summary>
    public string Describe()
    {
        var label = ReviewFileClassifier.Label(Class);
        if (Summarised)
            return $"{Files} {label} {Noun(Files)} summarised";
        if (Full == Files)
            return Files == 1 ? $"the 1 {label} file" : $"all {Files} {label} files";
        var text = new StringBuilder().Append(Full).Append(" of ").Append(Files).Append(' ').Append(label).Append(' ').Append(Noun(Files))
            .Append(" in full");
        if (Partial > 0)
            text.Append(", ").Append(Partial).Append(" cut short");
        if (Cut > 0)
            text.Append(", ").Append(Cut).Append(" left out");
        return text.ToString();
    }

    internal static string Noun(int count) => count == 1 ? "file" : "files";
}

/// <summary>
/// What part of a diff a model was shown (GitHub #77): the files in full, the files cut short, the files left out and,
/// since GitHub #138, the files summarised as a count only. <see cref="Describe"/> gives the totals;
/// <see cref="DescribeByClass"/> says which file classes were seen, which the categorise and select summaries record,
/// so a low-confidence answer can be traced to missing context.
/// </summary>
public sealed record DiffWindow(string Text, int Files, IReadOnlyList<string> Partial, IReadOnlyList<string> Cut)
{
    /// <summary>Files shown as a count only (snapshots, fixtures and generated files by default; GitHub #138).</summary>
    public IReadOnlyList<string> Summarised { get; init; } = [];

    /// <summary>Per file class, in window rank order; empty when the window was not built by class.</summary>
    public IReadOnlyList<DiffWindowClass> Classes { get; init; } = [];

    public bool Complete => Partial.Count == 0 && Cut.Count == 0 && Summarised.Count == 0;

    public string Describe()
    {
        if (Complete)
            return Files == 0 ? "no diff" : $"the whole diff ({Files} files)";
        var full = Files - Partial.Count - Cut.Count - Summarised.Count;
        var text = new StringBuilder().Append(full).Append(" of ").Append(Files).Append(" files in full");
        if (Partial.Count > 0)
            text.Append(", ").Append(Partial.Count).Append(" cut short");
        if (Summarised.Count > 0)
            text.Append(", ").Append(Summarised.Count).Append(" summarised");
        if (Cut.Count > 0)
            text.Append(", ").Append(Cut.Count).Append(" left out (").Append(LeftOutNames()).Append(')');
        return text.ToString();
    }

    /// <summary>
    /// Which classes were seen, in rank order (GitHub #138): "all 3 production files; 218 snapshot/fixture files summarised",
    /// then the files left out by name. Falls back to <see cref="Describe"/> when the window is whole or has no classes.
    /// </summary>
    public string DescribeByClass()
    {
        if (Complete || Classes.Count == 0)
            return Describe();
        var text = string.Join("; ", Classes.Select(c => c.Describe()));
        return Cut.Count == 0 ? text : $"{text}; left out: {LeftOutNames()}";
    }

    private string LeftOutNames() => string.Join(", ", Cut.Take(8)) + (Cut.Count > 8 ? ", ..." : "");
}

/// <summary>
/// A diff cut to a character budget by file priority rather than from the top (GitHub #77, #138): git orders a diff by
/// path, so the first N characters of a large PR can hold only tests or snapshots. Each file is classified
/// (<see cref="ReviewFileClassifier"/>, <c>Review:Files</c>) and ranked: production code first, then tests, then config
/// and docs, then snapshots, fixtures and generated files. Within a rank, larger changes (more added and removed lines)
/// come first, and git's order breaks the remaining ties. When the diff does not fit the budget,
/// the summarised classes (snapshots, fixtures and generated files by default) are shown as a count only, unless nothing
/// else changed. Every shown file first gets an equal share, so one large file cannot fill the window; what is left
/// then goes to the files cut short, in the same order.
/// </summary>
public static class ReviewDiffWindow
{
    /// <summary>The smallest first share a file gets, whatever the file count.</summary>
    public const int MinShare = 1_500;

    /// <summary>
    /// A path's coarse risk rank on the original 0 to 2 scale, which the template diff order ("risk") and #107's verify unit
    /// scoring weigh: 0 production code and config, 1 tests and docs, 2 snapshots, fixtures and generated files. Since
    /// GitHub #138 it comes from the default <see cref="ReviewFileClassifier"/>.
    /// </summary>
    public static int Rank(string path) => ReviewFileClassifier.Default.Classify(path) switch
    {
        ReviewFileClass.Production or ReviewFileClass.Config => 0,
        ReviewFileClass.Test or ReviewFileClass.Docs => 1,
        _ => 2,
    };

    /// <summary>
    /// The window of <paramref name="diff"/> within <paramref name="budget"/> characters. <paramref name="classifier"/>
    /// null uses the built-in globs. <paramref name="summarise"/> false never summarises (the verifier reads the
    /// findings' own files, whatever their class).
    /// </summary>
    public static DiffWindow Build(string? diff, int budget, ReviewFileClassifier? classifier = null, bool summarise = true)
    {
        budget = Math.Max(1, budget);
        if (string.IsNullOrEmpty(diff))
            return new DiffWindow("", 0, [], []);
        var sections = ReviewDiffAnchors.Sections(diff);
        if (sections.Count == 0)
            return diff.Length <= budget ? new DiffWindow(diff, 1, [], []) : new DiffWindow(diff[..budget], 1, ["(diff)"], []);

        classifier ??= ReviewFileClassifier.Default;
        var files = sections.Select((s, index) =>
        {
            var kind = classifier.Classify(s.Key);
            var (added, removed) = ChangedLines(s.Value);
            return new WindowFile(s.Key, s.Value, kind, ReviewFileClassifier.Rank(kind), added, removed, index);
        }).ToList();

        var summarised = new List<WindowFile>();
        if (summarise && diff.Length > budget && files.Any(f => !classifier.IsSummarised(f.Class)))
        {
            summarised = files.Where(f => classifier.IsSummarised(f.Class)).ToList();
            files = files.Where(f => !classifier.IsSummarised(f.Class)).ToList();
        }

        var ordered = files.OrderBy(f => f.Rank).ThenByDescending(f => f.Added + f.Removed)
            .ThenBy(f => f.Index).ToList();
        var share = Math.Max(MinShare, budget / Math.Max(1, ordered.Count));
        var given = new int[ordered.Count];
        var left = budget;
        for (var i = 0; i < ordered.Count && left > 0; i++)
        {
            given[i] = Math.Min(Math.Min(ordered[i].Text.Length, share), left);
            left -= given[i];
        }

        for (var i = 0; i < ordered.Count && left > 0; i++)
        {
            var more = Math.Min(ordered[i].Text.Length - given[i], left);
            given[i] += more;
            left -= more;
        }

        var text = new StringBuilder();
        var partial = new List<string>();
        var cut = new List<string>();
        var counts = new Dictionary<ReviewFileClass, (int Files, int Full, int Partial, int Cut)>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var file = ordered[i];
            var count = counts.GetValueOrDefault(file.Class);
            count.Files++;
            // Each file is in exactly one of full, cut short or left out.
            if (given[i] == 0)
            {
                cut.Add(file.Path);
                count.Cut++;
            }
            else if (given[i] < file.Text.Length)
            {
                partial.Add(file.Path);
                count.Partial++;
                text.Append(file.Text, 0, given[i]);
                if (text.Length > 0 && text[^1] != '\n')
                    text.Append('\n');
                text.Append("... (").Append((file.Text.Length - given[i]).ToString(CultureInfo.InvariantCulture))
                    .Append(" more characters of ").Append(file.Path).Append(" not shown)\n");
            }
            else
            {
                count.Full++;
                text.Append(file.Text);
            }

            counts[file.Class] = count;
        }

        var classes = counts.Select(c => new DiffWindowClass(c.Key, c.Value.Files, c.Value.Full, c.Value.Partial, c.Value.Cut, false)).ToList();
        foreach (var group in summarised.GroupBy(f => f.Class).OrderBy(g => g.Key))
        {
            var count = group.Count();
            text.Append("... (").Append(count.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(ReviewFileClassifier.Label(group.Key))
                .Append(' ').Append(DiffWindowClass.Noun(count)).Append(" changed, +")
                .Append(group.Sum(f => (long)f.Added).ToString(CultureInfo.InvariantCulture)).Append(" -")
                .Append(group.Sum(f => (long)f.Removed).ToString(CultureInfo.InvariantCulture)).Append(" lines; summarised, not shown)\n");
            classes.Add(new DiffWindowClass(group.Key, count, 0, 0, 0, true));
        }

        return new DiffWindow(text.ToString(), ordered.Count + summarised.Count, partial, cut)
        {
            Summarised = summarised.Select(f => f.Path).ToList(),
            Classes = classes.OrderBy(c => ReviewFileClassifier.Rank(c.Class)).ThenBy(c => c.Class).ToList(),
        };
    }

    /// <summary>Added and removed lines of one file's section: the +/- lines after its first hunk header.</summary>
    internal static (int Added, int Removed) ChangedLines(string section)
    {
        int added = 0, removed = 0;
        var inHunk = false;
        foreach (var line in section.Split('\n'))
        {
            if (line.StartsWith("@@", StringComparison.Ordinal))
                inHunk = true;
            else if (!inHunk)
                continue;
            else if (line.StartsWith('+'))
                added++;
            else if (line.StartsWith('-'))
                removed++;
        }

        return (added, removed);
    }

    private sealed record WindowFile(string Path, string Text, ReviewFileClass Class, int Rank, int Added, int Removed, int Index);
}
