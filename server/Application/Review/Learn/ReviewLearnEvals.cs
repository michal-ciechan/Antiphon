using System.Globalization;
using System.Text;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review.Learn;

/// <summary>GitHub #192: one variant's row of the A/B table.</summary>
public sealed record ReviewLearnEvalVariantRow(string Label, string EvalId, int Passed, int Cases, double? Recall, int MustNotPostFailures,
    int MustNotPostTotal, int Noise, double? PlacementAccuracy, decimal CostUsd, decimal SavedUsd, int? MustFindTotal = null);

/// <summary>GitHub #192: one case of the A/B: whether it passed without and with the patch, and which expectations changed.</summary>
public sealed record ReviewLearnEvalCaseRow(string Case, bool New, string BaselineState, bool BaselinePassed, string CandidateState, bool CandidatePassed,
    IReadOnlyList<string> Regressions, IReadOnlyList<string> Improvements, IReadOnlyList<string> Failing);

/// <summary>
/// GitHub #192: the A/B outcome of one learn proposal: the decision (<c>merge</c> or <c>gate</c>) and why, a row per variant, the cases
/// with their changed expectations, and the signals the classifier read with low confidence.
/// </summary>
public sealed record ReviewLearnEvalOutcome(string Decision, IReadOnlyList<string> Reasons, IReadOnlyList<ReviewLearnEvalVariantRow> Variants,
    IReadOnlyList<ReviewLearnEvalCaseRow> Cases, IReadOnlyList<string> LowConfidence)
{
    public bool Passed => Decision == ReviewLearnEvals.Merge;
}

/// <summary>
/// GitHub #192: the parts of the A/B eval gate that read no database and call no model: the decision over two scored evals (the current
/// configuration and the candidate variant with the proposal's patch), the cost estimate, and the table attached to the proposal's pull
/// request. A proposal is merged without a person only when no existing must-find, must-not-post, must-not-suggest or direction expectation
/// regresses, every new case (built from its signals) passes with the patch, and no signal was read with low confidence.
/// </summary>
public static class ReviewLearnEvals
{
    public const string Merge = "merge";
    public const string Gate = "gate";

    /// <summary>The expectations whose regression in an existing case blocks a merge without a person.</summary>
    public static readonly IReadOnlyList<string> Guarded = [ReviewEvalComparisons.MustFindPrefix, ReviewEvalComparisons.MustNotPostPrefix, "must not suggest ", "direction of ",
        ReviewReplyIntentEvals.CheckPrefix];

    public static ReviewLearnEvalVariantRow Row(string label, ReviewEvalScore score) =>
        new(label, score.EvalId, score.Passed, score.Cases.Count, score.Recall, score.Cases.Sum(ReviewEvalComparisons.MustNotPostFailures),
            score.Cases.Sum(c => c.Checks.Count(k => k.Expectation.StartsWith(ReviewEvalComparisons.MustNotPostPrefix, StringComparison.Ordinal))),
            score.Noise, score.PlacementAccuracy, score.CostUsd, score.SavedUsd,
            score.Cases.Sum(c => c.Checks.Count(k => k.Expectation.StartsWith(ReviewEvalComparisons.MustFindPrefix, StringComparison.Ordinal))));

    /// <summary>The signals read with a confidence below <paramref name="min"/> (a person's correction is sure; a regex reading has none and counts as low).</summary>
    public static IReadOnlyList<string> LowConfidence(IEnumerable<ReviewLearnSignal> signals, double min) => signals
        .Where(s => s.Classifier != ReviewReplyIntents.UserClassifier && (s.Confidence ?? 0) < min)
        .Select(s => $"{s.FindingKey} by {s.ActorLogin}: {ReviewLearnProposals.OutcomeName(s.Outcome)} read by {s.Classifier}"
            + (s.Confidence is { } p ? $" at p={p.ToString("0.00", CultureInfo.InvariantCulture)}" : " with no confidence"))
        .ToList();

