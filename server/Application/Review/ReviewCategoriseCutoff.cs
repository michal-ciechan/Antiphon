using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #156 follow-up: the categorise answers after the cut-off margin check, its notes and its "needs a person" reasons.</summary>
public sealed record ReviewCutoffResult(DecisionChainResult Result, IReadOnlyList<string> Notes, IReadOnlyList<string> NeedsPerson);

/// <summary>
/// GitHub #156 follow-up: measured flips sit at the gate's cut-off (external contract p 0.60 or 0.65 around the p 0.625 that
/// reads as 4; reversal split between 3 and 4), so sampling only picks a side. Each gate-driving answer's distance from the
/// cut-off of the human-approval rule it drives is recorded on its trace (<see cref="DecisionAnswerTrace.Margin"/>); with a
/// <see cref="ReviewCategoriseQuestionSettings.CutoffMargin"/>, an answer within it is uncertain and goes where
/// <see cref="ReviewCategoriseQuestionSettings.UncertainRoute"/> says: the human gate (a "needs a person" reason naming the
/// uncertainty, the default), a stronger named chain, or the node chain's later entries. A routed answer that is still within
/// the margin, or that nobody answers, goes to a person. No margin configured (the default): nothing is routed.
/// <para>
/// The cut-offs: <c>external_contract</c> reads as <c>1 + round(4p)</c>, so <c>HumanRequiredExternalContractAtLeast L</c>
/// fires at <c>p &gt;= (L - 1.5) / 4</c> (0.625 for 4); a yes/no question that adds a <c>HumanRequiredCategories</c> category
/// fires at p 0.5; <c>reversal_after_months</c> compares the probability mass at or above <c>HumanRequiredReversalAtLeast</c>
/// with the tail probability (the <c>tail</c> reading) or 0.5; <c>change_kind</c> compares the mass of the human-required
/// kinds with 0.5. With two cut-offs the nearer one counts. An answer without probabilities has no margin.
/// </para>
/// </summary>
public static class ReviewCategoriseCutoff
{
    /// <summary>Whether the settings ask for any uncertainty routing (a margin, or a human variance route), so the outcome records the check.</summary>
    public static bool Checks(ReviewCategoriseSettings settings) =>
        settings.Questions.Values.Any(q => q is not null && (q.CutoffMargin is not null
            || (q.VarianceThreshold is not null && q.VarianceRouteOrDefault == ReviewCategoriseQuestionSettings.HumanRoute)));

    public static async Task<ReviewCutoffResult> ApplyAsync(DecisionChain chains, string chain, DecisionRequest request, DecisionChainResult decided,
        ReviewCategoriseSettings settings, ReviewPolicySettings policy, CancellationToken ct)
    {
        var answers = new Dictionary<string, DecisionAnswer>(decided.Answers, StringComparer.Ordinal);
        var traces = decided.AnswerTraces.ToDictionary(t => t.Question, StringComparer.Ordinal);
        var uncertain = new List<(DecisionQuestion Question, DecisionGateMargin Margin, string Route)>();
        foreach (var question in request.Questions)
        {
            if (!traces.TryGetValue(question.Name, out var trace))
                continue;
            var questionPolicy = settings.Questions.GetValueOrDefault(question.Name);
            if (MarginOf(question, answers.GetValueOrDefault(question.Name), settings, policy, questionPolicy?.CutoffMargin) is not { } margin)
                continue;
            traces[question.Name] = trace with { Margin = margin };
            if (margin.Uncertain)
                uncertain.Add((question, margin, questionPolicy!.UncertainRouteOrDefault));
        }

        if (traces.Values.All(t => t.Margin is null))
            return new ReviewCutoffResult(decided, [], []);

        var calls = decided.Calls.ToList();
        var notes = new List<string>();
        var needsPerson = new List<string>();
        foreach (var group in uncertain.GroupBy(u => (u.Route, From: traces[u.Question.Name].Provider)))
        {
            var route = group.Key.Route;
            var routeChain = ReviewCategoriseQuestionSettings.RouteChain(route);
            var ask = request with { Questions = group.Select(u => u.Question).ToList(), Sample = 0 };
            DecisionChainResult? routed = null;
            string? nowhere = null;
            if (route != ReviewCategoriseQuestionSettings.HumanRoute && routeChain is null)
            {
                var from = chains.EntryOf(chain, group.Key.From);
                nowhere = ReviewCategoriseSampling.NextEntryProblem(chains, chain, group.Key.From, from);
                if (nowhere is null)
                    routed = await ReviewCategoriseSampling.TryAsync(() => chains.DecideAsync(chain, ask, from + 1, ct), calls);
            }
            else if (routeChain is not null)
            {
                routed = await ReviewCategoriseSampling.TryAsync(() => chains.DecideAsync(routeChain, ask, ct), calls);
            }

            foreach (var (question, margin, _) in group)
            {
                var name = question.Name;
                var within = $"{name} {margin.Describe()} is within {DecisionGateMargin.Number(margin.Margin ?? 0)} of the cut-off";
                if (routed?.Answers.GetValueOrDefault(name) is { Refused: false } answer)
                {
                    var target = routeChain is null ? $"{answer.ServedBy?.Provider} (the chain's next entry)" : $"{answer.ServedBy?.Provider} (chain {routeChain})";
                    var after = MarginOf(question, answer, settings, policy, margin.Margin);
                    var earlier = traces[name] with { Margin = null };
                    var trace = ReviewCategoriseSampling.HandOff(earlier, answer, routed.AnswerTraces.FirstOrDefault(t => t.Question == name),
                        group.Key.From ?? "", answers.GetValueOrDefault(name)?.Confidence, $"near the gate's cut-off: {margin.Describe()}");
                    answers[name] = answer;
                    if (after is { Uncertain: true })
                    {
                        var outcome = $"answered by {target}, still within the margin ({after.Describe()}); a person decides";
                        traces[name] = trace with { Margin = after with { Route = route, Outcome = outcome } };
                        needsPerson.Add($"uncertain categorise answer: {within} (CutoffMargin), and still after {target}: {after.Describe()}");
                        notes.Add($"{within}; {outcome}");
                    }
                    else
                    {
                        var outcome = after is null ? $"answered by {target}" : $"answered by {target}: {after.Describe()}";
                        traces[name] = trace with { Margin = (after ?? margin) with { Route = route, Outcome = outcome } };
                        notes.Add($"{within}; {outcome}");
                    }

                    continue;
                }

                var why = route == ReviewCategoriseQuestionSettings.HumanRoute
                    ? "a person decides"
                    : (nowhere ?? (routeChain is null ? "no later chain entry answered" : $"chain {routeChain} gave no answer")) + "; a person decides";
                traces[name] = traces[name] with { Margin = margin with { Route = route, Outcome = why } };
                needsPerson.Add($"uncertain categorise answer: {within} (CutoffMargin" + (route == ReviewCategoriseQuestionSettings.HumanRoute ? ")" : $"; {why})"));
                notes.Add($"{within}; {why}");
            }
        }

        var result = new DecisionChainResult(answers, calls)
        {
            AnswerTraces = request.Questions.Select(q => traces.GetValueOrDefault(q.Name)).OfType<DecisionAnswerTrace>().ToList(),
        };
        return new ReviewCutoffResult(result, notes, needsPerson);
    }

