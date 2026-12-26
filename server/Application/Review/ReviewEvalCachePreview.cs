using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Cache;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #294: one workflow node's part of an eval start's cache preview.</summary>
public sealed record ReviewEvalCachePreviewNode(string Node, string Directive, int Steps, int Hits, int Misses, decimal EstimatedUsd);

/// <summary>
/// GitHub #294: what an eval start expects of the model-call cache, estimated from the latest earlier run of each case and repeat
/// (<see cref="ReviewEvalCachePreviews.Estimate"/>): its model steps that would be served from the cache (<see cref="ExpectedHits"/>,
/// worth <see cref="ExpectedSavedUsd"/>) and those that would be paid for (<see cref="ExpectedMisses"/>, <see cref="EstimatedUsd"/>),
/// by node. <see cref="RunsWithoutHistory"/> are runs with no earlier run to go by, left out of the counts.
/// </summary>
public sealed record ReviewEvalCachePreview(
    bool CacheOn,
    string Directive,
    IReadOnlyList<string> RefreshNodes,
    int Runs,
    int RunsWithoutHistory,
    int Steps,
    int ExpectedHits,
    int ExpectedMisses,
    decimal EstimatedUsd,
    decimal ExpectedSavedUsd,
    IReadOnlyList<ReviewEvalCachePreviewNode> Nodes,
    string Basis)
{
    /// <summary>GitHub #294 follow-up: the review engine build of this server (<c>ReviewEngineVersion</c>); null when not compared.</summary>
    public string? EngineVersion { get; init; }

    /// <summary>Planned runs whose earlier run another engine build made (or one made before builds were recorded).</summary>
    public int RunsByOtherEngine { get; init; }

    /// <summary>Their steps that would otherwise hit, counted as misses because an engine change usually changes the request text.</summary>
    public int StepsByOtherEngine { get; init; }

    /// <summary>What those steps add to <see cref="ReviewEvalCachePreview.EstimatedUsd"/>; the estimate is that much lower if the engine change left the requests alone.</summary>
    public decimal OtherEngineUsd { get; init; }

    /// <summary>
    /// GitHub #390: steps that would otherwise hit but read layer files this start changes against their run (a prompts file or other
    /// candidate bundles: every model step; a check file: the reviewer steps that rated the check), counted as misses.
    /// </summary>
    public int StepsByLayerChange { get; init; }

    /// <summary>What those steps add to <see cref="ReviewEvalCachePreview.EstimatedUsd"/>.</summary>
    public decimal LayerChangeUsd { get; init; }

    /// <summary>GitHub #390: checks only this start's layer files hold, which no earlier run reviewed; their calls are not in the estimate.</summary>
    public IReadOnlyList<string> AddedChecks { get; init; } = [];

    /// <summary>
    /// GitHub #390: an upper bound on what <see cref="AddedChecks"/> add: one reviewer call per added check in each planned run with an
    /// earlier one, at that run's mean reviewer-call cost, as if every case selected every added check in a group of its own.
    /// </summary>
    public decimal AddedChecksUpToUsd { get; init; }

    /// <summary>GitHub #390: <c>Review:Evals:MaxSuiteUsd</c> when set, which the estimate is compared with.</summary>
    public decimal? MaxSuiteUsd { get; init; }

    /// <summary>Sentences for the caller when the estimate rests on runs of another engine build, on layer files this start changes, or is over the cap; null otherwise.</summary>
    public string? Warning { get; init; }
}