    /// <summary>
    /// The decision over the baseline eval and the candidate eval (with the patch) of one suite: <paramref name="newCases"/> are the
    /// proposal's own cases (they must pass with the patch), the rest the golden set (none of their guarded expectations may regress).
    /// </summary>
    public static ReviewLearnEvalOutcome Decide(ReviewEvalScore baseline, ReviewEvalScore candidate, IReadOnlyCollection<string> newCases,
        IEnumerable<ReviewLearnSignal> signals, double minConfidence, string candidateLabel)
    {
        var reasons = new List<string>();
        var rows = new List<ReviewLearnEvalCaseRow>();
        foreach (var name in baseline.Cases.Select(c => c.Case).Union(candidate.Cases.Select(c => c.Case)).Distinct(StringComparer.Ordinal))
        {
            var before = baseline.Cases.FirstOrDefault(c => c.Case == name);
            var after = candidate.Cases.FirstOrDefault(c => c.Case == name);
            var isNew = newCases.Contains(name, StringComparer.Ordinal);
            var was = before?.Checks.GroupBy(c => c.Expectation).ToDictionary(g => g.Key, g => g.First().Passed) ?? [];
            var regressions = (after?.Checks ?? []).Where(c => !c.Passed && was.GetValueOrDefault(c.Expectation, false)).Select(c => c.Expectation).Distinct().ToList();
            var improvements = (after?.Checks ?? []).Where(c => c.Passed && was.TryGetValue(c.Expectation, out var p) && !p).Select(c => c.Expectation).Distinct().ToList();
            var failing = (after?.Checks ?? []).Where(c => !c.Passed).Select(c => $"{c.Expectation} ({c.Detail})").ToList();
            rows.Add(new ReviewLearnEvalCaseRow(name, isNew, before?.State ?? "missing", before?.Passed == true, after?.State ?? "missing", after?.Passed == true,
                regressions, improvements, failing));
            if (isNew)
            {
                if (after is not { Passed: true })
                    reasons.Add($"The new case {name} does not pass with the patch: "
                        + (after is not { State: "scored" } ? $"it is {after?.State ?? "missing"}." : string.Join("; ", failing.Take(3)) + "."));
            }
            else if (after is not { State: "scored" })
                reasons.Add($"The golden case {name} was not scored with the patch ({after?.State ?? "missing"}).");
            else
                reasons.AddRange(regressions.Where(r => Guarded.Any(g => r.StartsWith(g, StringComparison.Ordinal)))
                    .Select(r => $"The golden case {name} regresses: {r} held without the patch and fails with it."));
        }

        if (newCases.Count == 0)
            reasons.Add("No new case was built from the proposal's signals, so the A/B cannot show the patch gives the corrected outcome.");
        var low = LowConfidence(signals, minConfidence);
        if (low.Count > 0)
            reasons.Add($"The classifier read {low.Count} of the proposal's signals with low confidence (below {minConfidence.ToString("0.00", CultureInfo.InvariantCulture)}): "
                + string.Join("; ", low.Take(3)) + ".");
        return new ReviewLearnEvalOutcome(reasons.Count == 0 ? Merge : Gate, reasons,
            [Row("baseline (current configuration)", baseline), Row($"candidate ({candidateLabel})", candidate)], rows, low);
    }

    /// <summary>The estimate of an A/B: two variants, each case at its mean earlier run cost or <paramref name="perCase"/>.</summary>
    public static decimal Estimate(IEnumerable<string> cases, IReadOnlyDictionary<string, decimal> history, decimal perCase) =>
        2 * cases.Sum(c => history.TryGetValue(c, out var cost) && cost > 0 ? cost : perCase);

    /// <summary>The one-line result stored on the proposal (<c>evalResult</c>) and in its provenance.</summary>
    public static string Summary(ReviewLearnEvalOutcome outcome)
    {
        var (b, c) = (outcome.Variants[0], outcome.Variants[1]);
        var figures = $"recall {Num(b.Recall)} -> {Num(c.Recall)}, must-not-post failures {b.MustNotPostFailures} -> {c.MustNotPostFailures}, "
            + $"noise {b.Noise} -> {c.Noise}, cost ${(b.CostUsd + c.CostUsd).ToString("0.####", CultureInfo.InvariantCulture)}";
        var fresh = outcome.Cases.Where(r => r.New).ToList();
        var cases = fresh.Count == 0 ? "" : $"new case{(fresh.Count == 1 ? "" : "s")} {string.Join(", ", fresh.Select(r => $"{(r.BaselinePassed ? "passes" : "fails")} -> {(r.CandidatePassed ? "passes" : "fails")}"))}; ";
        return outcome.Passed
            ? $"A/B passed (merge): {cases}no existing must-find or must-not-post regressed; {figures}."
            : $"A/B gated: {outcome.Reasons[0]}{(outcome.Reasons.Count > 1 ? $" (+{outcome.Reasons.Count - 1} more)" : "")} {cases}{figures}.";
    }

