using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// GitHub #295: changed files a capped step did not check: how many, the cap, and the first <see cref="ReviewDiffCoverage.MaxListed"/>
/// of them in the step's order.
/// </summary>
public sealed record ReviewNotChecked(int Files, int Cap, IReadOnlyList<string> Paths);

/// <summary>GitHub #295: one capped step's files not checked, with the policy key that sets its cap.</summary>
public sealed record ReviewCoverageSkip(string Step, string CapKey, int Files, int Cap, IReadOnlyList<string> Paths);

/// <summary>
/// GitHub #327: what one real reviewer group saw of the changed files: whole in its pack (the shared diff and its own share), opened, the
/// files its checks point at that the shared diff left out (<see cref="Relevant"/>) and those it neither had whole nor opened
/// (<see cref="RelevantUnseen"/>, listed in <see cref="UnseenPaths"/>), its pack's size and its share's, in estimated tokens.
/// </summary>
public sealed record ReviewGroupCoverage(string GroupKey, int Whole, int Opened, int Relevant, int RelevantUnseen, int PackTokens, int ShardTokens)
{
    public IReadOnlyList<string> UnseenPaths { get; init; } = [];
}

/// <summary>
/// GitHub #295: what the reviewers of an iteration saw of its changed files: whole in some group's pack (the shared diff or a group's
/// share of it), hunk headers only, opened by a reviewer, and seen by none (neither whole in a pack nor opened). A run whose changed
/// production files went unseen is flagged, and <c>HumanRequiredWhenProductionUnseen</c> asks a person to approve it. Also the changed
/// files the capped conventions and regex steps did not check.
/// </summary>
public sealed record ReviewDiffCoverage(int Iteration, int Changed, int Whole, int HeadersOnly, int Opened, int Unseen, int ProductionUnseen)
{
    /// <summary>The most paths a list of the coverage names.</summary>
    public const int MaxListed = 50;

    /// <summary>The most unseen production paths the summary comment names.</summary>
    public const int MaxInSummary = 10;

    /// <summary>
    /// The changed production files no reviewer saw, in changed-file order; GitHub #327: all of them (up to <see cref="MaxNoDiffPaths"/>), so
    /// the run page lists them complete; the summary comment names the first <see cref="MaxInSummary"/>.
    /// </summary>
    public IReadOnlyList<string> UnseenProduction { get; init; } = [];

    /// <summary>GitHub #327: the added files the shared diff showed as outlines (counted in neither <see cref="Whole"/> nor <see cref="HeadersOnly"/>).</summary>
    public int Outlined { get; init; }

    /// <summary>GitHub #327: per real reviewer group, what it saw; empty for coverage measured before GitHub #327.</summary>
    public IReadOnlyList<ReviewGroupCoverage> Groups { get; init; } = [];

    /// <summary>GitHub #327: the shared diff's budget and what its whole sections used, in estimated tokens; null before GitHub #327.</summary>
    public int? DiffBudgetTokens { get; init; }

    public int? DiffTokens { get; init; }

    /// <summary>GitHub #327: the pack tier the change fell in (its <c>MinChangedTokens</c>), and the change's size; null when no tier applied.</summary>
    public int? PackTier { get; init; }

    public long? ChangedTokens { get; init; }

    /// <summary>The capped steps' files not checked; empty when every step checked every file.</summary>
    public IReadOnlyList<ReviewCoverageSkip> Skipped { get; init; } = [];

    /// <summary>
    /// GitHub #296: the changed files with added or removed lines the diff has no text for (a refused diff, or a patch the host left out);
    /// a finding on one cannot be placed on a diff line.
    /// </summary>
    public int NoDiffText { get; init; }

    /// <summary>GitHub #296: those files, in changed-file order, the first <see cref="MaxNoDiffPaths"/>; placement reasons read them.</summary>
    public IReadOnlyList<string> NoDiffTextPaths { get; init; } = [];

    /// <summary>GitHub #296: where the diff came from when the host refused it (<see cref="ReviewDiffSources"/>); null for the usual source.</summary>
    public string? DiffSource { get; init; }

    /// <summary>GitHub #296: the iteration's findings on files the diff has no text for, which publish places without diff data.</summary>
    public int FindingsWithoutDiff { get; init; }

    /// <summary>The most paths <see cref="NoDiffTextPaths"/> holds (GitHub lists at most 3,000 changed files).</summary>
    public const int MaxNoDiffPaths = 3_000;

    /// <summary>
    /// Whether some changed file was not whole in any pack, a capped step skipped some, or the host refused the diff: the summary comment
    /// then says so.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Partial => HeadersOnly > 0 || Outlined > 0 || Skipped.Count > 0 || NoDiffText > 0 || DiffSource is not null;

