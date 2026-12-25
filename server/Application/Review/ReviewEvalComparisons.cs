namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #165: a measure over repeats: the mean and the range, and how many values went in (0: none, all null).</summary>
public sealed record ReviewEvalStat(double? Mean, double? Min, double? Max, int N)
{
    public static ReviewEvalStat Of(IEnumerable<double?> values)
    {
        var list = values.Where(v => v is not null).Select(v => v!.Value).ToList();
        return list.Count == 0
            ? new ReviewEvalStat(null, null, null, 0)
            : new ReviewEvalStat(Math.Round(list.Average(), 4), list.Min(), list.Max(), list.Count);
    }
}

/// <summary>GitHub #165: one case run of one eval in a comparison cell.</summary>
public sealed record ReviewEvalComparisonRun(Guid? RunId, int Repeat, string State, bool Passed, double? Recall, int MustNotPostFailures, int Noise,
    decimal CostUsd)
{
    /// <summary>GitHub #172: the run's reads, plan quality and pack and cache tokens; null when not computed.</summary>
    public ReviewEvalContextUse? Context { get; init; }

    /// <summary>GitHub #173: the findings the run raised, its must-find expectations it missed, and its reviewers' wall time.</summary>
    public int Findings { get; init; }

    public int MissedMustFinds { get; init; }

    public double? LatencySeconds { get; init; }

    /// <summary>GitHub #173 follow-up: the run's reviewer calls, turns, tool-loop calls and split usage; null when not computed.</summary>
    public ReviewEvalReviewerUsage? Reviewers { get; init; }
}

/// <summary>
/// GitHub #173 follow-up: the reviewer calls of the CLI-vs-API A/B over repeats: calls, model turns, tool calls, calls that ran the
/// <c>api</c> tool loop, tokens split into uncached input, cache write, cache read and output, and cost (each as mean and range).
/// </summary>
public sealed record ReviewEvalReviewerStats(ReviewEvalStat Calls, ReviewEvalStat Turns, ReviewEvalStat ToolCalls, ReviewEvalStat ToolLoopCalls,
    ReviewEvalStat UncachedInputTokens, ReviewEvalStat CacheWriteTokens, ReviewEvalStat CacheReadTokens, ReviewEvalStat OutputTokens,
    ReviewEvalStat CostUsd)
{
    /// <summary>The stats over <paramref name="uses"/> (one per repeat or run; a null is not measured); null when none was measured.</summary>
    public static ReviewEvalReviewerStats? Of(IReadOnlyCollection<ReviewEvalReviewerUsage?> uses)
    {
        var list = uses.OfType<ReviewEvalReviewerUsage>().ToList();
        if (list.Count == 0)
            return null;
        ReviewEvalStat Stat(Func<ReviewEvalReviewerUsage, double> value) => ReviewEvalStat.Of(list.Select(u => (double?)value(u)));
        return new ReviewEvalReviewerStats(Stat(u => u.Calls), Stat(u => u.Turns), Stat(u => u.ToolCalls), Stat(u => u.ToolLoopCalls),
            Stat(u => u.UncachedInputTokens), Stat(u => u.CacheWriteTokens), Stat(u => u.CacheReadTokens), Stat(u => u.OutputTokens),
            Stat(u => (double)u.CostUsd));
    }
}

/// <summary>GitHub #165: one expectation's outcome in one run: whether it held, the scorer's detail, and the finding it matched.</summary>
public sealed record ReviewEvalComparisonHit(Guid? RunId, int Repeat, bool Passed, string Detail, string? FindingKey);

/// <summary>GitHub #165: one expectation across one eval's repeats of a case.</summary>
public sealed record ReviewEvalComparisonOutcome(string EvalId, int Passed, int Total, IReadOnlyList<ReviewEvalComparisonHit> Hits);

public sealed record ReviewEvalComparisonExpectation(string Expectation, IReadOnlyList<ReviewEvalComparisonOutcome> Outcomes);

/// <summary>GitHub #165: one eval's runs of one case: recall, must-not-post failures, noise and cost as mean and range over repeats.</summary>
public sealed record ReviewEvalComparisonCell(string EvalId, IReadOnlyList<ReviewEvalComparisonRun> Runs, int Passed, ReviewEvalStat Recall,
    ReviewEvalStat MustNotPostFailures, ReviewEvalStat Noise, ReviewEvalStat CostUsd)
{
    /// <summary>GitHub #173: findings raised, must-finds missed and reviewer wall time (seconds), over repeats.</summary>
    public ReviewEvalStat Findings { get; init; } = ReviewEvalStat.Of([]);

    public ReviewEvalStat MissedMustFinds { get; init; } = ReviewEvalStat.Of([]);

    public ReviewEvalStat LatencySeconds { get; init; } = ReviewEvalStat.Of([]);

    /// <summary>GitHub #173 follow-up: the reviewer calls over repeats of the case; null when none was measured.</summary>
    public ReviewEvalReviewerStats? Reviewers { get; init; }

    /// <summary>GitHub #387: the reply classifier's figures over repeats of a <c>replyIntent</c> case; null for a case that reviews.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewReplyIntentStats? ReplyIntent { get; init; }
}

