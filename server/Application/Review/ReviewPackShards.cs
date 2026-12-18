using System.Text;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #295: one reviewer group's share of the diff the shared prefix cut to headers or outlines: the whole sections of <see cref="Paths"/>,
/// <see cref="Chars"/> characters in all. <see cref="OverBudget"/> when a production file no group had room for was given to it anyway.
/// </summary>
public sealed record ReviewPackShard(string GroupKey, IReadOnlyList<string> Paths, long Chars, bool OverBudget);

/// <summary>
/// GitHub #295: when the diff does not fit the shared budget, the files cut to hunk headers are shared out among the reviewer groups, so each
/// changed production file is whole in at least one group's pack. A 518-file PR whose diff is about 579k tokens then costs about one copy of
/// the diff across all groups, where the whole diff in every pack would cost one copy per group.
/// </summary>
public static class ReviewPackShards
{
    /// <summary>
    /// GitHub #340: the pack span source of a group's shard. It is the group's own text, so the shared prompt prefix ends before it
    /// (<see cref="ReviewPromptPrefix.SharedEnd"/>); the shared section's own diff spans stay <c>diff</c>.
    /// </summary>
    public const string SpanSource = "diff-shard";

    /// <summary>
    /// Gives the whole section of each file <paramref name="packDiff"/> cut to hunk headers to one of <paramref name="groups"/> (by settings
    /// key, in order), each holding up to <paramref name="budgetChars"/>: production files first and the largest first, each to the group whose
    /// checks point at it most that has room (<c>Relevance</c> over 0), else to the group with the most room. A production file no group has
    /// room for still goes to the group with the most room, which runs over, so none is left unseen; a file of another class with no room
    /// stays as hunk headers. Empty when there are no groups or the budget is 0. Pure.
    /// </summary>
    public static IReadOnlyDictionary<string, ReviewPackShard> Assign(ReviewPackDiff packDiff,
        IReadOnlyList<(string Key, Func<string, string, double>? Relevance)> groups, int budgetChars)
    {
        var shards = new Dictionary<string, ReviewPackShard>(StringComparer.Ordinal);
        if (groups.Count == 0 || budgetChars <= 0)
            return shards;
        var used = groups.ToDictionary(g => g.Key, _ => 0L, StringComparer.Ordinal);
        var given = groups.ToDictionary(g => g.Key, _ => new List<string>(), StringComparer.Ordinal);
        // GitHub #327: an outlined added file is cut too; its share holds it whole.
        var files = packDiff.Files.Where(f => f.State is ReviewPackDiffState.Headers or ReviewPackDiffState.Outlined).DistinctBy(f => f.Path)
            .OrderBy(f => ReviewFileClassifier.Rank(f.Class)).ThenByDescending(f => f.Chars).ThenBy(f => f.Path, StringComparer.Ordinal);
        foreach (var file in files)
        {
            var section = packDiff.Sections.GetValueOrDefault(file.Path) ?? "";
            var size = section.Length;
            var ranked = groups.Select((g, index) => (g.Key, Index: index, Score: g.Relevance?.Invoke(file.Path, section) ?? 0,
                Room: budgetChars - used[g.Key])).ToList();
            var pick = ranked.Where(g => g.Score > 0 && g.Room >= size).OrderByDescending(g => g.Score).ThenByDescending(g => g.Room)
                    .ThenBy(g => g.Index).Select(g => g.Key).FirstOrDefault()
                ?? ranked.Where(g => g.Room >= size).OrderByDescending(g => g.Room).ThenBy(g => g.Index).Select(g => g.Key).FirstOrDefault()
                ?? (file.Class == ReviewFileClass.Production
                    ? ranked.OrderByDescending(g => g.Room).ThenBy(g => g.Index).First().Key
                    : null);
            if (pick is null)
                continue;
            used[pick] += size;
            given[pick].Add(file.Path);
        }

        var order = packDiff.Files.Select((f, i) => (f.Path, i)).GroupBy(f => f.Path, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().i, StringComparer.Ordinal);
        foreach (var (key, _) in groups)
        {
            if (given[key].Count > 0)
                shards[key] = new ReviewPackShard(key, given[key].OrderBy(p => order[p]).ToList(), used[key], used[key] > budgetChars);
        }

        return shards;
    }

    /// <summary>
    /// The packs summary line, or null when the shared diff cut no file to hunk headers: "253 of 253 files over the shared budget whole in
    /// 10 groups' packs (200 of 200 production)", with the groups that ran over their share to hold a production file.
    /// </summary>
    public static string? Describe(IEnumerable<ReviewPackShard> shards, ReviewPackDiff? packDiff)
    {
        var cut = packDiff?.Files.Where(f => f.State is ReviewPackDiffState.Headers or ReviewPackDiffState.Outlined).DistinctBy(f => f.Path).ToList() ?? [];
        if (cut.Count == 0)
            return null;
        var list = shards.ToList();
        var given = list.SelectMany(s => s.Paths).ToHashSet(StringComparer.Ordinal);
        var production = cut.Where(f => f.Class == ReviewFileClass.Production).ToList();
        var text = $"{given.Count} of {cut.Count} {(cut.Count == 1 ? "file" : "files")} over the shared budget whole in {list.Count} "
            + $"{(list.Count == 1 ? "group's pack" : "groups' packs")} ({production.Count(f => given.Contains(f.Path))} of {production.Count} production)";
        if (list.Count == 0)
        {
            var form = SharedForm(cut.Count(f => f.State == ReviewPackDiffState.Outlined), cut.Count);
            text += $"; PackShardTokenBudget is 0 or there is no reviewer group, so they are {form}";
        }
        var over = list.Count(s => s.OverBudget);
        if (over > 0)
            text += $"; {over} {(over == 1 ? "group runs" : "groups run")} over PackShardTokenBudget to hold a production file";
        return text;
    }

    /// <summary>The group's shard as a pack section: a heading, one line on what it is, and the files' whole diff sections in changed-file order.</summary>
    public static string Section(ReviewPackShard shard, ReviewPackDiff packDiff)
    {
        var form = SharedForm(shard.Paths.Count(packDiff.OutlinedPaths.Contains), shard.Paths.Count);
        var text = new StringBuilder().AppendLine().AppendLine("## Diff given to this group")
            .Append("The shared diff above shows these ").Append(shard.Paths.Count).Append(shard.Paths.Count == 1 ? " file" : " files")
            .Append(" as ").Append(form).Append("; here is their whole diff.");
        if (packDiff.OutlinedPaths.Count == 0)
            text.Append(" Other reviewer groups hold the whole diff of the other files cut to headers.");
        text.AppendLine();
        foreach (var path in shard.Paths)
            text.Append(packDiff.Sections.GetValueOrDefault(path) ?? "");
        return text.ToString();
    }

    private static string SharedForm(int outlined, int total) =>
        outlined == 0 ? "hunk headers only" : outlined == total ? "outlines" : "outlines or hunk headers";
}
