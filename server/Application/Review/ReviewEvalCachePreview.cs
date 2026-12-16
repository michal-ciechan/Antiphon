using System.Globalization;
using Antiphon.Server.Application.Interfaces;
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

    /// <summary>A sentence for the caller when the estimate rests on runs of another engine build; null otherwise.</summary>
    public string? Warning { get; init; }
}

public static class ReviewEvalCachePreviews
{
    public const string Basis = "each case and repeat goes by its latest earlier run of the suite (the same variant's when there is one): "
        + "a model step hits when the cache is on, its directive is use and the answer that run used is still stored; a step whose input "
        + "this start changes (a variant's check, prompt, threshold or model) misses although it is counted as a hit here; a step of an "
        + "earlier run made by another review engine build (or before builds were recorded) is counted as a miss, since an engine "
        + "upgrade changes the request text without the start changing anything";

    /// <summary>
    /// The preview of starting <paramref name="planned"/> (case, repeat) runs under <paramref name="directive"/>, with
    /// <paramref name="refreshNodes"/> on <c>refresh</c>, from each one's <paramref name="history"/>. A step hits when
    /// <paramref name="cacheOn"/>, its directive is <c>use</c> and its earlier answer is usable; a miss costs what the step's call cost
    /// then (its cost, or what the cache saved it when it was served from the cache). GitHub #294 follow-up: with
    /// <paramref name="engineVersion"/>, a step of an earlier run another engine build made (or one with no build) is a miss too, and
    /// the preview says how many and what they add. Pure.
    /// </summary>
    public static ReviewEvalCachePreview Estimate(IReadOnlyList<(string Case, int Repeat)> planned, IReadOnlyList<ReviewEvalCaseHistory> history,
        bool cacheOn, string directive, IReadOnlyList<string> refreshNodes, string? engineVersion = null)
    {
        var byRun = history.ToDictionary(h => (h.Case, h.Repeat));
        var refresh = refreshNodes.ToHashSet(StringComparer.Ordinal);
        string DirectiveOf(string node) => refresh.Contains(node) ? ReviewModelCacheDirectives.Refresh : directive;
        bool OtherEngine(ReviewEvalCaseHistory h) => engineVersion is not null && !string.Equals(h.EngineVersion, engineVersion, StringComparison.Ordinal);
        var runs = planned.Select(p => byRun.GetValueOrDefault(p)).OfType<ReviewEvalCaseHistory>().ToList();
        var steps = runs.SelectMany(h => h.Steps.Select(s => (Step: s, Other: OtherEngine(h))))
            .Select(s => (s.Step, s.Other, Cached: cacheOn && DirectiveOf(s.Step.NodeId) == ReviewModelCacheDirectives.Use && s.Step.Usable,
                Usd: s.Step.CostUsd + s.Step.CacheSavedUsd))
            .Select(s => (s.Step, s.Usd, Hit: s.Cached && !s.Other, Engine: s.Cached && s.Other))
            .ToList();
        var nodes = steps.GroupBy(s => s.Step.NodeId, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new ReviewEvalCachePreviewNode(g.Key, DirectiveOf(g.Key), g.Count(), g.Count(s => s.Hit), g.Count(s => !s.Hit),
                g.Where(s => !s.Hit).Sum(s => s.Usd)))
            .ToList();
        var others = runs.Where(OtherEngine).ToList();
        var engineSteps = steps.Count(s => s.Engine);
        var engineUsd = steps.Where(s => s.Engine).Sum(s => s.Usd);
        return new ReviewEvalCachePreview(cacheOn, directive, refreshNodes, planned.Count, planned.Count(p => !byRun.ContainsKey(p)), steps.Count,
            steps.Count(s => s.Hit), steps.Count(s => !s.Hit), steps.Where(s => !s.Hit).Sum(s => s.Usd), steps.Where(s => s.Hit).Sum(s => s.Usd),
            nodes, Basis)
        {
            EngineVersion = engineVersion,
            RunsByOtherEngine = others.Count,
            StepsByOtherEngine = engineSteps,
            OtherEngineUsd = engineUsd,
            Warning = others.Count == 0 ? null : EngineWarning(others, runs.Count, engineVersion!, engineSteps, engineUsd),
        };
    }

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