public sealed record ReviewEvalComparisonCase(string Case, IReadOnlyList<ReviewEvalComparisonCell> Cells,
    IReadOnlyList<ReviewEvalComparisonExpectation> Expectations)
{
    /// <summary>GitHub #286: the pull request (or commit pair) the case reviews, with its link; null when the case names no repo.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewEvalCasePullDto? Pull { get; init; }
}

/// <summary>
/// GitHub #165: one eval (a variant, or an import) as a comparison column. Each repeat is summarised over the suite (mean recall,
/// must-not-post failures, noise and cost summed over its cases), then the repeats as mean and range.
/// </summary>
public sealed record ReviewEvalComparisonColumn(string EvalId, string Label, string? Variant, bool Imported, string? Source, int Runs, int Repeats,
    int Passed, int Scored, ReviewEvalStat Recall, ReviewEvalStat MustNotPostFailures, ReviewEvalStat Noise, ReviewEvalStat CostUsd)
{
    /// <summary>GitHub #172: reviewer Read / Grep calls per repeat (summed over the cases), from the retained transcripts.</summary>
    public ReviewEvalStat Reads { get; init; } = ReviewEvalStat.Of([]);

    /// <summary>GitHub #172: reads of files the pack already held.</summary>
    public ReviewEvalStat HeldReads { get; init; } = ReviewEvalStat.Of([]);

    /// <summary>GitHub #172: reads of files the pack did not hold (it should have).</summary>
    public ReviewEvalStat MissedReads { get; init; } = ReviewEvalStat.Of([]);

    /// <summary>GitHub #172: the baseline column's mean reads minus this column's (the reads this variant avoided); null without reads in either.</summary>
    public double? ReadsAvoided { get; init; }

    /// <summary>GitHub #172: the share of files reviewers opened that the context plan had marked skip.</summary>
    public ReviewEvalStat PlanSkipShare { get; init; } = ReviewEvalStat.Of([]);

    /// <summary>GitHub #172: the packs' tokens (each reviewer's first request), per repeat.</summary>
    public ReviewEvalStat FirstRequestTokens { get; init; } = ReviewEvalStat.Of([]);

    /// <summary>GitHub #172: prompt-cache reads and writes, per repeat.</summary>
    public ReviewEvalStat CacheReadTokens { get; init; } = ReviewEvalStat.Of([]);

    public ReviewEvalStat CacheWriteTokens { get; init; } = ReviewEvalStat.Of([]);

    /// <summary>GitHub #172: every node's input and output tokens, per repeat.</summary>
    public ReviewEvalStat TotalTokens { get; init; } = ReviewEvalStat.Of([]);

    /// <summary>GitHub #173: findings raised per repeat (summed over the cases).</summary>
    public ReviewEvalStat Findings { get; init; } = ReviewEvalStat.Of([]);

    /// <summary>GitHub #173: must-find expectations missed per repeat (summed over the scored cases).</summary>
    public ReviewEvalStat MissedMustFinds { get; init; } = ReviewEvalStat.Of([]);

    /// <summary>GitHub #173: the reviewers' wall time per case (seconds), the mean over a repeat's cases.</summary>
    public ReviewEvalStat LatencySeconds { get; init; } = ReviewEvalStat.Of([]);

    /// <summary>
    /// GitHub #173 follow-up: the reviewer calls per repeat (summed over its cases): calls, turns, tool calls, tool-loop calls, the
    /// uncached / cache write / cache read / output split and cost; null when no repeat measured them (imports).
    /// </summary>
    public ReviewEvalReviewerStats? Reviewers { get; init; }

    /// <summary>GitHub #387: the reply classifier's figures over the suite's <c>replyIntent</c> cases, per repeat; null when it has none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewReplyIntentStats? ReplyIntent { get; init; }
}

/// <summary>GitHub #165: N evals of one suite, variants by case.</summary>
public sealed record ReviewEvalComparison(string Suite, IReadOnlyList<ReviewEvalComparisonColumn> Columns, IReadOnlyList<ReviewEvalComparisonCase> Cases);

/// <summary>GitHub #165: one scored case run of an eval, the comparison's input.</summary>
public sealed record ReviewEvalScoredRun(string Case, int Repeat, ReviewEvalCaseScore Score);