/// <summary>
/// GitHub #390: what an eval start's layer files and candidate bundles change against an earlier run's: whether every model step reads a
/// change (<see cref="Everything"/>: a prompts file differs, or the candidate bundles do), whether every reviewer step does
/// (<see cref="AllChecks"/>: <c>checks.patch.yaml</c> differs, or a check file does not parse), the checks whose model-visible fields or
/// sections changed or that are gone (<see cref="Changed"/>), the checks only the start's files hold (<see cref="Added"/>), and the other
/// kinds of file that differ (<see cref="Other"/>: workflow, models, policy, layers), which the preview cannot place on steps. An edit to a
/// check's <c>@maintainers</c> or <c>@humans</c> sections changes nothing a model reads, so it is no change.
/// </summary>
public sealed record ReviewEvalLayerChange(bool Everything, bool AllChecks, IReadOnlyList<string> Changed, IReadOnlyList<string> Added,
    IReadOnlyList<string> Other)
{
    public static readonly ReviewEvalLayerChange None = new(false, false, [], [], []);

    /// <summary>
    /// GitHub #390 follow-up: what a reviewer key holds for each of <see cref="Added"/> under the start (a short hash of its prompt hash,
    /// as <see cref="ReviewEvalCacheStep.CheckHashes"/> keeps it), by check id. An added file that replaces a check an earlier run read
    /// elsewhere (an org check the variant copies with an edited maintainer note) has no earlier file to compare with; the earlier
    /// reviewer's own key does.
    /// </summary>
    public IReadOnlyDictionary<string, string> AddedHashes { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a reviewer step that rated <paramref name="checks"/> reads a change: every check changed, or one of them changed or added
    /// by a file of the start (<see cref="ChangedFor"/>).
    /// </summary>
    public bool Reads(IReadOnlyList<string>? checks, IReadOnlyDictionary<string, string>? keyed = null) =>
        checks is not null && (AllChecks || ChangedFor(checks, keyed).Any());

    /// <summary>
    /// The checks among <paramref name="checks"/> (a reviewer step's) that the start changes for that step: a changed one, or an added one
    /// unless the step's key held the same prompt hash for it (<paramref name="keyed"/>, the step's
    /// <see cref="ReviewEvalCacheStep.CheckHashes"/>; without it, an added check the step rated counts as changed).
    /// </summary>
    public IEnumerable<string> ChangedFor(IReadOnlyList<string> checks, IReadOnlyDictionary<string, string>? keyed) =>
        checks.Where(c => Changed.Contains(c, StringComparer.OrdinalIgnoreCase)
            || Added.Contains(c, StringComparer.OrdinalIgnoreCase) && !(keyed is not null && keyed.TryGetValue(c, out var was)
                && AddedHashes.TryGetValue(c, out var now) && string.Equals(was, now, StringComparison.Ordinal)));
}

public static class ReviewEvalCachePreviews
{
    public const string Basis = "each case and repeat goes by its latest earlier run of the suite (the same variant's when there is one): "
        + "a model step hits when the cache is on, its directive is use and the answer that run used is still stored; a step that reads "
        + "layer files this start changes against that run (a prompts file or other candidate bundles: every model step; a check file: the "
        + "reviewer steps that rated the check, since a reviewer is keyed on its own checks' prompt hashes, and a file replacing a check the "
        + "run read elsewhere only where that reviewer's key held another prompt hash for it) is counted as a miss, and a check only this "
        + "start holds is priced apart as an upper bound (addedChecksUpToUsd); a step whose input the start changes otherwise (a variant's "
        + "threshold, model, workflow or check set) misses although it is counted as a hit here; a step of an earlier run made by another "
        + "review engine build (or before builds were recorded) is counted as a miss, since an engine upgrade changes the request text "
        + "without the start changing anything";

    /// <summary>
    /// The preview of starting <paramref name="planned"/> (case, repeat) runs under <paramref name="directive"/>, with
    /// <paramref name="refreshNodes"/> on <c>refresh</c>, from each one's <paramref name="history"/>. A step hits when
    /// <paramref name="cacheOn"/>, its directive is <c>use</c> and its earlier answer is usable; a miss costs what the step's call cost
    /// then (its cost, or what the cache saved it when it was served from the cache). GitHub #294 follow-up: with
    /// <paramref name="engineVersion"/>, a step of an earlier run another engine build made (or one with no build) is a miss too, and
    /// the preview says how many and what they add. GitHub #390: a step that reads layer files <paramref name="start"/> (the start's own
    /// overrides) changes against its run's is a miss too, checks only the start holds are priced as an upper bound, and the estimate is
    /// compared with <paramref name="maxSuiteUsd"/>. Pure.
    /// </summary>
    public static ReviewEvalCachePreview Estimate(IReadOnlyList<(string Case, int Repeat)> planned, IReadOnlyList<ReviewEvalCaseHistory> history,
        bool cacheOn, string directive, IReadOnlyList<string> refreshNodes, string? engineVersion = null, ReviewRunOverrides? start = null,
        decimal? maxSuiteUsd = null)
    {
        var byRun = history.ToDictionary(h => (h.Case, h.Repeat));
        var refresh = refreshNodes.ToHashSet(StringComparer.Ordinal);
        string DirectiveOf(string node) => refresh.Contains(node) ? ReviewModelCacheDirectives.Refresh : directive;
        bool OtherEngine(ReviewEvalCaseHistory h) => engineVersion is not null && !string.Equals(h.EngineVersion, engineVersion, StringComparison.Ordinal);
        var runs = planned.Select(p => byRun.GetValueOrDefault(p)).OfType<ReviewEvalCaseHistory>().ToList();
        var changes = runs.GroupBy(h => h.RunId).ToDictionary(g => g.Key, g => LayerChange(start, ReviewRunOverrides.Read(g.First().RunOverridesJson)));
        var steps = runs.SelectMany(h => h.Steps.Select(s => (Step: s, Other: OtherEngine(h), Change: changes[h.RunId])))
            .Select(s => (s.Step, s.Other, Cached: cacheOn && DirectiveOf(s.Step.NodeId) == ReviewModelCacheDirectives.Use && s.Step.Usable,
                Layer: s.Change.Everything || s.Change.Reads(s.Step.Checks, s.Step.CheckHashes), Usd: s.Step.CostUsd + s.Step.CacheSavedUsd))
            .Select(s => (s.Step, s.Usd, Hit: s.Cached && !s.Other && !s.Layer, Engine: s.Cached && s.Other, LayerMiss: s.Cached && !s.Other && s.Layer))
            .ToList();
        var nodes = steps.GroupBy(s => s.Step.NodeId, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new ReviewEvalCachePreviewNode(g.Key, DirectiveOf(g.Key), g.Count(), g.Count(s => s.Hit), g.Count(s => !s.Hit),
                g.Where(s => !s.Hit).Sum(s => s.Usd)))
            .ToList();
        var others = runs.Where(OtherEngine).ToList();
        var engineSteps = steps.Count(s => s.Engine);
        var engineUsd = steps.Where(s => s.Engine).Sum(s => s.Usd);
        var layerSteps = steps.Count(s => s.LayerMiss);
        var layerUsd = steps.Where(s => s.LayerMiss).Sum(s => s.Usd);
        var (added, addedUsd) = AddedChecks(runs, changes);
        var estimated = steps.Where(s => !s.Hit).Sum(s => s.Usd);
        var warnings = new List<string>();
        if (others.Count > 0)
            warnings.Add(EngineWarning(others, runs.Count, engineVersion!, engineSteps, engineUsd));
        // The checks some earlier reviewer step reads as changed (an added one whose prompt hash that step's key already held is not).
        var rated = runs.SelectMany(h => h.Steps.SelectMany(st => st.Checks is null ? [] : changes[h.RunId].ChangedFor(st.Checks, st.CheckHashes)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (LayerWarning(changes.Values, rated, layerSteps, layerUsd) is { } layerWarning)
            warnings.Add(layerWarning);
        if (added.Count > 0)
            warnings.Add(AddedWarning(added, addedUsd));
        if (changes.Values.SelectMany(c => c.Other).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList() is { Count: > 0 } kinds)
            warnings.Add($"This start also changes {string.Join(", ", kinds)} files against earlier runs, which can change any step; those steps are "
                + "still counted as hits.");
        if (maxSuiteUsd is { } cap && estimated + addedUsd > cap)
            warnings.Add($"The estimate ({Usd(estimated)}{(addedUsd > 0 ? $", up to {Usd(estimated + addedUsd)} with the added checks" : "")}) is over "
                + $"Review:Evals:MaxSuiteUsd ({Usd(cap)}): case runs are skipped once the eval's spend reaches it.");
        return new ReviewEvalCachePreview(cacheOn, directive, refreshNodes, planned.Count, planned.Count(p => !byRun.ContainsKey(p)), steps.Count,
            steps.Count(s => s.Hit), steps.Count(s => !s.Hit), estimated, steps.Where(s => s.Hit).Sum(s => s.Usd), nodes, Basis)
        {
            EngineVersion = engineVersion,
            RunsByOtherEngine = others.Count,
            StepsByOtherEngine = engineSteps,
            OtherEngineUsd = engineUsd,
            StepsByLayerChange = layerSteps,
            LayerChangeUsd = layerUsd,
            AddedChecks = added,
            AddedChecksUpToUsd = addedUsd,
            MaxSuiteUsd = maxSuiteUsd,
            Warning = warnings.Count == 0 ? null : string.Join(" ", warnings),
        };
    }

    /// <summary>
    /// GitHub #390: what <paramref name="start"/>'s layer files and candidate bundles change against <paramref name="earlier"/>'s (each an
    /// eval run's own overrides; null for none). Files are compared by layer and path, a check file by what a model reads of it.
    /// </summary>
    public static ReviewEvalLayerChange LayerChange(ReviewRunOverrides? start, ReviewRunOverrides? earlier)
    {
        var everything = !string.Equals(JsonSerializer.Serialize(start?.Bundles ?? [], Execution.ReviewWalk.Json),
            JsonSerializer.Serialize(earlier?.Bundles ?? [], Execution.ReviewWalk.Json), StringComparison.Ordinal);
        var allChecks = false;
        var changed = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var added = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var addedHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var other = new SortedSet<string>(StringComparer.Ordinal);
        var now = Files(start);
        var then = Files(earlier);
        foreach (var file in now.Keys.Union(then.Keys))
        {
            var after = now.GetValueOrDefault(file);
            var before = then.GetValueOrDefault(file);
            if (string.Equals(after, before, StringComparison.Ordinal))
                continue;
            var kind = ReviewConfigBundleStamp.KindOf(file.Path);
            if (kind == "prompts")
            {
                everything = true;
            }
            else if (kind != "checks")
            {
                other.Add(kind);
            }
            else if (file.Path == ReviewBundleLayout.ChecksPatchFile)
            {
                allChecks = true;
            }
            else
            {
                var a = after is null ? null : ModelView(after, file.Path);
                var b = before is null ? null : ModelView(before, file.Path);
                if (after is not null && a is null || before is not null && b is null)
                {
                    allChecks = true;
                }
                else if (a != b)
                {
                    if (b is { } was)
                        changed.Add(was.Id);
                    if (a is { } now2)
                    {
                        var replaced = b is { } prior && string.Equals(prior.Id, now2.Id, StringComparison.OrdinalIgnoreCase);
                        (replaced ? changed : added).Add(now2.Id);
                        if (!replaced)
                            addedHashes[now2.Id] = ReviewModelCacheManifest.ShortHash(JsonValue.Create(now2.PromptHash));
                    }
                }
            }
        }

        added.ExceptWith(changed);
        return everything || allChecks || changed.Count > 0 || added.Count > 0 || other.Count > 0
            ? new ReviewEvalLayerChange(everything, allChecks, changed.ToList(), added.ToList(), other.ToList())
            {
                AddedHashes = addedHashes.Where(h => added.Contains(h.Key)).ToDictionary(h => h.Key, h => h.Value, StringComparer.OrdinalIgnoreCase),
            }
            : ReviewEvalLayerChange.None;
    }


    /// <summary>
    /// GitHub #390: the checks only the start holds that no reviewer step of a run rated, and an upper bound on their cost: one reviewer
    /// call each per such run, at the run's mean reviewer-call cost.
    /// </summary>
    private static (IReadOnlyList<string> Added, decimal Usd) AddedChecks(IReadOnlyList<ReviewEvalCaseHistory> runs,
        IReadOnlyDictionary<Guid, ReviewEvalLayerChange> changes)
    {
        var added = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var usd = 0m;
        foreach (var run in runs)
        {
            var change = changes[run.RunId];
            if (change.Added.Count == 0)
                continue;
            var reviewers = run.Steps.Where(s => s.Checks is not null).ToList();
            var rated = reviewers.SelectMany(s => s.Checks!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unseen = change.Added.Where(id => !rated.Contains(id)).ToList();
            added.UnionWith(unseen);
            if (unseen.Count > 0 && reviewers.Count > 0)
                usd += unseen.Count * reviewers.Average(s => s.CostUsd + s.CacheSavedUsd);
        }

        return (added.ToList(), usd);
    }

    private static Dictionary<(string Layer, string Path), string> Files(ReviewRunOverrides? overrides)
    {
        var files = new Dictionary<(string Layer, string Path), string>();
        foreach (var file in overrides?.Files ?? [])
        {
            if (file.Problem() is null)
                files[(file.Kind, file.Path!.Trim())] = file.Text!;
        }

        return files;
    }

    /// <summary>
    /// A check file's id and what a model reads of it: its fields and its prompt hash (the <c>@model</c> sections, or a regex check's
    /// pattern), not its <c>@maintainers</c> or <c>@humans</c> sections; null when it does not parse.
    /// </summary>
    private static (string Id, string View, string PromptHash)? ModelView(string text, string path)
    {
        if (ReviewCheckParser.Parse(text, path).Check is not { } c)
            return null;
        var view = string.Join("\n", c.Id, c.Title, c.Category, c.Severity, string.Join(",", c.Flags), c.Status, c.RequiresHuman,
            JsonSerializer.Serialize(c.Triggers, Execution.ReviewWalk.Json), string.Join(",", c.RelatedFiles), c.PromptHash, c.OwnGroup, c.Model?.Kind,
            c.Model?.Name, c.Model?.Fallback, c.Kind, c.Pattern, c.Lines, c.DerivedFrom);
        return (c.Id, view, c.PromptHash);
    }

    /// <summary>"This start changes check SEC-0042 (read by the reviewer steps that rated it) against earlier runs: 6 cached steps are counted as misses ($2.40 of the estimate). ..."</summary>
    private static string? LayerWarning(IEnumerable<ReviewEvalLayerChange> changes, IReadOnlySet<string> rated, int steps, decimal usd)
    {
        var list = changes.ToList();
        var prompts = list.Any(c => c.Everything);
        var allChecks = list.Any(c => c.AllChecks);
        // A check only the start's files hold counts here when an earlier reviewer reads it as changed (the file replaces a check that run
        // had, and that reviewer's key held another prompt hash for it).
        var checks = list.SelectMany(c => c.Changed.Concat(c.Added.Where(rated.Contains))).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (!prompts && !allChecks && checks.Count == 0)
            return null;
        var what = new List<string>();
        if (prompts)
            what.Add("prompt files or candidate bundles (read by every model step)");
        if (allChecks)
            what.Add("checks.patch.yaml or a check file that does not parse (read by every reviewer step)");
        if (checks.Count > 0)
            what.Add($"check{(checks.Count == 1 ? "" : "s")} {Names(checks)} (read by the reviewer steps that rated {(checks.Count == 1 ? "it" : "them")})");
        return $"This start changes {string.Join(" and ", what)} against earlier runs: {steps} cached "
            + $"{(steps == 1 ? "step is counted as a miss" : "steps are counted as misses")} ({Usd(usd)} of the estimate)."
            + (allChecks || checks.Count > 0 ? " The select step of a case where a changed check is a candidate misses too and is not counted." : "");
    }

    private static string AddedWarning(IReadOnlyList<string> added, decimal usd)
    {
        var one = added.Count == 1;
        return $"This start adds check{(one ? "" : "s")} {Names(added)}, which no earlier run reviewed: {(one ? "its" : "their")} reviewer calls, and the "
            + $"later steps of the cases that select {(one ? "it" : "them")}, are not in the estimate. If every case selected {(one ? "it" : "them")}, each in a "
            + $"group of its own, they would add up to {Usd(usd)} (addedChecksUpToUsd: one reviewer call per check and run, at the run's mean "
            + "reviewer-call cost).";
    }

    private static string Names(IReadOnlyList<string> ids) =>
        string.Join(", ", ids.Take(5)) + (ids.Count > 5 ? $" and {ids.Count - 5} more" : "");

    private static string Usd(decimal usd) => "$" + usd.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>"3 of the 28 earlier runs were made by another engine build (1a2b3c4d5e6f, before builds were recorded) ...".</summary>
    private static string EngineWarning(IReadOnlyList<ReviewEvalCaseHistory> others, int earlier, string current, int steps, decimal usd)
    {
        var builds = others.Select(h => h.EngineVersion ?? "before builds were recorded").Distinct(StringComparer.Ordinal)
            .OrderBy(b => b, StringComparer.Ordinal).ToList();
        var shown = string.Join(", ", builds.Take(5)) + (builds.Count > 5 ? $" and {builds.Count - 5} more" : "");
        return $"{others.Count} of the {earlier} earlier run{(earlier == 1 ? "" : "s")} {(others.Count == 1 ? "was" : "were")} made by another "
            + $"review engine build ({shown}) than this server's ({current}); their {steps} cached step{(steps == 1 ? " is" : "s are")} counted as "
            + $"misses (${usd.ToString("0.00", CultureInfo.InvariantCulture)} of the estimate). An engine change that left the request text "
            + "alone still hits them.";
    }
}
