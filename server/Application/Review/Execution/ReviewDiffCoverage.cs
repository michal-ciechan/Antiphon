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

    /// <summary>The changed production files no reviewer saw, in changed-file order, the first <see cref="MaxListed"/>.</summary>
    public IReadOnlyList<string> UnseenProduction { get; init; } = [];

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
    public bool Partial => HeadersOnly > 0 || Skipped.Count > 0 || NoDiffText > 0 || DiffSource is not null;

    /// <summary>Counts the coverage of <paramref name="changed"/> (path and file class, in changed-file order). Pure.</summary>
    public static ReviewDiffCoverage Measure(int iteration, IReadOnlyList<(string Path, ReviewFileClass Class)> changed, IReadOnlySet<string> whole,
        IReadOnlySet<string> opened, IReadOnlyList<ReviewCoverageSkip> skipped)
    {
        var files = changed.DistinctBy(c => c.Path, StringComparer.Ordinal).ToList();
        var wholeCount = files.Count(f => whole.Contains(f.Path));
        var unseen = files.Where(f => !whole.Contains(f.Path) && !opened.Contains(f.Path)).ToList();
        var production = unseen.Where(f => f.Class == ReviewFileClass.Production).Select(f => f.Path).ToList();
        return new(iteration, files.Count, wholeCount, files.Count - wholeCount, files.Count(f => opened.Contains(f.Path)), unseen.Count, production.Count)
        {
            UnseenProduction = production.Take(MaxListed).ToList(),
            Skipped = skipped,
        };
    }

    /// <summary>
    /// The coverage in one line: "518 changed files: 500 whole in a reviewer's pack, 18 hunk headers only, 6 opened by a reviewer;
    /// 12 no reviewer saw (3 production)", then each capped step's files not checked.
    /// </summary>
    public string Describe()
    {
        var text = $"{Changed} changed {Files(Changed)}: {Whole} whole in a reviewer's pack, {HeadersOnly} hunk headers only, {Opened} opened by a reviewer; "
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
    /// The summary comment's coverage paragraph, or null when every changed file was whole in a pack and no step skipped any (the
    /// default body then stays as it was): the line (server-written counts and names), then the unseen production files (the first
    /// <see cref="MaxInSummary"/>), each a code span so no path is read as Markdown.
    /// </summary>
    public string? SummaryLine(string newline)
    {
        if (!Partial)
            return null;
        var text = $"**Diff coverage:** {Describe()}.";
        if (UnseenProduction.Count > 0)
        {
            text += $"{newline}Production files no reviewer saw: {string.Join(", ", UnseenProduction.Take(MaxInSummary).Select(p => $"`{p.Replace("`", "'")}`"))}";
            text += ProductionUnseen > MaxInSummary ? $" and {ProductionUnseen - MaxInSummary} more." : ".";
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
        IEnumerable<string> findingFiles, CancellationToken ct)
    {
        var packs = ReviewWalk.Output<PacksOutput>(walk.LatestOf(Workflows.ReviewWorkflowSteps.BuildPacks));
        if (packs is null || packs.Mode != ReviewPackContextMode.Diff || packs.LedgerIncluded + packs.LedgerExcluded == 0)
            return null;
        var scope = await walk.ScopeAsync(ct);
        var whole = (await walk.Store.DiffLedgerPathsAsync(walk.Key, walk.Iteration.Iteration, ct)).ToHashSet(StringComparer.Ordinal);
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
        return Measure(walk.Iteration.Iteration, scope.Files.Select(f => (f.Path, classifier.Classify(f.Path))).ToList(), whole, opened, skipped) with
        {
            NoDiffText = noText.Count,
            NoDiffTextPaths = noText.Take(MaxNoDiffPaths).ToList(),
            DiffSource = ReviewDiffSources.Refused(source) ? source : null,
            FindingsWithoutDiff = findingFiles.Count(noTextSet.Contains),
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
