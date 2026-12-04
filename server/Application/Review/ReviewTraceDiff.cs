using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>How one aligned (iteration, node id, item key) row compares between a run and its baseline.</summary>
public enum ReviewTraceDiffChange
{
    Same,
    Changed,

    /// <summary>The key ran only in the eval's run.</summary>
    RunOnly,

    /// <summary>The key ran only in the baseline run.</summary>
    BaselineOnly,
}

/// <summary>
/// One side of an aligned row: the key's representative execution (the latest one that was not superseded, else the
/// latest), its trace span id (GitHub #112), and what it spent. <see cref="Executions"/> counts every execution of the
/// key, superseded ones included. A Prompt execution's provider, model, tokens and cost come from its chain calls, as
/// the trace's call spans carry them.
/// </summary>
public sealed record ReviewTraceDiffSide(
    Guid ExecutionId,
    string SpanId,
    ReviewNodeStatus Status,
    string? Outcome,
    string? Provider,
    string? Model,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    long? DurationMs,
    int Executions);

/// <summary>
/// One aligned row. <see cref="Changed"/> names the fields that differ (<c>status</c>, <c>outcome</c>, <c>provider</c>,
/// <c>model</c>, <c>inputTokens</c>, <c>outputTokens</c>, <c>costUsd</c>, <c>durationMs</c>, <c>executions</c>); the
/// deltas are run minus baseline and null unless both sides exist (and, for the duration, both have one).
/// </summary>
public sealed record ReviewTraceDiffNode(
    int Iteration,
    string NodeId,
    string? ItemKey,
    ReviewNodeKind Kind,
    ReviewTraceDiffChange Change,
    IReadOnlyList<string> Changed,
    ReviewTraceDiffSide? Run,
    ReviewTraceDiffSide? Baseline,
    long? InputTokensDelta,
    long? OutputTokensDelta,
    decimal? CostUsdDelta,
    long? DurationMsDelta);

/// <summary>
/// A run against its baseline run: every aligned row, the counts by change, and the total deltas (run minus baseline)
/// over each key's representative execution, so superseded executions are not counted.
/// </summary>
public sealed record ReviewTraceRunDiff(
    Guid RunId,
    Guid BaselineRunId,
    IReadOnlyList<ReviewTraceDiffNode> Nodes,
    int Same,
    int Changed,
    int RunOnly,
    int BaselineOnly,
    long InputTokensDelta,
    long OutputTokensDelta,
    decimal CostUsdDelta);

/// <summary>
/// One eval case. <see cref="State"/> is <c>compared</c> (both runs found), <c>run-missing</c> (the eval has no run
/// for the case) or <c>baseline-missing</c> (the baseline eval has none); <see cref="Diff"/> is set only when compared.
/// </summary>
public sealed record ReviewEvalTraceDiffCase(string Case, Guid? RunId, Guid? BaselineRunId, string State, ReviewTraceRunDiff? Diff);

/// <summary>GitHub #130: an eval's runs against a baseline eval's runs, case by case.</summary>
public sealed record ReviewEvalTraceDiff(string EvalId, string BaselineEvalId, string Suite, IReadOnlyList<ReviewEvalTraceDiffCase> Cases)
{
    /// <summary>GitHub #136: the eval's model-cache misses by reason, so a variant's real cost driver shows beside its diff.</summary>
    public Cache.ReviewEvalCacheMisses? CacheMisses { get; init; }

    /// <summary>GitHub #136: the baseline eval's model-cache misses by reason.</summary>
    public Cache.ReviewEvalCacheMisses? BaselineCacheMisses { get; init; }
}

/// <summary>
/// GitHub #130: aligns two stored review runs' node executions, the node spans of their traces (#112), by
/// (iteration, node id, item key) and reports what changed. Pure: it reads only the two runs' executions.
/// </summary>
public static class ReviewTraceDiffMapper
{
    public const string Compared = "compared";
    public const string RunMissing = "run-missing";
    public const string BaselineMissing = "baseline-missing";

    /// <summary>A duration counts as changed when it moves by at least this share of the baseline's and <see cref="DurationChangeFloorMs"/>.</summary>
    public const double DurationChangeRatio = 0.2;

    public const long DurationChangeFloorMs = 1000;

    public static ReviewTraceRunDiff Diff(ReviewRun run, ReviewRun baseline)
    {
        var current = Sides(run);
        var before = Sides(baseline);
        var rows = new List<(int Sequence, ReviewTraceDiffNode Node)>();
        foreach (var key in current.Keys.Union(before.Keys))
        {
            current.TryGetValue(key, out var a);
            before.TryGetValue(key, out var b);
            rows.Add(((a ?? b)!.Sequence, Row(key, a, b)));
        }

        var nodes = rows
            .OrderBy(r => r.Node.Iteration)
            .ThenBy(r => r.Sequence)
            .ThenBy(r => r.Node.NodeId, StringComparer.Ordinal)
            .ThenBy(r => r.Node.ItemKey ?? "", StringComparer.Ordinal)
            .Select(r => r.Node)
            .ToList();
        return new ReviewTraceRunDiff(run.Id, baseline.Id, nodes,
            nodes.Count(n => n.Change == ReviewTraceDiffChange.Same),
            nodes.Count(n => n.Change == ReviewTraceDiffChange.Changed),
            nodes.Count(n => n.Change == ReviewTraceDiffChange.RunOnly),
            nodes.Count(n => n.Change == ReviewTraceDiffChange.BaselineOnly),
            current.Values.Sum(s => s.Side.InputTokens) - before.Values.Sum(s => s.Side.InputTokens),
            current.Values.Sum(s => s.Side.OutputTokens) - before.Values.Sum(s => s.Side.OutputTokens),
            current.Values.Sum(s => s.Side.CostUsd) - before.Values.Sum(s => s.Side.CostUsd));
    }