    /// <summary>
    /// Counts the coverage of <paramref name="changed"/> (path and file class, in changed-file order). <paramref name="outlined"/> (GitHub
    /// #327): the added files the shared diff outlined. Pure.
    /// </summary>
    public static ReviewDiffCoverage Measure(int iteration, IReadOnlyList<(string Path, ReviewFileClass Class)> changed, IReadOnlySet<string> whole,
        IReadOnlySet<string> opened, IReadOnlyList<ReviewCoverageSkip> skipped, IReadOnlySet<string>? outlined = null)
    {
        var files = changed.DistinctBy(c => c.Path, StringComparer.Ordinal).ToList();
        var wholeCount = files.Count(f => whole.Contains(f.Path));
        var outlinedCount = outlined is null ? 0 : files.Count(f => !whole.Contains(f.Path) && outlined.Contains(f.Path));
        var unseen = files.Where(f => !whole.Contains(f.Path) && !opened.Contains(f.Path)).ToList();
        var production = unseen.Where(f => f.Class == ReviewFileClass.Production).Select(f => f.Path).ToList();
        return new(iteration, files.Count, wholeCount, files.Count - wholeCount - outlinedCount, files.Count(f => opened.Contains(f.Path)), unseen.Count,
            production.Count)
        {
            UnseenProduction = production.Take(MaxNoDiffPaths).ToList(),
            Skipped = skipped,
            Outlined = outlinedCount,
        };
    }

    /// <summary>
    /// GitHub #327: each real group's coverage: whole is the shared diff's whole files and the group's own share, opened its reviewer's
    /// reads, relevant the left-out files its checks point at. Pure.
    /// </summary>
    public static IReadOnlyList<ReviewGroupCoverage> MeasureGroups(IReadOnlySet<string> changed, IReadOnlySet<string> sharedWhole,
        IReadOnlyList<(string GroupKey, int PackTokens)> packs, IReadOnlyList<ReviewPackShard> shards, IReadOnlyList<ReviewPackGroupFiles> relevant,
        IReadOnlyList<ReviewContextRead> reads, IReadOnlyList<ReviewGroup>? groups = null)
    {
        // Only the shard is shared with the original. A replica has its own checks, reads and pack estimate.
        var settingsKeys = (groups ?? []).GroupBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().SettingsGroupKey, StringComparer.Ordinal);
        var shares = shards.ToLookup(s => s.GroupKey, StringComparer.Ordinal);
        var files = relevant.ToLookup(r => r.GroupKey, StringComparer.Ordinal);
        var positiveReads = reads.Where(r => r.Reads > 0 && changed.Contains(r.Path)).ToLookup(r => r.GroupKey, r => r.Path, StringComparer.Ordinal);
        var result = new List<ReviewGroupCoverage>();
        foreach (var (key, tokens) in packs)
        {
            var settingsKey = settingsKeys.GetValueOrDefault(key, key);
            var share = shares[settingsKey].FirstOrDefault();
            var whole = sharedWhole.Concat(share?.Paths ?? []).Where(changed.Contains).ToHashSet(StringComparer.Ordinal);
            var opened = positiveReads[key].ToHashSet(StringComparer.Ordinal);
            var pointed = files[key].FirstOrDefault()?.Relevant ?? [];
            var unseen = pointed.Where(p => !whole.Contains(p) && !opened.Contains(p)).ToList();
            result.Add(new(key, whole.Count, opened.Count, pointed.Count, unseen.Count, tokens, (int)Math.Min((share?.Chars ?? 0) / 4, int.MaxValue))
            {
                UnseenPaths = unseen,
            });
        }