public sealed record ReviewEvalComparisonInput(string EvalId, string? Variant, bool Imported, string? Source, IReadOnlyList<ReviewEvalScoredRun> Runs);

/// <summary>GitHub #165: builds the N-way comparison from scored case runs. Pure.</summary>
public static class ReviewEvalComparisons
{
    public const string MustNotPostPrefix = "must not post ";

    /// <summary>GitHub #173: the prefix of a must-find expectation's check.</summary>
    public const string MustFindPrefix = "must find ";

    public static int MustNotPostFailures(ReviewEvalCaseScore score) =>
        score.Checks.Count(c => !c.Passed && c.Expectation.StartsWith(MustNotPostPrefix, StringComparison.Ordinal));

    /// <summary>GitHub #173: the must-find expectations the run missed.</summary>
    public static int MissedMustFinds(ReviewEvalCaseScore score) =>
        score.Checks.Count(c => !c.Passed && c.Expectation.StartsWith(MustFindPrefix, StringComparison.Ordinal));

    public static ReviewEvalComparison Build(string suite, IReadOnlyList<string> cases, IReadOnlyList<ReviewEvalComparisonInput> evals)
    {
        var rows = new List<ReviewEvalComparisonCase>();
        foreach (var name in cases)
        {
            var perEval = evals.Select(e => (Eval: e, Runs: e.Runs.Where(r => r.Case == name).OrderBy(r => r.Repeat).ToList())).ToList();
            var cells = perEval.Select(p => Cell(p.Eval.EvalId, p.Runs)).ToList();
            var expectations = new List<string>();
            foreach (var check in perEval.SelectMany(p => p.Runs).SelectMany(r => r.Score.Checks))
                if (!expectations.Contains(check.Expectation, StringComparer.Ordinal))
                    expectations.Add(check.Expectation);
            rows.Add(new ReviewEvalComparisonCase(name, cells, expectations.Select(expectation => new ReviewEvalComparisonExpectation(expectation,
                perEval.Select(p =>
                {
                    var hits = p.Runs.SelectMany(r => r.Score.Checks.Where(c => c.Expectation == expectation).Take(1)
                        .Select(c => new ReviewEvalComparisonHit(r.Score.RunId, r.Repeat, c.Passed, c.Detail, c.FindingKey))).ToList();
                    return new ReviewEvalComparisonOutcome(p.Eval.EvalId, hits.Count(h => h.Passed), hits.Count, hits);
                }).ToList())).ToList())
            {
                Pull = perEval.SelectMany(p => p.Runs).Select(r => r.Score.Pull).FirstOrDefault(pull => pull is not null),
            });
        }

        // GitHub #172: reads avoided against the first column (the baseline) that measured reads.
        var columns = evals.Select(Column).ToList();
        if (columns.FirstOrDefault(c => c.Reads.Mean is not null) is { Reads.Mean: { } baseline })
            columns = columns.Select(c => c.Reads.Mean is { } reads ? c with { ReadsAvoided = Math.Round(baseline - reads, 4) } : c).ToList();
        return new ReviewEvalComparison(suite, columns, rows);
    }

    private static ReviewEvalComparisonRun RunOf(ReviewEvalScoredRun run) =>
        new(run.Score.RunId, run.Repeat, run.Score.State, run.Score.Passed, run.Score.Recall, MustNotPostFailures(run.Score), run.Score.Noise,
            run.Score.CostUsd)
        {
            Context = run.Score.Context,
            Findings = run.Score.Findings,
            MissedMustFinds = MissedMustFinds(run.Score),
            LatencySeconds = run.Score.LatencySeconds,
            Reviewers = run.Score.Reviewers,
        };

    private static ReviewEvalComparisonCell Cell(string evalId, IReadOnlyList<ReviewEvalScoredRun> runs)
    {
        var all = runs.Select(RunOf).ToList();
        var scored = all.Where(r => r.State == "scored").ToList();
        return new ReviewEvalComparisonCell(evalId, all, all.Count(r => r.Passed),
            ReviewEvalStat.Of(scored.Select(r => r.Recall)),
            ReviewEvalStat.Of(scored.Select(r => (double?)r.MustNotPostFailures)),
            ReviewEvalStat.Of(scored.Select(r => (double?)r.Noise)),
            ReviewEvalStat.Of(all.Where(r => r.State != "missing").Select(r => (double?)r.CostUsd)))
        {
            Findings = ReviewEvalStat.Of(scored.Select(r => (double?)r.Findings)),
            MissedMustFinds = ReviewEvalStat.Of(scored.Select(r => (double?)r.MissedMustFinds)),
            LatencySeconds = ReviewEvalStat.Of(scored.Select(r => r.LatencySeconds)),
            Reviewers = ReviewEvalReviewerStats.Of(all.Where(r => r.State != "missing").Select(r => r.Reviewers).ToList()),
            ReplyIntent = ReviewReplyIntentEvals.Stats(runs.Select(r => new[] { r.Score.ReplyIntent })),
        };
    }