    /// <summary>The A/B table posted on the proposal's pull request: the decision and why, a row per variant, a row per case.</summary>
    public static string Table(ReviewLearnProposal proposal, ReviewLearnEvalOutcome outcome)
    {
        var text = new StringBuilder().AppendLine($"### A/B result for learn proposal `{proposal.Id.ToString("N")[..8]}` (GitHub #192)").AppendLine();
        text.AppendLine(outcome.Passed
            ? "**Decision: merge without a person.** No existing must-find or must-not-post regressed and the new case passes with the patch."
            : "**Decision: gate.** A person decides this proposal (a `LearnProposal` gate):");
        foreach (var reason in outcome.Reasons)
            text.AppendLine($"- {reason}");
        text.AppendLine().AppendLine("| Variant | Eval | Cases passed | Must-find recall | Must-not-post failures | Noise | Placement | Cost |")
            .AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var v in outcome.Variants)
            text.AppendLine($"| {v.Label} | `{v.EvalId}` | {v.Passed}/{v.Cases} | {Num(v.Recall)} | {v.MustNotPostFailures}/{v.MustNotPostTotal} | {v.Noise} | "
                + $"{Num(v.PlacementAccuracy)} | ${v.CostUsd.ToString("0.####", CultureInfo.InvariantCulture)}"
                + (v.SavedUsd > 0 ? $" (cache saved ${v.SavedUsd.ToString("0.####", CultureInfo.InvariantCulture)})" : "") + " |");
        text.AppendLine().AppendLine("| Case | Without the patch | With the patch | Changed |").AppendLine("|---|---|---|---|");
        foreach (var r in outcome.Cases)
        {
            var changed = r.Regressions.Select(e => $"regressed: {e}").Concat(r.Improvements.Select(e => $"improved: {e}")).ToList();
            text.AppendLine($"| `{r.Case}`{(r.New ? " (new)" : "")} | {State(r.BaselineState, r.BaselinePassed)} | {State(r.CandidateState, r.CandidatePassed)} | "
                + $"{(changed.Count == 0 ? "-" : string.Join("<br>", changed.Select(Cell)))} |");
        }

        text.AppendLine().AppendLine($"Suite `{proposal.EvalSuite}`, variant `{proposal.EvalVariant}`; the cases' runs reuse the model cache where their inputs are unchanged.");
        return text.ToString().ReplaceLineEndings("\n");
    }

    /// <summary>GitHub #204: the stored A/B outcome of a scored proposal (<see cref="ReviewLearnProposal.EvalJson"/>); null before it is scored.</summary>
    public static ReviewLearnEvalOutcome? OutcomeOf(ReviewLearnProposal p)
    {
        if (p.EvalJson is null)
            return null;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<ReviewLearnEvalOutcome>(p.EvalJson, Execution.ReviewWalk.Json) is { Variants.Count: >= 2 } outcome
                ? outcome : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>GitHub #204: the A/B table of a scored proposal, as posted on its pull request; null before it is scored.</summary>
    public static string? TableOf(ReviewLearnProposal p) => OutcomeOf(p) is { } outcome ? Table(p, outcome) : null;

    private static string State(string state, bool passed) => state == "scored" ? passed ? "passes" : "fails" : state;

    private static string Cell(string text) => text.Replace("|", "\\|", StringComparison.Ordinal).ReplaceLineEndings(" ");

    private static string Num(double? value) => value is { } v ? v.ToString("0.00", CultureInfo.InvariantCulture) : "-";
}