        return result;
    }

    /// <summary>
    /// The coverage in one line: "518 changed files: 500 whole in a reviewer's pack, 18 hunk headers only, 6 opened by a reviewer;
    /// 12 no reviewer saw (3 production)", then each capped step's files not checked.
    /// </summary>
    public string Describe()
    {
        var text = $"{Changed} changed {Files(Changed)}: {Whole} whole in a reviewer's pack, " + (Outlined > 0 ? $"{Outlined} outlined, " : "")
            + $"{HeadersOnly} hunk headers only, {Opened} opened by a reviewer; "
            + (Unseen == 0 ? "every one seen" : $"{Unseen} no reviewer saw ({ProductionUnseen} production)");
        if (DiffSource == ReviewDiffSources.None)
            text += "; the code host gave no diff (refused as too large)";
        else if (ReviewDiffSources.Note(DiffSource) is { } note)
            text += $"; diff read {note}";
        if (NoDiffText > 0)
            text += $"; {NoDiffText} changed {Files(NoDiffText)} had no diff text"
                + (FindingsWithoutDiff > 0 ? $", {FindingsWithoutDiff} {(FindingsWithoutDiff == 1 ? "finding" : "findings")} on them placed without diff data" : "");
        foreach (var skip in Skipped)
            text += $"; {skip.Step} did not check {skip.Files} {Files(skip.Files)} over the cap of {skip.Cap} ({skip.CapKey})";
        return text;
    }

    /// <summary>
    /// GitHub #327: each group in one clause: "security: 8 whole, 6 opened, 2 of 10 pointed-at files unseen, 31,000 pack tokens", then the
    /// shared diff's use of its budget.
    /// </summary>
    public string DescribeGroups()
    {
        var text = string.Join("; ", Groups.Select(g => $"{g.GroupKey}: {g.Whole} whole, {g.Opened} opened, {g.RelevantUnseen} of {g.Relevant} pointed-at "
            + $"{Files(g.Relevant)} unseen, {g.PackTokens.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} pack tokens"
            + (g.ShardTokens > 0 ? $" ({g.ShardTokens.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} in its share)" : "")));
        if (DiffBudgetTokens is { } budget)
            text += $"; the shared diff used {(DiffTokens ?? 0).ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} of "
                + $"{budget.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} tokens"
                + (PackTier is { } tier ? $" (pack tier {tier.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)}+)" : "");
        return text;
    }

    /// <summary>
    /// The partial coverage paragraph with up to <see cref="MaxInSummary"/> unseen production paths, and a collapsed table
    /// whenever group measurements exist. In compact mode protect free text before adding the table's own fold.
    /// The bounded fallback supplies the UTF-8 bytes available beyond the all-groups-omitted notice.
    /// </summary>
    public string? SummaryLine(string newline, bool compact = false, int? extraGroupBytes = null)
    {
        if (!Partial && Groups.Count == 0)
            return null;
        string Display(string value) => compact ? ReviewCompactSummary.Inert(value) : value;
        var text = "";
        if (Partial)
        {
            text = $"**Diff coverage:** {Display(Describe())}.";
            if (UnseenProduction.Count > 0)
            {
                var paths = UnseenProduction.Take(MaxInSummary).Select(p => $"`{Display(p.Replace("`", "'"))}`");
                text += $"{newline}Production files no reviewer saw: {string.Join(", ", paths)}";
                text += ProductionUnseen > MaxInSummary ? $" and {ProductionUnseen - MaxInSummary} more." : ".";
            }
        }

        // GitHub #327: per reviewer group, collapsed: what each saw, what its checks pointed at that it did not see, and its pack's size.
        if (Groups.Count > 0)
        {
            if (text.Length > 0)
                text += newline + newline;
            static string Omitted(int count) => $"{count} reviewer {(count == 1 ? "group" : "groups")} omitted. See the run page for full coverage.";
            if (extraGroupBytes is <= 0)
                return text + Omitted(Groups.Count);

            var header = $"<details><summary>Coverage per reviewer group</summary>{newline}{newline}"
                + $"| Group | Whole | Opened | Pointed at, unseen | Pack tokens |{newline}|---|---:|---:|---:|---:|{newline}";
            var footer = "";
            if (DiffBudgetTokens is { } budget)
                footer = $"{newline}The shared diff used {(DiffTokens ?? 0).ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} of its "
                    + $"{budget.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)}-token budget"
                    + (PackTier is { } tier ? $" (the pack tier for changes of {tier.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} tokens or more)" : "")
                    + ".";
            footer += $"{newline}{newline}</details>";

            // The reserved notice can only shrink as rows fit. Keep its blank line and the closing fold intact.
            var remaining = (extraGroupBytes ?? int.MaxValue) - Encoding.UTF8.GetByteCount(header + newline + newline + footer);
            var table = new StringBuilder(header);
            var shown = 0;
            foreach (var group in Groups)
            {
                var row = $"| `{Display(group.GroupKey.Replace("`", "'").Replace("|", "/"))}` | {group.Whole} | {group.Opened} | {group.RelevantUnseen} of {group.Relevant} | "
                    + $"{group.PackTokens.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} |{newline}";
                remaining -= Encoding.UTF8.GetByteCount(row);
                if (remaining < 0)
                    break;
                table.Append(row);
                shown++;
            }
            if (shown == 0)
                return text + Omitted(Groups.Count);
            if (shown < Groups.Count)
                table.Append(newline).Append(Omitted(Groups.Count - shown)).Append(newline);
            text += table.Append(footer).ToString();
        }

        return text;
    }

    /// <summary>The run warning for changed production files no reviewer saw; null when there are none.</summary>
    public string? Warning() => ProductionUnseen == 0 ? null
        : $"{ProductionUnseen} changed production {Files(ProductionUnseen)} no reviewer saw whole or opened: "
          + string.Join(", ", UnseenProduction.Take(MaxInSummary)) + (ProductionUnseen > MaxInSummary ? $" and {ProductionUnseen - MaxInSummary} more" : "");

    /// <summary>The latest iteration's coverage from its collate output; null when no collate measured one.</summary>
    public static ReviewDiffCoverage? Of(ReviewRun run) =>
        run.Nodes.Where(n => n.OutputJson is { } json && json.Contains("\"diffCoverage\"", StringComparison.Ordinal))
            .OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence)
            .Select(n => Read(n.OutputJson)).FirstOrDefault(c => c is not null);

    /// <summary>
    /// Measures the iteration's coverage at collate: null when the packs carried no shared diff (per-check packs, or a prefix from a
    /// state template, which keeps no pack ledger). <paramref name="reads"/> are the reviewers' file reads; a shadow group's do not count.
    /// <paramref name="findingFiles"/> are the iteration's findings' files (GitHub #296).
    /// </summary>
    internal static async Task<ReviewDiffCoverage?> MeasureAsync(ReviewWalk walk, IReadOnlyList<ReviewContextRead> reads, IReadOnlySet<string> shadowKeys,
        IReadOnlyList<ReviewGroup> reviewerGroups, IEnumerable<string> findingFiles, CancellationToken ct)
    {
        var packs = ReviewWalk.Output<PacksOutput>(walk.LatestOf(Workflows.ReviewWorkflowSteps.BuildPacks));
        if (packs is null || packs.Mode != ReviewPackContextMode.Diff || packs.LedgerIncluded + packs.LedgerExcluded == 0)
            return null;
        var scope = await walk.ScopeAsync(ct);
        var sharedWhole = (await walk.Store.DiffLedgerPathsAsync(walk.Key, walk.Iteration.Iteration, ct)).ToHashSet(StringComparer.Ordinal);
        var whole = new HashSet<string>(sharedWhole, StringComparer.Ordinal);
        foreach (var shard in packs.Shards ?? [])
            whole.UnionWith(shard.Paths);
        var opened = reads.Where(r => r.Reads > 0 && !shadowKeys.Contains(r.GroupKey)).Select(r => r.Path).ToHashSet(StringComparer.Ordinal);
        var classifier = walk.Services.GetService<ReviewFileClassifier>() ?? ReviewFileClassifier.Default;
        var skipped = new List<ReviewCoverageSkip>();
        if (ReviewWalk.Output<ReviewerOutput>(walk.LatestOf(ReviewFileConventions.Step))?.NotChecked is { Files: > 0 } conventions)
            skipped.Add(new("file conventions", "FileConventions:MaxFiles", conventions.Files, conventions.Cap, conventions.Paths));
        if (ReviewWalk.Output<ReviewerOutput>(walk.LatestOf(ReviewRegexChecks.Step))?.NotChecked is { Files: > 0 } regex)
            skipped.Add(new("regex checks", "RegexMaxFiles", regex.Files, regex.Cap, regex.Paths));
        // GitHub #296: the changed files the diff has no text for, where it came from, and the findings on those files.
        var noText = ReviewDiffSources.WithoutText(scope.Files, ReviewDiffAnchors.Sections(await walk.DiffAsync(scope, ct)));
        var noTextSet = noText.ToHashSet(StringComparer.Ordinal);
        var source = walk.DiffSourceOf(scope.Range);
        var changed = scope.Files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        // GitHub #327: per real group (shadow groups do not count), from the packs' record of each group's share and pointed-at files.
        var groups = packs.GroupFiles is null ? []
            : MeasureGroups(changed, sharedWhole, packs.Packs.Where(p => !shadowKeys.Contains(p.Group)).Select(p => (p.Group, p.Tokens)).ToList(),
                packs.Shards ?? [], packs.GroupFiles, reads, reviewerGroups);
        return Measure(walk.Iteration.Iteration, scope.Files.Select(f => (f.Path, classifier.Classify(f.Path))).ToList(), whole, opened, skipped,
            packs.Outlined?.ToHashSet(StringComparer.Ordinal)) with
        {
            NoDiffText = noText.Count,
            NoDiffTextPaths = noText.Take(MaxNoDiffPaths).ToList(),
            DiffSource = ReviewDiffSources.Refused(source) ? source : null,
            FindingsWithoutDiff = findingFiles.Count(noTextSet.Contains),
            Groups = groups,
            DiffBudgetTokens = packs.Budget?.DiffTokens,
            DiffTokens = packs.DiffTokens,
            PackTier = packs.Budget?.Tier,
            ChangedTokens = packs.Budget?.ChangedTokens,
        };
    }

    private static string Files(int count) => count == 1 ? "file" : "files";

    private sealed record Stored(ReviewDiffCoverage? DiffCoverage);

    private static ReviewDiffCoverage? Read(string? json)
    {
        try
        {
            return json is null ? null : JsonSerializer.Deserialize<Stored>(json, ReviewWalk.Json)?.DiffCoverage;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
