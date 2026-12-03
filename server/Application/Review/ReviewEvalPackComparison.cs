using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

public sealed record ReviewEvalPackComparisonRequest(ReviewEvalArtifactBundle Shared, ReviewEvalArtifactBundle UnitsPerCheck);

public sealed record ReviewEvalPackSize(int Iteration, string NodeId, string Group, int EstimatedTokens);

public sealed record ReviewEvalPackInput(ReviewHost Host, string Repo, int? PrNumber, string? BaseSha, string? HeadSha,
    string? WorkflowHash);

public sealed record ReviewEvalPackEvidence(ReviewEvalPackInput Input, long InputTokens, long OutputTokens,
    IReadOnlyList<ReviewEvalPackSize> Packs);

public sealed record ReviewEvalPackMetrics(int Expected, int Found, int Findings, int MatchedFindings,
    long InputTokens, long OutputTokens, decimal CostUsd, decimal SavedUsd, int PackCount, long EstimatedPackTokens)
{
    public double? Recall => Expected == 0 ? null : (double)Found / Expected;
    public double? Precision => Findings == 0 ? null : (double)MatchedFindings / Findings;

    internal static ReviewEvalPackMetrics Sum(IEnumerable<ReviewEvalPackMetrics> rows)
    {
        var total = new ReviewEvalPackMetrics(0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        foreach (var row in rows)
            total = new(total.Expected + row.Expected, total.Found + row.Found, total.Findings + row.Findings,
                total.MatchedFindings + row.MatchedFindings, total.InputTokens + row.InputTokens,
                total.OutputTokens + row.OutputTokens, total.CostUsd + row.CostUsd, total.SavedUsd + row.SavedUsd,
                total.PackCount + row.PackCount, total.EstimatedPackTokens + row.EstimatedPackTokens);
        return total;
    }
}

public sealed record ReviewEvalPackFinding(string Expectation, string? SharedFindingKey, string? UnitsPerCheckFindingKey);

public sealed record ReviewEvalPackSide(ReviewEvalCaseScore Score, ReviewEvalPackMetrics Metrics,
    IReadOnlyList<ReviewEvalPackSize> Packs, IReadOnlyList<ReviewEvalFinding> Findings);

public sealed record ReviewEvalPackCase(string Case, ReviewEvalPackSide Shared, ReviewEvalPackSide UnitsPerCheck,
    IReadOnlyList<ReviewEvalPackFinding> ExpectedFindings);

public sealed record ReviewEvalPackComparison(string Suite, string SharedEvalId, string UnitsPerCheckEvalId,
    ReviewEvalPackMetrics Shared, ReviewEvalPackMetrics UnitsPerCheck, IReadOnlyList<ReviewEvalPackCase> Cases)
{
    internal static ReviewEvalPackComparison Build(ReviewEvalArtifactBundle shared, ReviewEvalArtifactBundle unitsPerCheck,
        IReadOnlyList<ReviewEvalCase> cases)
    {
        if (shared.Suite != unitsPerCheck.Suite || cases.Count == 0)
            throw new ValidationException("artifacts", "The bundles must cover the same nonempty suite.");

        var baseline = Read(shared, ReviewPackContextMode.Diff);
        var experiment = Read(unitsPerCheck, ReviewPackContextMode.UnitsPerCheck);
        var rows = cases.Select(c =>
        {
            var left = baseline[c.Name];
            var right = experiment[c.Name];
            if (left.PackEvidence!.Input != right.PackEvidence!.Input)
                throw new ValidationException("artifacts", $"Case '{c.Name}' was run against different code or workflows.");
            var expected = c.Expect.MustFind.Select(e => new ReviewEvalPackFinding(e.ToString(),
                ReviewEvals.FindExpected(e, left)?.Key, ReviewEvals.FindExpected(e, right)?.Key)).ToArray();
            return new ReviewEvalPackCase(c.Name,
                Side(c, left, expected.Select(e => e.SharedFindingKey)),
                Side(c, right, expected.Select(e => e.UnitsPerCheckFindingKey)), expected);
        }).ToArray();

        return new(shared.Suite, shared.EvalId, unitsPerCheck.EvalId,
            ReviewEvalPackMetrics.Sum(rows.Select(r => r.Shared.Metrics)),
            ReviewEvalPackMetrics.Sum(rows.Select(r => r.UnitsPerCheck.Metrics)), rows);

        Dictionary<string, ReviewEvalRunState> Read(ReviewEvalArtifactBundle bundle, ReviewPackContextMode mode)
        {
            if (bundle.Version != 1 || bundle.Cases.Count != cases.Count
                || !bundle.Cases.Select(e => e.Case).Order(StringComparer.Ordinal)
                    .SequenceEqual(cases.Select(c => c.Name).Order(StringComparer.Ordinal), StringComparer.Ordinal))
                throw new ValidationException("artifacts", $"The {mode} bundle must contain one version 1 artifact for every suite case.");

            foreach (var entry in bundle.Cases)
            {
                if (entry.State.PackMode != mode.ToString() || entry.State.PackEvidence?.Input is null
                    || entry.State.Status is ReviewRunStatus.Queued or ReviewRunStatus.Running or ReviewRunStatus.Failed)
                    throw new ValidationException("artifacts", $"Case '{entry.Case}' needs a completed {mode} run with retained pack evidence.");
            }
            return bundle.Cases.ToDictionary(e => e.Case, e => e.State, StringComparer.Ordinal);
        }
    }

    private static ReviewEvalPackSide Side(ReviewEvalCase c, ReviewEvalRunState state, IEnumerable<string?> keys)
    {
        var found = keys.OfType<string>().ToArray();
        var evidence = state.PackEvidence!;
        var metrics = new ReviewEvalPackMetrics(c.Expect.MustFind.Count, found.Length, state.Findings.Count,
            found.Distinct(StringComparer.Ordinal).Count(), evidence.InputTokens, evidence.OutputTokens, state.CostUsd,
            state.SavedUsd, evidence.Packs.Count, evidence.Packs.Sum(p => (long)p.EstimatedTokens));
        return new(ReviewEvals.Score(c, state), metrics, evidence.Packs, state.Findings);
    }
}
