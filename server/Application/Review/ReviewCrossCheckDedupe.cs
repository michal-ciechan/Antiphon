using System.Text.RegularExpressions;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>A candidate folded into another by the cross-check dedupe, and why (GitHub #89).</summary>
public sealed record CrossCheckMerge(FindingCandidate Folded, FindingCandidate Into, string Reason);

/// <summary>
/// GitHub #89: collate collapses duplicates only when file, anchor and check all match, so two checks that find the same
/// defect post it twice. This pass merges candidates from different checks in the same file, within
/// <c>window</c> lines of each other, whose titles share at least <c>minOverlap</c> of their words. It keeps the more
/// severe (then more confident) one; GitHub #332: on a tie, the assigned check's finding over a check-less one, then a line in the
/// diff over one outside it. It unions the flags and notes the other checks on the kept body and in
/// <see cref="FindingCandidate.AlsoChecks"/> (so publish also keeps their check-level flags).
/// GitHub #224: the same title overlap also merges across one diff hunk, and across <c>wideWindow</c> lines when the
/// overlap reaches <c>highOverlap</c> (a method-sized span). <see cref="FoldSame"/> and <see cref="FoldVerifierDuplicates"/>
/// record the semantic pass and the verifier's duplicate verdict the same way. The completion itself is asked by collate.
/// CARD-2202: <see cref="OpenTwin"/> applies the same near rule against findings still open from an earlier round.
/// </summary>
public static partial class ReviewCrossCheckDedupe
{
    public const string AlsoRaisedBy = "_Also raised by: ";

    /// <summary>GitHub #224: the marker and request id of collate's cheap same-defect completion.</summary>
    public const string SemanticMarker = "Cross-check semantic dedupe";

    public const string SemanticRequestId = "cross-check-semantic";

    /// <summary>A semantic answer at or above this probability is the same defect.</summary>
    public const double SemanticSameAt = 0.5;

    [GeneratedRegex(@"[A-Za-z0-9_]+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    [GeneratedRegex(@"\b(?:same facts as|duplicates|duplicate of)\s+(C\d+)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DuplicateOf();

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "of", "in", "on", "to", "is", "are", "be", "and", "or", "for", "with", "when", "not", "no", "it", "its", "this",
        "that", "can", "may", "from", "by", "at", "as", "if", "but",
    };

    public static (IReadOnlyList<FindingCandidate> Kept, IReadOnlyList<CrossCheckMerge> Merged) Merge(IReadOnlyList<FindingCandidate> candidates,
        int window, double minOverlap, int wideWindow = 0, double highOverlap = 1)
    {
        if (window < 0 || candidates.Count < 2)
            return (candidates, []);

        var kept = new List<FindingCandidate>();
        var merged = new List<CrossCheckMerge>();
        var also = new Dictionary<int, List<FindingCandidate>>();
        foreach (var candidate in candidates.OrderByDescending(Strength))
        {
            var at = kept.FindIndex(k => Same(k, candidate, window, minOverlap, wideWindow, highOverlap));
            if (at < 0)
            {
                kept.Add(candidate);
                continue;
            }

            var into = kept[at];
            kept[at] = into with { Flags = into.Flags.Union(candidate.Flags).ToList() };
            (also.TryGetValue(at, out var list) ? list : also[at] = []).Add(candidate);
            merged.Add(new CrossCheckMerge(candidate, into,
                $"merged into {Source(into)} at {into.File}:{into.Line} ({Apart(into, candidate)}, similar title)"));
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
    public static ReviewFinding? OpenTwin(FindingCandidate candidate, IEnumerable<ReviewFinding> open, int window, double minOverlap,
        int wideWindow = 0, double highOverlap = 1) =>
        window < 0 ? null : open.FirstOrDefault(f => f.LineStart is { } line && Same(f.FilePath, f.CheckId ?? "none", line, f.Title, f.Hunk,
            candidate.File, candidate.Check, candidate.Line, candidate.Title, candidate.Hunk, window, minOverlap, wideWindow, highOverlap));

    /// <summary>
    /// GitHub #268: a finding the author deferred that the candidate restates: the same file, a similar title, and near it by the
    /// same line, hunk and wide-window rules as <see cref="OpenTwin"/>. Any check, the same one included: a deferred point raised again
    /// by its own check is the repeat this catches.
    /// </summary>
    public static ReviewFinding? DeferredTwin(FindingCandidate candidate, IEnumerable<ReviewFinding> deferred, int window, double minOverlap,
        int wideWindow = 0, double highOverlap = 1) =>
        window < 0 ? null : deferred.FirstOrDefault(f => f.LineStart is { } line
            && Near(f.FilePath, line, f.Title, f.Hunk, candidate.File, candidate.Line, candidate.Title, candidate.Hunk, window, minOverlap, wideWindow, highOverlap));

    /// <summary>
    /// GitHub #224: pairs in one file that the line, hunk and wide-window rules left unmerged, different checks (or two
    /// check-less findings from different groups). The closest titles come first. At most <paramref name="maxPairs"/>.
    /// GitHub #332: only pairs in one file, as the prompt asks; findings in different files are never folded by this pass.
    /// </summary>
    public static IReadOnlyList<(FindingCandidate A, FindingCandidate B)> UnmergedPairs(IReadOnlyList<FindingCandidate> candidates, int maxPairs = 16)
    {
        var pairs = new List<(FindingCandidate A, FindingCandidate B, double Overlap)>();
        for (var i = 0; i < candidates.Count; i++)
        {
            for (var j = i + 1; j < candidates.Count; j++)
            {
                var a = candidates[i];
                var b = candidates[j];
                if (!Eligible(a, b) || !string.Equals(a.File, b.File, StringComparison.Ordinal))
                    continue;
                pairs.Add((a, b, Overlap(a.Title, b.Title)));
            }
        }

        return pairs.OrderByDescending(p => p.Overlap).Take(maxPairs).Select(p => (p.A, p.B)).ToList();
    }

    /// <summary>The question name collate asks for one unmerged pair (<c>same_c1_c2</c>).</summary>
    public static string SemanticQuestion(FindingCandidate a, FindingCandidate b) =>
        $"same_{a.Cid.ToLowerInvariant()}_{b.Cid.ToLowerInvariant()}";

    /// <summary>
    /// GitHub #224: pairs whose completion answer is at least <see cref="SemanticSameAt"/>. An unusable document is no pairs.
    /// </summary>
    public static IReadOnlyList<(string A, string B)> ReadSamePairs(string? text, IReadOnlyList<(FindingCandidate A, FindingCandidate B)> asked)
    {
        if (asked.Count == 0 || string.IsNullOrWhiteSpace(text))
            return [];
        var questions = asked.Select(p => new AbfQuestion(SemanticQuestion(p.A, p.B), "noul", "Are these the same defect?", [])).ToList();
        var parsed = AbfParser.ParseDecisionResponse(text, new DecisionRequestDocument
        {
            RequestId = SemanticRequestId, State = "", Questions = questions,
        }, allowAnswerContinuation: true);
        if (parsed.Value is null)
            return [];
        var same = new List<(string A, string B)>();
        foreach (var pair in asked)
        {
            var answer = parsed.Value.Answer(SemanticQuestion(pair.A, pair.B));
            if (answer is { Refused: false, Probability: >= SemanticSameAt })
                same.Add((pair.A.Cid, pair.B.Cid));
        }

        return same;
    }

    /// <summary>
    /// GitHub #224: fold pairs a semantic answer called the same defect. The stronger finding is kept. Titles may share few words.
    /// </summary>
    public static (IReadOnlyList<FindingCandidate> Kept, IReadOnlyList<CrossCheckMerge> Merged) FoldSame(
        IReadOnlyList<FindingCandidate> candidates, IReadOnlyList<(string A, string B)> pairs) =>
        Fold(candidates, pairs.Select(p => (p.A, p.B, false)), "semantic similarity");

    /// <summary>
    /// GitHub #224: the candidate id a verifier reason names (<c>duplicates C3</c>, <c>duplicate of C3</c>, <c>same facts as C3</c>).
    /// </summary>
    public static string? NamedDuplicate(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return null;
        var match = DuplicateOf().Match(reason);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>
    /// GitHub #224: when the verifier names another kept candidate as the duplicate, fold this finding into that one and
    /// keep the higher severity. A reason that names a missing candidate is ignored.
    /// </summary>
    public static (IReadOnlyList<FindingCandidate> Kept, IReadOnlyList<CrossCheckMerge> Merged) FoldVerifierDuplicates(
        IReadOnlyList<FindingCandidate> candidates, IReadOnlyDictionary<string, ReviewVerification> assessments)
    {
        var named = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            if (!assessments.TryGetValue(candidate.Cid, out var assessment))
                continue;
            var target = NamedDuplicate(assessment.WorthReason) ?? NamedDuplicate(assessment.FactsReason);
            if (target is null || !candidates.Any(c => string.Equals(c.Cid, target, StringComparison.OrdinalIgnoreCase))
                || string.Equals(target, candidate.Cid, StringComparison.OrdinalIgnoreCase))
                continue;
            named[candidate.Cid] = target;
        }

        foreach (var (cid, target) in named.ToList())
        {
            if (!named.TryGetValue(target, out var back) || !string.Equals(back, cid, StringComparison.OrdinalIgnoreCase))
                continue;
            var a = candidates.First(c => string.Equals(c.Cid, cid, StringComparison.OrdinalIgnoreCase));
            var b = candidates.First(c => string.Equals(c.Cid, target, StringComparison.OrdinalIgnoreCase));
            if ((a.Severity, a.Confidence).CompareTo((b.Severity, b.Confidence)) > 0)
                named.Remove(cid);
            else
                named.Remove(target);
        }

        return Fold(candidates, named.Select(kv => (kv.Value, kv.Key, true)), null);
    }

    /// <summary>
    /// CARD-2203: a check-less (<c>none</c>) finding is identified by its reviewer group, so two from different groups can
    /// merge; two from one group, like two of one check, are left to collate's exact-anchor rule.
    /// </summary>
    private static bool Same(FindingCandidate a, FindingCandidate b, int window, double minOverlap, int wideWindow, double highOverlap) =>
        Eligible(a, b) && Near(a.File, a.Line, a.Title, a.Hunk, b.File, b.Line, b.Title, b.Hunk, window, minOverlap, wideWindow, highOverlap);

    private static bool Eligible(FindingCandidate a, FindingCandidate b) =>
        !string.Equals(a.Check, b.Check, StringComparison.OrdinalIgnoreCase)
        || IsNone(a.Check) && !string.Equals(a.Group, b.Group, StringComparison.Ordinal);

    private static bool Same(string fileA, string checkA, int lineA, string titleA, string? hunkA, string fileB, string checkB, int lineB, string titleB,
        string? hunkB, int window, double minOverlap, int wideWindow, double highOverlap) =>
        !string.Equals(checkA, checkB, StringComparison.OrdinalIgnoreCase)
        && Near(fileA, lineA, titleA, hunkA, fileB, lineB, titleB, hunkB, window, minOverlap, wideWindow, highOverlap);

    /// <summary>
    /// Same file and similar title, and either within the ordinary window, in one diff hunk, or within the wide window
    /// when the title overlap is high (GitHub #224).
    /// </summary>
    private static bool Near(string fileA, int lineA, string titleA, string? hunkA, string fileB, int lineB, string titleB, string? hunkB,
        int window, double minOverlap, int wideWindow, double highOverlap)
    {
        if (!string.Equals(fileA, fileB, StringComparison.Ordinal))
            return false;
        var overlap = Overlap(titleA, titleB);
        if (overlap < minOverlap)
            return false;
        if (Math.Abs(lineA - lineB) <= window)
            return true;
        var header = HunkKey(hunkA);
        if (header is not null && string.Equals(header, HunkKey(hunkB), StringComparison.Ordinal))
            return true;
        return wideWindow > window && overlap >= highOverlap && Math.Abs(lineA - lineB) <= wideWindow;
    }

    /// <summary>The <c>@@</c> header of a located hunk, or null when the candidate has no diff hunk.</summary>
    private static string? HunkKey(string? hunk)
    {
        if (string.IsNullOrWhiteSpace(hunk))
            return null;
        var line = hunk.TrimStart();
        var end = line.IndexOf('\n');
        var first = (end < 0 ? line : line[..end]).Trim();
        return first.StartsWith("@@", StringComparison.Ordinal) ? first : null;
    }

    /// <summary>
    /// Fold <c>(into or A, folded or B, raise severity)</c>. When <c>raise</c> is false the stronger finding is kept
    /// (semantic). When it is true the named candidate is kept and its severity is raised to the higher of the two (verifier).
    /// </summary>
    private static (IReadOnlyList<FindingCandidate> Kept, IReadOnlyList<CrossCheckMerge> Merged) Fold(
        IReadOnlyList<FindingCandidate> candidates, IEnumerable<(string IntoOrA, string FoldOrB, bool RaiseSeverity)> pairs, string? because)
    {
        var current = candidates.ToDictionary(c => c.Cid, StringComparer.OrdinalIgnoreCase);
        var parent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<CrossCheckMerge>();

        string Root(string cid)
        {
            while (parent.TryGetValue(cid, out var next))
                cid = next;
            return cid;
        }

        foreach (var (leftId, rightId, raise) in pairs)
        {
            if (!current.ContainsKey(leftId) || !current.ContainsKey(rightId))
                continue;
            var intoId = Root(leftId);
            var foldId = Root(rightId);
            if (string.Equals(intoId, foldId, StringComparison.OrdinalIgnoreCase))
                continue;
            var left = current[intoId];
            var right = current[foldId];
            FindingCandidate into;
            FindingCandidate folded;
            // GitHub #332: a tie keeps the assigned check's finding (then the one in the diff), not the pair's first member.
            if (!raise && Strength(right).CompareTo(Strength(left)) > 0)
                (into, folded) = (right, left);
            else
                (into, folded) = (left, right);
            var noted = Note(into, folded, raise);
            current[into.Cid] = noted;
            parent[folded.Cid] = into.Cid;
            removed.Add(folded.Cid);
            var why = because ?? $"verifier: duplicate of {folded.Cid}";
            merged.Add(new CrossCheckMerge(folded, noted,
                $"merged into {Source(noted)} at {noted.File}:{noted.Line} ({Apart(noted, folded)}, {why})"));
        }

        return (candidates.Where(c => !removed.Contains(c.Cid)).Select(c => current[c.Cid]).ToList(), merged);
    }

    private static FindingCandidate Note(FindingCandidate into, FindingCandidate folded, bool raiseSeverity)
    {
        if (raiseSeverity && folded.Severity > into.Severity)
            into = into with { Severity = folded.Severity, Confidence = folded.Confidence };
        var checks = (into.AlsoChecks ?? []).Concat(folded.AlsoChecks ?? []).Append(folded.Check)
            .Where(c => !IsNone(c)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return into with
        {
            Flags = into.Flags.Union(folded.Flags).ToList(),
            AlsoChecks = checks.Count == 0 ? into.AlsoChecks : checks,
            Body = WithAlsoRaised(into.Body, RaisedNames(folded)),
        };
    }

    private static IEnumerable<string> RaisedNames(FindingCandidate candidate)
    {
        yield return Source(candidate);
        var at = candidate.Body.LastIndexOf(AlsoRaisedBy, StringComparison.Ordinal);
        if (at < 0)
            yield break;
        var line = candidate.Body[at..];
        var newline = line.IndexOf('\n');
        if (newline >= 0)
            line = line[..newline];
        var names = line[AlsoRaisedBy.Length..];
        if (names.EndsWith("._", StringComparison.Ordinal))
            names = names[..^2];
        foreach (var name in names.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            yield return name;
    }

    private static string WithAlsoRaised(string body, IEnumerable<string> names)
    {
        var extra = names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (extra.Count == 0)
            return body;
        var at = body.LastIndexOf(AlsoRaisedBy, StringComparison.Ordinal);
        if (at >= 0 && body.IndexOf('\n', at) < 0)
        {
            var existing = body[(at + AlsoRaisedBy.Length)..];
            if (existing.EndsWith("._", StringComparison.Ordinal))
                existing = existing[..^2];
            var all = existing.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Concat(extra).Distinct(StringComparer.OrdinalIgnoreCase);
            return body[..at] + AlsoRaisedBy + string.Join(", ", all) + "._";
        }

        return body.TrimEnd() + "\n\n" + AlsoRaisedBy + string.Join(", ", extra) + "._";
    }

    private static bool IsNone(string check) => string.Equals(check, "none", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// GitHub #332: which of two copies of one defect is kept: the more severe, then the more confident, then the assigned check's over a
    /// check-less one, then the one on a line in the diff.
    /// </summary>
    internal static (ReviewSeverity Severity, double Confidence, bool Assigned, bool InDiff) Strength(FindingCandidate candidate) =>
        (candidate.Severity, candidate.Confidence, !IsNone(candidate.Check), candidate.InDiff);

    /// <summary>GitHub #332: where the folded copy was: "same file, 12 lines apart", or "another file" (a verifier's duplicate may be).</summary>
    private static string Apart(FindingCandidate into, FindingCandidate folded) =>
        string.Equals(into.File, folded.File, StringComparison.Ordinal)
            ? $"same file, {Math.Abs(into.Line - folded.Line)} lines apart"
            : $"another file, {folded.File}:{folded.Line}";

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
