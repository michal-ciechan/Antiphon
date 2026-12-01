using System.Text.RegularExpressions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review;

/// <summary>A candidate folded into another by the cross-check dedupe, and why (GitHub #89).</summary>
public sealed record CrossCheckMerge(FindingCandidate Folded, FindingCandidate Into, string Reason);

/// <summary>
/// GitHub #89: collate collapses duplicates only when file, anchor and check all match, so two checks that find the same
/// defect post it twice. This pass merges candidates from different checks in the same file, within
/// <c>window</c> lines of each other, whose titles share at least <c>minOverlap</c> of their words. It keeps the more
/// severe (then more confident) one, unions the flags and notes the other checks on the kept body and in
/// <see cref="FindingCandidate.AlsoChecks"/> (so publish also keeps their check-level flags). Rules only, no model.
/// CARD-2202: <see cref="OpenTwin"/> applies the same rule against findings still open from an earlier round.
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
        var also = new Dictionary<int, List<FindingCandidate>>();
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
            (also.TryGetValue(at, out var list) ? list : also[at] = []).Add(candidate);
            merged.Add(new CrossCheckMerge(candidate, into,
                $"merged into {Source(into)} at {into.File}:{into.Line} (same file, {Math.Abs(into.Line - candidate.Line)} lines apart, similar title)"));
        }

        for (var i = 0; i < kept.Count; i++)
        {
            if (also.TryGetValue(i, out var folded))
            {
                var names = folded.Select(Source).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var checks = folded.Select(c => c.Check).Where(c => !IsNone(c)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                kept[i] = kept[i] with { Body = kept[i].Body.TrimEnd() + "\n\n" + AlsoRaisedBy + string.Join(", ", names) + "._", AlsoChecks = checks };
            }
        }

        // Keep collate's original order for the kept candidates.
        var order = candidates.Select((c, i) => (c, i)).ToDictionary(p => (p.c.File, p.c.Line, p.c.Check, p.c.Anchor), p => p.i);
        return (kept.OrderBy(k => order.GetValueOrDefault((k.File, k.Line, k.Check, k.Anchor), int.MaxValue)).ToList(), merged);
    }

    /// <summary>
    /// CARD-2202: the open finding a candidate is another check's copy of (same file, different check, within
    /// <paramref name="window"/> lines, similar title), or null. A re-review then drops the candidate instead of posting the
    /// defect a second time; collate only merges candidates of the current iteration. -1 turns it off, as for the merge.
    /// </summary>
    public static ReviewFinding? OpenTwin(FindingCandidate candidate, IEnumerable<ReviewFinding> open, int window, double minOverlap) =>
        window < 0 ? null : open.FirstOrDefault(f => f.LineStart is { } line && Same(f.FilePath, f.CheckId ?? "none", line, f.Title,
            candidate.File, candidate.Check, candidate.Line, candidate.Title, window, minOverlap));

    /// <summary>
    /// CARD-2203: a check-less (<c>none</c>) finding is identified by its reviewer group, so two from different groups can
    /// merge; two from one group, like two of one check, are left to collate's exact-anchor rule.
    /// </summary>
    private static bool Same(FindingCandidate a, FindingCandidate b, int window, double minOverlap) =>
        (!string.Equals(a.Check, b.Check, StringComparison.OrdinalIgnoreCase) || IsNone(a.Check) && !string.Equals(a.Group, b.Group, StringComparison.Ordinal))
        && Near(a.File, a.Line, a.Title, b.File, b.Line, b.Title, window, minOverlap);

    private static bool Same(string fileA, string checkA, int lineA, string titleA, string fileB, string checkB, int lineB, string titleB,
        int window, double minOverlap) =>
        !string.Equals(checkA, checkB, StringComparison.OrdinalIgnoreCase) && Near(fileA, lineA, titleA, fileB, lineB, titleB, window, minOverlap);

    private static bool Near(string fileA, int lineA, string titleA, string fileB, int lineB, string titleB, int window, double minOverlap) =>
        string.Equals(fileA, fileB, StringComparison.Ordinal)
        && Math.Abs(lineA - lineB) <= window
        && Overlap(titleA, titleB) >= minOverlap;

    private static bool IsNone(string check) => string.Equals(check, "none", StringComparison.OrdinalIgnoreCase);

    /// <summary>The check a candidate came from, or for a check-less one its reviewer group (CARD-2203).</summary>
    private static string Source(FindingCandidate c) => IsNone(c.Check) ? $"{c.Group} (no check)" : c.Check;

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
