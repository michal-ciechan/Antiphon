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
    decimal CostUsd);

/// <summary>GitHub #165: one expectation's outcome in one run: whether it held, the scorer's detail, and the finding it matched.</summary>
public sealed record ReviewEvalComparisonHit(Guid? RunId, int Repeat, bool Passed, string Detail, string? FindingKey);

/// <summary>GitHub #165: one expectation across one eval's repeats of a case.</summary>
public sealed record ReviewEvalComparisonOutcome(string EvalId, int Passed, int Total, IReadOnlyList<ReviewEvalComparisonHit> Hits);

public sealed record ReviewEvalComparisonExpectation(string Expectation, IReadOnlyList<ReviewEvalComparisonOutcome> Outcomes);

/// <summary>GitHub #165: one eval's runs of one case: recall, must-not-post failures, noise and cost as mean and range over repeats.</summary>
public sealed record ReviewEvalComparisonCell(string EvalId, IReadOnlyList<ReviewEvalComparisonRun> Runs, int Passed, ReviewEvalStat Recall,
    ReviewEvalStat MustNotPostFailures, ReviewEvalStat Noise, ReviewEvalStat CostUsd);

public sealed record ReviewEvalComparisonCase(string Case, IReadOnlyList<ReviewEvalComparisonCell> Cells,
    IReadOnlyList<ReviewEvalComparisonExpectation> Expectations);

/// <summary>
/// GitHub #165: one eval (a variant, or an import) as a comparison column. Each repeat is summarised over the suite (mean recall,
/// must-not-post failures, noise and cost summed over its cases), then the repeats as mean and range.
/// </summary>
public sealed record ReviewEvalComparisonColumn(string EvalId, string Label, string? Variant, bool Imported, string? Source, int Runs, int Repeats,
    int Passed, int Scored, ReviewEvalStat Recall, ReviewEvalStat MustNotPostFailures, ReviewEvalStat Noise, ReviewEvalStat CostUsd);

/// <summary>GitHub #165: N evals of one suite, variants by case.</summary>
public sealed record ReviewEvalComparison(string Suite, IReadOnlyList<ReviewEvalComparisonColumn> Columns, IReadOnlyList<ReviewEvalComparisonCase> Cases);

/// <summary>GitHub #165: one scored case run of an eval, the comparison's input.</summary>
public sealed record ReviewEvalScoredRun(string Case, int Repeat, ReviewEvalCaseScore Score);

public sealed record ReviewEvalComparisonInput(string EvalId, string? Variant, bool Imported, string? Source, IReadOnlyList<ReviewEvalScoredRun> Runs);

/// <summary>GitHub #165: builds the N-way comparison from scored case runs. Pure.</summary>
public static class ReviewEvalComparisons
{
    public const string MustNotPostPrefix = "must not post ";

    public static int MustNotPostFailures(ReviewEvalCaseScore score) =>
        score.Checks.Count(c => !c.Passed && c.Expectation.StartsWith(MustNotPostPrefix, StringComparison.Ordinal));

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
                }).ToList())).ToList()));
        }

        return new ReviewEvalComparison(suite, evals.Select(Column).ToList(), rows);
    }

    private static ReviewEvalComparisonRun RunOf(ReviewEvalScoredRun run) =>
        new(run.Score.RunId, run.Repeat, run.Score.State, run.Score.Passed, run.Score.Recall, MustNotPostFailures(run.Score), run.Score.Noise,
            run.Score.CostUsd);

    private static ReviewEvalComparisonCell Cell(string evalId, IReadOnlyList<ReviewEvalScoredRun> runs)
    {
        var all = runs.Select(RunOf).ToList();
        var scored = all.Where(r => r.State == "scored").ToList();
        return new ReviewEvalComparisonCell(evalId, all, all.Count(r => r.Passed),
            ReviewEvalStat.Of(scored.Select(r => r.Recall)),
            ReviewEvalStat.Of(scored.Select(r => (double?)r.MustNotPostFailures)),
            ReviewEvalStat.Of(scored.Select(r => (double?)r.Noise)),
            ReviewEvalStat.Of(all.Where(r => r.State != "missing").Select(r => (double?)r.CostUsd)));
    }

    private static ReviewEvalComparisonColumn Column(ReviewEvalComparisonInput eval)
    {
        var repeats = eval.Runs.GroupBy(r => r.Repeat).OrderBy(g => g.Key).Select(g =>
        {
            var scored = g.Where(r => r.Score.State == "scored").ToList();
            var recalls = scored.Select(r => r.Score.Recall).Where(r => r is not null).Select(r => r!.Value).ToList();
            return (Recall: recalls.Count == 0 ? (double?)null : recalls.Average(),
                MustNotPost: scored.Count == 0 ? (double?)null : scored.Sum(r => MustNotPostFailures(r.Score)),
                Noise: scored.Count == 0 ? (double?)null : scored.Sum(r => r.Score.Noise),
                Cost: (double?)g.Sum(r => r.Score.CostUsd));
        }).ToList();
        var label = eval.Variant ?? (eval.Imported ? $"import {eval.Source ?? eval.EvalId}" : eval.EvalId);
        return new ReviewEvalComparisonColumn(eval.EvalId, label, eval.Variant, eval.Imported, eval.Source, eval.Runs.Count, repeats.Count,
            eval.Runs.Count(r => r.Score.Passed), eval.Runs.Count(r => r.Score.State == "scored"),
            ReviewEvalStat.Of(repeats.Select(r => r.Recall)), ReviewEvalStat.Of(repeats.Select(r => r.MustNotPost)),
            ReviewEvalStat.Of(repeats.Select(r => r.Noise)), ReviewEvalStat.Of(repeats.Select(r => r.Cost)));
    }
}