    /// <summary>
    /// The answer's distance from the nearest cut-off of a human-approval rule it drives, under <paramref name="policy"/>;
    /// uncertain when within <paramref name="margin"/>. Null when the question drives no gate or the answer has no probabilities.
    /// </summary>
    public static DecisionGateMargin? MarginOf(DecisionQuestion question, DecisionAnswer? answer, ReviewCategoriseSettings? settings,
        ReviewPolicySettings policy, double? margin)
    {
        if (answer is not { Refused: false, Probabilities: { Count: > 0 } probabilities })
            return null;

        var nearest = Cutoffs(question, probabilities, settings, policy).OrderBy(c => Math.Abs(c.Probability - c.Cutoff)).FirstOrDefault();
        if (nearest.Gate is null)
            return null;
        var distance = Math.Round(nearest.Probability - nearest.Cutoff, 6);
        return new DecisionGateMargin(nearest.Gate, Math.Round(nearest.Probability, 6), nearest.Cutoff, distance, margin,
            margin is { } m && Math.Abs(distance) <= m + 1e-9);
    }

    private static List<(string Gate, double Probability, double Cutoff)> Cutoffs(DecisionQuestion question,
        IReadOnlyDictionary<string, double> probabilities, ReviewCategoriseSettings? settings, ReviewPolicySettings policy)
    {
        var cutoffs = new List<(string Gate, double Probability, double Cutoff)>();
        var strict = policy.EffectiveHumanRequiredCategories;
        switch (question.Kind)
        {
            case DecisionQuestionKind.Noul when probabilities.TryGetValue("yes", out var yes):
            {
                var level = policy.HumanRequiredExternalContractAtLeast;
                if (question.Name == "external_contract" && level is >= 2 and <= 5)
                    cutoffs.Add(($"HumanRequiredExternalContractAtLeast {level}", yes, (level - 1.5) / 4));
                var category = question.Name switch
                {
                    "external_contract" => "external-contract",
                    "persistent_data" => "persistent-data",
                    _ => null,
                };
                if (category is not null && strict.Contains(category, StringComparer.OrdinalIgnoreCase))
                    cutoffs.Add(($"HumanRequiredCategories {category}", yes, ReviewCategorisation.CategoryThreshold));
                break;
            }
            case DecisionQuestionKind.Score when question.Name == "reversal_after_months":
            {
                var level = policy.HumanRequiredReversalAtLeast;
                var mass = question.Options.Select(o => probabilities.GetValueOrDefault(o.Value)).ToArray();
                var total = mass.Sum();
                if (level < 2 || level > mass.Length || total <= 0)
                    break;
                var questionPolicy = settings?.Questions.GetValueOrDefault(question.Name);
                var reading = questionPolicy?.ScoreReading ?? settings?.ScoreReading;
                var cutoff = reading == "tail" ? questionPolicy?.TailProbability ?? settings?.TailProbability ?? 0.5 : 0.5;
                cutoffs.Add(($"HumanRequiredReversalAtLeast {level}", mass.Skip(level - 1).Sum() / total, cutoff));
                break;
            }
            case DecisionQuestionKind.Choice when question.Name == "change_kind":
            {
                var gated = question.Options.Select(o => o.Value).Where(v => strict.Contains(v, StringComparer.OrdinalIgnoreCase)).ToList();
                var total = question.Options.Sum(o => probabilities.GetValueOrDefault(o.Value));
                if (gated.Count == 0 || total <= 0)
                    break;
                cutoffs.Add(($"HumanRequiredCategories {string.Join(", ", gated)}", gated.Sum(v => probabilities.GetValueOrDefault(v)) / total, 0.5));
                break;
            }
        }

        return cutoffs;
    }
}
