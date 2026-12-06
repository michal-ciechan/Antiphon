using System.Globalization;
using System.Text;

namespace Antiphon.Server.Application.Review;

/// <summary>One changed file's diff section, classified and ranked (GitHub #138, #161).</summary>
public sealed record RankedDiffFile(string Path, string Text, ReviewFileClass Class, int Rank, int Added, int Removed, int Index)
{
    /// <summary>GitHub #161: how relevant the file is to the checks under review; 0 when no relevance was asked for.</summary>
    public double Relevance { get; init; }

    public int Changed => Added + Removed;
}

/// <summary>
/// The file ranking the decision diff window (<see cref="ReviewDiffWindow"/>, GitHub #138) and the reviewer pack diff
/// (<see cref="ReviewPackDiff"/>, GitHub #161) share. Each section is classified (<see cref="ReviewFileClassifier"/>) and
/// ordered: production code first, then tests, then config and docs, then snapshots, fixtures and generated files. Within a
/// rank, the more relevant file comes first when a relevance is given, then the larger change (added plus removed lines),
/// then git's order. When the diff does not fit, the summarised classes are shown as a count only, unless nothing else changed.
/// </summary>
public static class ReviewDiffRanking
{
    /// <summary>The sections, in their given order, classified; <paramref name="relevance"/> scores (path, section text).</summary>
    public static List<RankedDiffFile> Classify(IEnumerable<KeyValuePair<string, string>> sections, ReviewFileClassifier classifier,
        Func<string, string, double>? relevance = null) =>
        sections.Select((s, index) =>
        {
            var kind = classifier.Classify(s.Key);
            var (added, removed) = ReviewDiffWindow.ChangedLines(s.Value);
            return new RankedDiffFile(s.Key, s.Value, kind, ReviewFileClassifier.Rank(kind), added, removed, index)
            {
                Relevance = relevance?.Invoke(s.Key, s.Value) ?? 0,
            };
        }).ToList();

    /// <summary>Rank, then relevance, then the larger change, then git's order.</summary>
    public static List<RankedDiffFile> Order(IEnumerable<RankedDiffFile> files) =>
        files.OrderBy(f => f.Rank).ThenByDescending(f => f.Relevance).ThenByDescending(f => f.Changed).ThenBy(f => f.Index).ToList();

    /// <summary>Whether the summarised classes are shown as a count only: the diff does not fit and another class changed.</summary>
    public static bool Summarises(ReviewFileClassifier classifier, IEnumerable<RankedDiffFile> files, bool fits) =>
        !fits && files.Any(f => !classifier.IsSummarised(f.Class));

    /// <summary>"... (218 snapshot/fixture files changed, +218 -218 lines; summarised, not shown)" and a newline.</summary>
    public static string SummaryLine(ReviewFileClass kind, IReadOnlyCollection<RankedDiffFile> files, string? note = null) =>
        new StringBuilder().Append("... (").Append(files.Count.ToString(CultureInfo.InvariantCulture)).Append(' ')
            .Append(ReviewFileClassifier.Label(kind)).Append(' ').Append(DiffWindowClass.Noun(files.Count)).Append(" changed, +")
            .Append(files.Sum(f => (long)f.Added).ToString(CultureInfo.InvariantCulture)).Append(" -")
            .Append(files.Sum(f => (long)f.Removed).ToString(CultureInfo.InvariantCulture)).Append(" lines; summarised, not shown")
            .Append(note).Append(")\n").ToString();
}
