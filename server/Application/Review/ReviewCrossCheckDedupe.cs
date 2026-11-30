using System.Text.RegularExpressions;
using Antiphon.Server.Application.Review.Execution;

namespace Antiphon.Server.Application.Review;

/// <summary>A candidate folded into another by the cross-check dedupe, and why (GitHub #89).</summary>
public sealed record CrossCheckMerge(FindingCandidate Folded, FindingCandidate Into, string Reason);

/// <summary>
/// GitHub #89: collate collapses duplicates only when file, anchor and check all match, so two checks that find the same
/// defect post it twice. This pass merges candidates from different checks in the same file, within
/// <c>window</c> lines of each other, whose titles share at least <c>minOverlap</c> of their words. It keeps the more
/// severe (then more confident) one, unions the flags and notes the other checks on the kept body. Rules only, no model.
/// </summary>
public static partial class ReviewCrossCheckDedupe
{
    public const string AlsoRaisedBy = "_Also raised by: ";

    [GeneratedRegex(@"[A-Za-z0-9_]+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "of", "in", "on", "to", "is", "are", "be", "and", "or", "for", "with", "when", "not", "no", "it", "its", "this",
        "that", "can", "may", "from", "by", "at", "as", "if", "but",
    };

    public static (IReadOnlyList<FindingCandidate> Kept, IReadOnlyList<CrossCheckMerge> Merged) Merge(IReadOnlyList<FindingCandidate> candidates,
        int window, double minOverlap)
    {
        if (window < 0 || candidates.Count < 2)
            return (candidates, []);

        var kept = new List<FindingCandidate>();
        var merged = new List<CrossCheckMerge>();
        var also = new Dictionary<int, List<string>>();
        foreach (var candidate in candidates.OrderByDescending(c => c.Severity).ThenByDescending(c => c.Confidence))
        {
            var at = kept.FindIndex(k => Same(k, candidate, window, minOverlap));
            if (at < 0)
            {
                kept.Add(candidate);
                continue;
            }

            var into = kept[at];
            kept[at] = into with { Flags = into.Flags.Union(candidate.Flags).ToList() };
            (also.TryGetValue(at, out var list) ? list : also[at] = []).Add(candidate.Check);
            merged.Add(new CrossCheckMerge(candidate, into,
                $"merged into {into.Check} at {into.File}:{into.Line} (same file, {Math.Abs(into.Line - candidate.Line)} lines apart, similar title)"));
        }

        for (var i = 0; i < kept.Count; i++)
        {
            if (also.TryGetValue(i, out var checks))
                kept[i] = kept[i] with { Body = kept[i].Body.TrimEnd() + "\n\n" + AlsoRaisedBy + string.Join(", ", checks.Distinct(StringComparer.OrdinalIgnoreCase)) + "._" };
        }

        // Keep collate's original order for the kept candidates.
        var order = candidates.Select((c, i) => (c, i)).ToDictionary(p => (p.c.File, p.c.Line, p.c.Check, p.c.Anchor), p => p.i);
        return (kept.OrderBy(k => order.GetValueOrDefault((k.File, k.Line, k.Check, k.Anchor), int.MaxValue)).ToList(), merged);
    }

    private static bool Same(FindingCandidate a, FindingCandidate b, int window, double minOverlap) =>
        string.Equals(a.File, b.File, StringComparison.Ordinal)
        && !string.Equals(a.Check, b.Check, StringComparison.OrdinalIgnoreCase)
        && Math.Abs(a.Line - b.Line) <= window
        && Overlap(a.Title, b.Title) >= minOverlap;

    /// <summary>Shared words over the smaller title's words, ignoring stop words and case.</summary>
    public static double Overlap(string a, string b)
    {
        var x = Words(a);
        var y = Words(b);
        if (x.Count == 0 || y.Count == 0)
            return 0;
        return (double)x.Intersect(y).Count() / Math.Min(x.Count, y.Count);
    }

    private static HashSet<string> Words(string text) =>
        Word().Matches(text).Select(m => m.Value.ToLowerInvariant()).Where(w => !StopWords.Contains(w)).ToHashSet();
}
