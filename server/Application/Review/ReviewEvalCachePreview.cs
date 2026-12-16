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
    string Basis);

public static class ReviewEvalCachePreviews
{
    public const string Basis = "each case and repeat goes by its latest earlier run of the suite (the same variant's when there is one): "
        + "a model step hits when the cache is on, its directive is use and the answer that run used is still stored; a step whose input "
        + "this start changes (a variant's check, prompt, threshold or model) misses although it is counted as a hit here";

    /// <summary>
    /// The preview of starting <paramref name="planned"/> (case, repeat) runs under <paramref name="directive"/>, with
    /// <paramref name="refreshNodes"/> on <c>refresh</c>, from each one's <paramref name="history"/>. A step hits when
    /// <paramref name="cacheOn"/>, its directive is <c>use</c> and its earlier answer is usable; a miss costs what the step's call cost
    /// then (its cost, or what the cache saved it when it was served from the cache). Pure.
    /// </summary>
    public static ReviewEvalCachePreview Estimate(IReadOnlyList<(string Case, int Repeat)> planned, IReadOnlyList<ReviewEvalCaseHistory> history,
        bool cacheOn, string directive, IReadOnlyList<string> refreshNodes)
    {
        var byRun = history.ToDictionary(h => (h.Case, h.Repeat));
        var refresh = refreshNodes.ToHashSet(StringComparer.Ordinal);
        string DirectiveOf(string node) => refresh.Contains(node) ? ReviewModelCacheDirectives.Refresh : directive;
        var steps = planned.Select(p => byRun.GetValueOrDefault(p)).OfType<ReviewEvalCaseHistory>().SelectMany(h => h.Steps)
            .Select(s => (Step: s, Hit: cacheOn && DirectiveOf(s.NodeId) == ReviewModelCacheDirectives.Use && s.Usable, Usd: s.CostUsd + s.CacheSavedUsd))
            .ToList();
        var nodes = steps.GroupBy(s => s.Step.NodeId, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new ReviewEvalCachePreviewNode(g.Key, DirectiveOf(g.Key), g.Count(), g.Count(s => s.Hit), g.Count(s => !s.Hit),
                g.Where(s => !s.Hit).Sum(s => s.Usd)))
            .ToList();
        return new ReviewEvalCachePreview(cacheOn, directive, refreshNodes, planned.Count, planned.Count(p => !byRun.ContainsKey(p)), steps.Count,
            steps.Count(s => s.Hit), steps.Count(s => !s.Hit), steps.Where(s => !s.Hit).Sum(s => s.Usd), steps.Where(s => s.Hit).Sum(s => s.Usd),
            nodes, Basis);
    }
}