    private readonly record struct Key(int Iteration, string NodeId, string? ItemKey);

    private sealed record Picked(ReviewNodeKind Kind, int Sequence, ReviewTraceDiffSide Side);

    private static ReviewTraceDiffNode Row(Key key, Picked? run, Picked? baseline)
    {
        var kind = (run ?? baseline)!.Kind;
        if (run is null || baseline is null)
            return new ReviewTraceDiffNode(key.Iteration, key.NodeId, key.ItemKey, kind,
                run is null ? ReviewTraceDiffChange.BaselineOnly : ReviewTraceDiffChange.RunOnly, [], run?.Side, baseline?.Side,
                null, null, null, null);

        var a = run.Side;
        var b = baseline.Side;
        var changed = new List<string>();
        if (a.Status != b.Status)
            changed.Add("status");
        if (!string.Equals(a.Outcome, b.Outcome, StringComparison.Ordinal))
            changed.Add("outcome");
        if (!string.Equals(a.Provider, b.Provider, StringComparison.Ordinal))
            changed.Add("provider");
        if (!string.Equals(a.Model, b.Model, StringComparison.Ordinal))
            changed.Add("model");
        if (a.InputTokens != b.InputTokens)
            changed.Add("inputTokens");
        if (a.OutputTokens != b.OutputTokens)
            changed.Add("outputTokens");
        if (a.CostUsd != b.CostUsd)
            changed.Add("costUsd");
        long? durationDelta = a.DurationMs is { } da && b.DurationMs is { } db ? da - db : null;
        if (DurationChanged(a.DurationMs, b.DurationMs))
            changed.Add("durationMs");
        if (a.Executions != b.Executions)
            changed.Add("executions");

        return new ReviewTraceDiffNode(key.Iteration, key.NodeId, key.ItemKey, kind,
            changed.Count == 0 ? ReviewTraceDiffChange.Same : ReviewTraceDiffChange.Changed, changed, a, b,
            a.InputTokens - b.InputTokens, a.OutputTokens - b.OutputTokens, a.CostUsd - b.CostUsd, durationDelta);
    }

    /// <summary>Wall-clock time always wobbles; only a move past both the ratio and the floor, or a side gaining or losing a duration, counts.</summary>
    internal static bool DurationChanged(long? run, long? baseline)
    {
        if (run is null || baseline is null)
            return run.HasValue != baseline.HasValue;
        var delta = Math.Abs(run.Value - baseline.Value);
        return delta >= DurationChangeFloorMs && delta >= baseline.Value * DurationChangeRatio;
    }

    private static Dictionary<Key, Picked> Sides(ReviewRun run) =>
        run.Nodes
            .GroupBy(n => new Key(n.Iteration, n.NodeId, n.ItemKey))
            .ToDictionary(g => g.Key, g =>
            {
                var chosen = g.Where(n => !n.IsSuperseded).OrderBy(n => n.Sequence).LastOrDefault()
                    ?? g.OrderBy(n => n.Sequence).Last();
                return new Picked(chosen.Kind, chosen.Sequence, Side(run.Id, chosen, g.Count()));
            });

    private static ReviewTraceDiffSide Side(Guid runId, ReviewNodeExecution node, int executions)
    {
        string? provider = node.Provider;
        string? model = node.Model;
        var input = node.InputTokens;
        var output = node.OutputTokens;
        var cost = node.CostUsd;

        // A Prompt execution's usage sits on its chain calls (GH-63), as in the trace; the answering call names the model.
        if (NodePromptFields.Read(node)?.Attempts is { Count: > 0 } calls)
        {
            var answered = calls.LastOrDefault(c => c.Outcome == "ok") ?? calls[^1];
            provider = answered.Provider;
            model = answered.Model ?? model;
            input = calls.Sum(c => c.InputTokens);
            output = calls.Sum(c => c.OutputTokens);
            cost = calls.Sum(c => c.CostUsd);
        }

        long? duration = node.StartedAt is { } started && node.CompletedAt is { } completed
            ? Math.Max(0, (long)(ReviewTraceMapper.Utc(completed) - ReviewTraceMapper.Utc(started)).TotalMilliseconds)
            : null;
        return new ReviewTraceDiffSide(node.Id, ReviewTraceIds.Node(runId, node.Id), node.Status, node.Outcome,
            provider, model, input, output, cost, duration, executions);
    }
}