    private static ReviewEvalComparisonColumn Column(ReviewEvalComparisonInput eval)
    {
        var repeats = eval.Runs.GroupBy(r => r.Repeat).OrderBy(g => g.Key).Select(g =>
        {
            var scored = g.Where(r => r.Score.State == "scored").ToList();
            var recalls = scored.Select(r => r.Score.Recall).Where(r => r is not null).Select(r => r!.Value).ToList();
            // GitHub #172: the repeat's context columns, summed over its cases; reads only where transcripts were read.
            var context = ReviewEvalContextUse.Sum(g.Select(r => r.Score.Context));
            return (Recall: recalls.Count == 0 ? (double?)null : recalls.Average(),
                MustNotPost: scored.Count == 0 ? (double?)null : scored.Sum(r => MustNotPostFailures(r.Score)),
                Noise: scored.Count == 0 ? (double?)null : scored.Sum(r => r.Score.Noise),
                Cost: (double?)g.Sum(r => r.Score.CostUsd),
                Context: context, Reads: context is { ReadsRecorded: true },
                // GitHub #173: findings and missed must-finds summed over the scored cases; latency the mean per case.
                Findings: scored.Count == 0 ? (double?)null : scored.Sum(r => r.Score.Findings),
                Missed: scored.Count == 0 ? (double?)null : scored.Sum(r => MissedMustFinds(r.Score)),
                Latency: scored.Where(r => r.Score.LatencySeconds is not null).Select(r => r.Score.LatencySeconds!.Value).ToList() is { Count: > 0 } times
                    ? (double?)Math.Round(times.Average(), 1) : null,
                // GitHub #173 follow-up: the repeat's reviewer calls, summed over its cases.
                Reviewers: ReviewEvalReviewerUsage.Sum(g.Select(r => r.Score.Reviewers)));
        }).ToList();
        var label = eval.Variant ?? (eval.Imported ? $"import {eval.Source ?? eval.EvalId}" : eval.EvalId);
        return new ReviewEvalComparisonColumn(eval.EvalId, label, eval.Variant, eval.Imported, eval.Source, eval.Runs.Count, repeats.Count,
            eval.Runs.Count(r => r.Score.Passed), eval.Runs.Count(r => r.Score.State == "scored"),
            ReviewEvalStat.Of(repeats.Select(r => r.Recall)), ReviewEvalStat.Of(repeats.Select(r => r.MustNotPost)),
            ReviewEvalStat.Of(repeats.Select(r => r.Noise)), ReviewEvalStat.Of(repeats.Select(r => r.Cost)))
        {
            Reads = ReviewEvalStat.Of(repeats.Where(r => r.Reads).Select(r => (double?)r.Context!.Reads)),
            HeldReads = ReviewEvalStat.Of(repeats.Where(r => r.Reads).Select(r => (double?)r.Context!.HeldReads)),
            MissedReads = ReviewEvalStat.Of(repeats.Where(r => r.Reads).Select(r => (double?)r.Context!.MissedReads)),
            PlanSkipShare = ReviewEvalStat.Of(repeats.Where(r => r.Reads).Select(r => r.Context!.PlanSkipShare)),
            FirstRequestTokens = ReviewEvalStat.Of(repeats.Select(r => (double?)r.Context?.FirstRequestTokens)),
            CacheReadTokens = ReviewEvalStat.Of(repeats.Select(r => (double?)r.Context?.CacheReadTokens)),
            CacheWriteTokens = ReviewEvalStat.Of(repeats.Select(r => (double?)r.Context?.CacheWriteTokens)),
            TotalTokens = ReviewEvalStat.Of(repeats.Select(r => (double?)r.Context?.TotalTokens)),
            Findings = ReviewEvalStat.Of(repeats.Select(r => r.Findings)),
            MissedMustFinds = ReviewEvalStat.Of(repeats.Select(r => r.Missed)),
            LatencySeconds = ReviewEvalStat.Of(repeats.Select(r => r.Latency)),
            Reviewers = ReviewEvalReviewerStats.Of(repeats.Select(r => r.Reviewers).ToList()),
            ReplyIntent = ReviewReplyIntentEvals.Stats(eval.Runs.GroupBy(r => r.Repeat).OrderBy(g => g.Key).Select(g => g.Select(r => r.Score.ReplyIntent))),
        };
    }
}
