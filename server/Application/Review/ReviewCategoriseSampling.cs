using System.Globalization;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #156: the categorise answers after sampling, with a short note per flip or escalation for the node summary. The
/// follow-up adds <paramref name="NeedsPerson"/>: the "needs a person" reasons of high-variance answers routed to the human gate.
/// </summary>
public sealed record ReviewSamplingResult(DecisionChainResult Result, IReadOnlyList<string> Notes)
{
    public IReadOnlyList<string> NeedsPerson { get; init; } = [];
}

/// <summary>
/// GitHub #156: multi-sample conservative aggregation for categorise. A question whose settings ask for more than one sample
/// (<see cref="ReviewCategoriseQuestionSettings.Samples"/> or <see cref="ReviewCategoriseQuestionSettings.SampleProviders"/>)
/// is asked again after the chain's own answer (sample 0): on the node's chain, or on each listed provider in turn. The samples
/// are read on the 1-5 scale (a yes/no answer as <c>1 + round(4p)</c>, a score at its configured reading; a choice by value)
/// and aggregated by <c>max</c> (the highest sample; for a choice the stricter answer) or <c>majority</c> (the most common, a
/// tie to the stricter: the higher score, or the choice that is a human-required category). Every sample and the aggregate are
/// recorded on the answer's trace (<see cref="DecisionAnswerTrace.Sampling"/>). With a
/// <see cref="ReviewCategoriseQuestionSettings.VarianceThreshold"/>, samples that spread past it make the answer low confidence:
/// it goes where <see cref="ReviewCategoriseQuestionSettings.VarianceRoute"/> says (by default the chain's entries after the one
/// that gave the chain's answer, through the usual confidence gating, whose answer is used; or a named chain; or the human
/// gate). Unsampled questions, and every question by default, are asked once exactly as before.
/// <para>
/// Follow-up: with <see cref="ReviewCategoriseQuestionSettings.SampleFirstEntry"/> every sample comes from the entry that
/// answered first, with no confidence escalation (<see cref="FirstEntryQuestions"/>), so sampling costs the cheap entry only.
/// </para>
/// <para>
/// Cache (GitHub #118/#150): each extra sample carries its index in <see cref="DecisionRequest.Sample"/>, which is part of the
/// model-call cache key, so the samples are separate entries: within a run each is a real call, and a replay of the same input
/// repeats the same samples. Sample 0 keeps the key it always had.
/// </para>
/// </summary>
public static class ReviewCategoriseSampling
{
    /// <summary>
    /// GitHub #156 follow-up: the sampled questions whose samples come from the first answering entry alone; the chain's first
    /// call keeps that entry's answer for them whatever its confidence (<see cref="DecisionChain.DecideAsync(string, DecisionRequest, IReadOnlyCollection{string}, CancellationToken)"/>).
    /// </summary>
    public static IReadOnlyCollection<string> FirstEntryQuestions(ReviewCategoriseSettings settings) =>
        settings.Questions.Where(pair => pair.Value is { SampleFirstEntry: true } policy && Count(policy) > 1)
            .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);

    public static async Task<ReviewSamplingResult> SampleAsync(DecisionChain chains, string chain, DecisionRequest request,
        DecisionChainResult first, ReviewCategoriseSettings settings, IReadOnlyCollection<string> strictValues, CancellationToken ct)
    {
        var plans = request.Questions
            .Select(q => (Question: q, Policy: settings.Questions.GetValueOrDefault(q.Name)))
            .Where(p => p.Policy is not null && Count(p.Policy) > 1)
            .Select(p => (p.Question, Policy: p.Policy!))
            .ToList();
        if (plans.Count == 0)
            return new ReviewSamplingResult(first, []);

        var calls = first.Calls.ToList();
        var samples = plans.ToDictionary(p => p.Question.Name,
            p => new List<(int Sample, DecisionAnswer? Answer)> { (0, first.Answers.GetValueOrDefault(p.Question.Name)) }, StringComparer.Ordinal);
        var most = plans.Max(p => Count(p.Policy));
        for (var sample = 1; sample < most; sample++)
        {
            var index = sample;
            var due = plans.Where(p => Count(p.Policy) > index).GroupBy(p => SampleProvider(chains, chain, first, p.Question.Name, p.Policy, index));
            foreach (var group in due)
            {
                var ask = request with { Questions = group.Select(p => p.Question).ToList(), Sample = index };
                var answered = await TryAsync(() => group.Key.Length == 0
                    ? chains.DecideAsync(chain, ask, ct)
                    : chains.DecideOnAsync(chain, group.Key, ask, ct), calls);
                foreach (var plan in group)
                    samples[plan.Question.Name].Add((index, answered?.Answers.GetValueOrDefault(plan.Question.Name)));
            }
        }

        var answers = new Dictionary<string, DecisionAnswer>(first.Answers, StringComparer.Ordinal);
        var traces = first.AnswerTraces.ToDictionary(t => t.Question, StringComparer.Ordinal);
        var notes = new List<string>();
        var needsPerson = new List<string>();
        var escalate = new List<(DecisionQuestion Question, ReviewCategoriseQuestionSettings Policy, DecisionSampling Sampling, DecisionAnswer? Chosen)>();
        foreach (var (question, policy) in plans)
        {
            var (chosen, sampling) = Aggregate(question, samples[question.Name], policy, settings, strictValues);
            if (policy.SampleFirstEntry == true && policy.SampleProviders.Count == 0)
                sampling = sampling with { FirstEntry = true };
            if (chosen is not null)
                answers[question.Name] = chosen;
            traces[question.Name] = TraceOf(question, chosen, traces.GetValueOrDefault(question.Name)) with { Sampling = sampling };
            if (sampling.Flipped)
                notes.Add($"{question.Name} samples flipped: {sampling.Describe()}");
            if (sampling.HighVariance)
                escalate.Add((question, policy, sampling, chosen));
        }

        // Point 3: a high-variance answer is low confidence. By default the entries after the one that gave the chain's answer
        // decide it; the follow-up's VarianceRoute can send it to a named chain or to the human gate instead.
        foreach (var group in escalate.GroupBy(e => (Route: e.Policy.VarianceRouteOrDefault,
                     From: first.AnswerTraces.FirstOrDefault(a => a.Question == e.Question.Name)?.Provider)))
        {
            var route = group.Key.Route;
            var reason = group.ToDictionary(e => e.Question.Name, e =>
                $"samples disagree: spread {Number(e.Sampling.Spread)} > {Number(e.Sampling.VarianceThreshold ?? 0)}", StringComparer.Ordinal);
            if (route == ReviewCategoriseQuestionSettings.HumanRoute)
            {
                foreach (var (question, _, sampling, _) in group)
                {
                    const string outcome = "a person decides (VarianceRoute: human)";
                    traces[question.Name] = traces[question.Name] with { Sampling = sampling with { Route = route, RouteOutcome = outcome } };
                    needsPerson.Add($"uncertain categorise answer: {question.Name} {reason[question.Name]} ({sampling.Describe()}; VarianceThreshold, VarianceRoute: human)");
                    notes.Add($"{question.Name} {reason[question.Name]}; {outcome}");
                }

                continue;
            }

            var routeChain = ReviewCategoriseQuestionSettings.RouteChain(route);
            var ask = request with { Questions = group.Select(e => e.Question).ToList(), Sample = 0 };
            DecisionChainResult? escalated = null;
            string? nowhere = null;
            if (routeChain is null)
            {
                var from = chains.EntryOf(chain, group.Key.From);
                nowhere = NextEntryProblem(chains, chain, group.Key.From, from);
                if (nowhere is null)
                    escalated = await TryAsync(() => chains.DecideAsync(chain, ask, from + 1, ct), calls);
            }
            else
            {
                escalated = await TryAsync(() => chains.DecideAsync(routeChain, ask, ct), calls);
            }

            foreach (var (question, _, sampling, chosen) in group)
            {
                if (escalated?.Answers.GetValueOrDefault(question.Name) is not { Refused: false } answer)
                {
                    var stands = (nowhere ?? (routeChain is null ? "no later chain entry answered" : $"chain {routeChain} gave no answer"))
                        + "; the aggregate stands";
                    traces[question.Name] = traces[question.Name] with { Sampling = sampling with { Route = route, RouteOutcome = stands } };
                    notes.Add($"{question.Name} {reason[question.Name]}; {stands}");
                    continue;
                }

                var outcome = routeChain is null
                    ? $"escalated to {answer.ServedBy?.Provider}"
                    : $"escalated to {answer.ServedBy?.Provider} (chain {routeChain})";
                answers[question.Name] = answer;
                traces[question.Name] = HandOff(traces[question.Name], answer, escalated.AnswerTraces.FirstOrDefault(t => t.Question == question.Name),
                    group.Key.From ?? "", chosen?.Confidence, reason[question.Name]) with
                {
                    Sampling = sampling with { Route = route, RouteOutcome = outcome },
                };
                notes.Add($"{question.Name} {reason[question.Name]}; {outcome}");
            }
        }

        var result = new DecisionChainResult(answers, calls)
        {
            AnswerTraces = request.Questions.Select(q => traces.GetValueOrDefault(q.Name)).OfType<DecisionAnswerTrace>().ToList(),
        };
        return new ReviewSamplingResult(result, notes) { NeedsPerson = needsPerson };
    }

    /// <summary>
    /// The aggregate of one question's samples, and its record. The chosen answer is one of the samples (so the categorise
    /// reading of it gives the aggregate); null when no sample answered.
    /// </summary>
    public static (DecisionAnswer? Chosen, DecisionSampling Sampling) Aggregate(DecisionQuestion question,
        IReadOnlyList<(int Sample, DecisionAnswer? Answer)> samples, ReviewCategoriseQuestionSettings policy, ReviewCategoriseSettings? settings,
        IReadOnlyCollection<string> strictValues)
    {
        var aggregate = policy.AggregateOrDefault;
        var majority = string.Equals(aggregate, ReviewCategoriseQuestionSettings.MajorityAggregate, StringComparison.Ordinal);
        var read = samples.Select(s => (s.Sample, s.Answer, Score: ScoreOf(question, s.Answer, settings),
            Value: s.Answer is { Refused: false } a ? a.Value : null)).ToList();
        var traces = read.Select(r => new DecisionSampleTrace(r.Sample, r.Answer?.Value, r.Score, r.Answer?.Confidence, r.Answer?.Probabilities,
            r.Answer is null || r.Answer.Refused, r.Answer?.ServedBy?.Provider, r.Answer?.ServedBy?.ResolvedModel)).ToList();

        DecisionAnswer? chosen;
        string? value;
        double spread;
        bool flipped;
        if (question.Kind == DecisionQuestionKind.Choice)
        {
            var usable = read.Where(r => r.Value is not null).ToList();
            var counts = usable.GroupBy(r => r.Value!, StringComparer.Ordinal)
                .Select(g => (Value: g.Key, Count: g.Count(), Strict: strictValues.Contains(g.Key, StringComparer.OrdinalIgnoreCase), First: g.Min(r => r.Sample)))
                .ToList();
            var ordered = majority
                ? counts.OrderByDescending(c => c.Count).ThenByDescending(c => c.Strict).ThenBy(c => c.First)
                : counts.OrderByDescending(c => c.Strict).ThenByDescending(c => c.Count).ThenBy(c => c.First);
            value = counts.Count == 0 ? null : ordered.First().Value;
            chosen = usable.FirstOrDefault(r => r.Value == value).Answer;
            spread = Math.Max(0, counts.Count - 1);
            flipped = counts.Count > 1;
        }
        else
        {
            var usable = read.Where(r => r.Score is not null).ToList();
            int? score = usable.Count == 0 ? null
                : majority
                    ? usable.GroupBy(r => r.Score!.Value).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).First().Key
                    : usable.Max(r => r.Score!.Value);
            var matching = usable.Where(r => r.Score == score).ToList();
            // A yes/no sample with the aggregate's score: the one with the highest probability of yes (the most conservative).
            chosen = question.Kind == DecisionQuestionKind.Noul
                ? matching.OrderByDescending(r => YesOf(r.Answer)).ThenBy(r => r.Sample).Select(r => r.Answer).FirstOrDefault()
                : matching.Select(r => r.Answer).FirstOrDefault();
            value = score?.ToString(CultureInfo.InvariantCulture);
            spread = usable.Count == 0 ? 0 : usable.Max(r => r.Score!.Value) - usable.Min(r => r.Score!.Value);
            flipped = usable.Select(r => r.Score).Distinct().Count() > 1;
        }

        chosen ??= samples.Count > 0 ? samples[0].Answer : null;
        var threshold = policy.VarianceThreshold;
        return (chosen, new DecisionSampling(aggregate, traces, value, flipped, spread, threshold, threshold is { } t && spread > t));
    }

    /// <summary>
    /// GitHub #156: <c>node question: 3, 4, 4 → 4 (max)</c> for each answer trace whose samples disagreed, with what a
    /// high-variance route did (<c>escalated to strong</c>, <c>a person decides</c>, or why the aggregate stands).
    /// </summary>
    public static IReadOnlyList<string> Flips(string nodeId, IReadOnlyList<DecisionAnswerTrace>? answers) =>
        (answers ?? []).Where(a => a.Sampling is { Flipped: true })
            .Select(a => $"{nodeId} {a.Question}: {a.Sampling!.Describe()}"
                + (a.Sampling.HighVariance ? $", {a.Sampling.RouteOutcome ?? $"escalated to {a.Provider}"}" : ""))
            .ToList();

    /// <summary>
    /// GitHub #156 follow-up: why the chain's later entries cannot take an answer that <paramref name="provider"/> gave (it is
    /// not an entry of the chain, or it is the last one, so there is nowhere to escalate to); null when a later entry exists.
    /// </summary>
    internal static string? NextEntryProblem(DecisionChain chains, string chain, string? provider, int from) =>
        from < 0
            ? provider is null
                ? "no chain entry gave the answer, so there is no later entry to escalate to"
                : $"the answer came from {provider}, which is not an entry of chain {chain}, so there is no later entry to escalate to"
            : from + 1 >= chains.EntryCount(chain)
                ? $"the answer already came from the chain's last entry ({provider}), so there is no later entry to escalate to"
                : null;

    /// <summary>
    /// GitHub #156 follow-up: the trace of an answer that a later entry or another chain gave in place of
    /// <paramref name="earlier"/>, with the hand-off recorded as an escalation that says why.
    /// </summary>
    internal static DecisionAnswerTrace HandOff(DecisionAnswerTrace earlier, DecisionAnswer answer, DecisionAnswerTrace? after,
        string fromProvider, double? fromConfidence, string reason)
    {
        var handOff = new DecisionEscalation(fromProvider, answer.ServedBy?.Provider ?? "", fromConfidence, null) { Reason = reason };
        return new DecisionAnswerTrace(earlier.Question, answer.Value, answer.Confidence, answer.Probabilities, false,
            answer.ServedBy?.Provider, answer.ServedBy?.ResolvedModel, after?.Threshold ?? earlier.Threshold, true,
            [.. earlier.Escalations, handOff, .. after?.Escalations ?? []])
        {
            Sampling = earlier.Sampling,
            Margin = earlier.Margin,
        };
    }

    internal static async Task<DecisionChainResult?> TryAsync(Func<Task<DecisionChainResult>> ask, List<DecisionCall> calls)
    {
        try
        {
            var result = await ask();
            calls.AddRange(result.Calls);
            return result;
        }
        catch (DecisionChainException ex) when (!DecisionTooLarge.FailsLoudly(ex.Kind))
        {
            // A sample no entry could answer is a missing sample; a rejected request still fails the node loudly.
            calls.AddRange(ex.Calls);
            return null;
        }
    }

    internal static string Number(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>
    /// Who answers extra sample <paramref name="index"/>: a listed sample provider in turn; with first-entry sampling the
    /// provider that gave the chain's answer (or the chain's first entry); else "" for the whole chain.
    /// </summary>
    private static string SampleProvider(DecisionChain chains, string chain, DecisionChainResult first, string question,
        ReviewCategoriseQuestionSettings policy, int index)
    {
        if (policy.SampleProviders.Count > 0)
            return policy.SampleProviders[(index - 1) % policy.SampleProviders.Count].Trim();
        if (policy.SampleFirstEntry != true)
            return "";
        return first.AnswerTraces.FirstOrDefault(t => t.Question == question)?.Provider ?? chains.FirstProvider(chain) ?? "";
    }

    private static int Count(ReviewCategoriseQuestionSettings policy) => Math.Clamp(policy.SampleCount, 1, ReviewCategoriseQuestionSettings.MaxSamples);

    private static int? ScoreOf(DecisionQuestion question, DecisionAnswer? answer, ReviewCategoriseSettings? settings) => question.Kind switch
    {
        DecisionQuestionKind.Score => ReviewCategorisation.LevelOf(question.Name, answer, settings),
        DecisionQuestionKind.Noul => answer is { Refused: false } ? ReviewCategorisation.NoulScore(answer) : null,
        _ => null,
    };

    private static double YesOf(DecisionAnswer? answer) =>
        answer?.Probabilities is { } p && p.TryGetValue("yes", out var yes) ? yes : 0;

    private static DecisionAnswerTrace TraceOf(DecisionQuestion question, DecisionAnswer? answer, DecisionAnswerTrace? earlier) =>
        new(question.Name, answer?.Value, answer?.Confidence, answer?.Probabilities, answer is null || answer.Refused,
            answer?.ServedBy?.Provider, answer?.ServedBy?.ResolvedModel, earlier?.Threshold, earlier?.Escalated ?? false, earlier?.Escalations ?? []);
}
